#!/usr/bin/env bash
# Run as root inside an isolated lab container with PostgreSQL and OpenSSL.
set -eEuo pipefail
trap 'echo "PostgreSQL replica lab failed at line $LINENO" >&2' ERR

repo=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
tmp=$(mktemp -d /tmp/hikablue-postgres-replica.XXXXXXXX)
PG_BIN=$(pg_config --bindir)
export PATH="$PG_BIN:$PATH"
as_postgres() { runuser -u postgres -- env PATH="$PATH" "$@"; }
cleanup() {
    for dir in "$tmp/rebuilt" "$tmp/standby" "$tmp/primary"; do
        if [[ -f "$dir/postmaster.pid" ]]; then
            as_postgres pg_ctl -D "$dir" -m immediate -w stop >/dev/null
        fi
    done
    rm -rf -- "$tmp"
}
trap cleanup EXIT
chown postgres:postgres "$tmp"
umask 077
primary_port=42517 standby_port=42518
as_postgres initdb --pgdata "$tmp/primary" --no-locale -A trust >/dev/null
openssl req -new -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -noenc -days 3 \
    -subj /CN=Replica-test-CA -addext 'basicConstraints=critical,CA:TRUE' \
    -addext 'keyUsage=critical,keyCertSign,cRLSign' -keyout "$tmp/ca.key" -out "$tmp/ca.crt" 2>/dev/null
openssl req -new -newkey ec -pkeyopt ec_paramgen_curve:P-256 -noenc \
    -subj /CN=Replica-test-primary -keyout "$tmp/tls.key" -out "$tmp/tls.csr" 2>/dev/null
"$repo/deploy/debian/issue-certificates.sh" server --csr "$tmp/tls.csr" --ca-cert "$tmp/ca.crt" \
    --ca-key "$tmp/ca.key" --days 1 --ip 127.0.0.1 --output "$tmp/tls.crt"
chown postgres:postgres "$tmp/ca.crt" "$tmp/tls.key" "$tmp/tls.crt"
chmod 0600 "$tmp/tls.key"
cat >>"$tmp/primary/postgresql.conf" <<EOF
port = $primary_port
listen_addresses = '127.0.0.1'
unix_socket_directories = '$tmp'
ssl = on
ssl_cert_file = '$tmp/tls.crt'
ssl_key_file = '$tmp/tls.key'
wal_level = replica
EOF
cat >"$tmp/primary/pg_hba.conf" <<'EOF'
local all all trust
hostssl replication vpn_replica 127.0.0.1/32 scram-sha-256
EOF
as_postgres pg_ctl -D "$tmp/primary" -l "$tmp/primary.log" -w start >/dev/null
primary() { as_postgres psql -X -v ON_ERROR_STOP=1 -At -h "$tmp" -p "$primary_port" -d postgres "$@"; }
standby() { as_postgres psql -X -v ON_ERROR_STOP=1 -At -h "$tmp" -p "$standby_port" -d postgres "$@"; }
password=$(openssl rand -hex 20)
primary >/dev/null <<EOF
CREATE ROLE vpn_replica WITH LOGIN REPLICATION PASSWORD '$password';
SELECT pg_create_physical_replication_slot('vpn_standby');
CREATE TABLE replicated(id integer PRIMARY KEY);
INSERT INTO replicated VALUES (1);
EOF
passfile="$tmp/replica ' password file"
printf '127.0.0.1:%s:replication:vpn_replica:%s\n' "$primary_port" "$password" >"$passfile"
chown postgres:postgres "$passfile"

replication_args=(--port "$primary_port" --user vpn_replica --slot vpn_standby --ca-cert "$tmp/ca.crt" --passfile "$passfile")
bootstrap="$repo/deploy/debian/bootstrap-postgres-replica.sh"
if as_postgres "$bootstrap" "${replication_args[@]}" --host localhost --data-dir "$tmp/wrong-name" >"$tmp/wrong-name.log" 2>&1; then
    echo 'FAIL: the standby accepted a hostname not in the certificate' >&2
    exit 1
fi
grep -Eq 'does not match host name|does not match the host name' "$tmp/wrong-name.log"
[[ ! -e "$tmp/wrong-name" ]]
as_postgres "$bootstrap" "${replication_args[@]}" --host 127.0.0.1 --data-dir "$tmp/standby"
[[ $(stat -c %a "$tmp/standby") = 700 ]]
grep -q 'sslmode=verify-full' "$tmp/standby/postgresql.auto.conf"
if grep -Fq "$password" "$tmp/standby/postgresql.auto.conf"; then
    echo 'FAIL: bootstrap wrote the password into the standby configuration' >&2
    exit 1
fi
if as_postgres "$bootstrap" "${replication_args[@]}" --host 127.0.0.1 --data-dir "$tmp/standby" >/dev/null 2>&1; then
    echo 'FAIL: bootstrap replaced an existing standby' >&2
    exit 1
fi
as_postgres pg_ctl -D "$tmp/standby" -l "$tmp/standby.log" -o "-p $standby_port" -w start >/dev/null
[[ $(standby -c 'SELECT pg_is_in_recovery()') = t ]]
primary -c 'INSERT INTO replicated VALUES (2)' >/dev/null
for ((attempt=0; attempt<30; attempt++)); do
    [[ $(standby -c 'SELECT count(*) FROM replicated') = 2 ]] && break
    sleep 1
done
[[ $(standby -c 'SELECT sum(id) FROM replicated') = 3 ]]
[[ $(primary -c "SELECT s.ssl FROM pg_stat_ssl s JOIN pg_stat_replication r USING (pid) WHERE r.usename = 'vpn_replica'") = t ]]
echo 'PASS: TLS-authenticated standby replicated a write made after the base backup'

# Capture an atomic synthetic session update on the standby before inducing lag.
# These tables are test fixtures for the commit boundary, not EF migrations.
primary >/dev/null <<'SQL'
CREATE TABLE sessions(id integer PRIMARY KEY, state text NOT NULL);
CREATE TABLE ip_leases(address inet PRIMARY KEY, session_id integer UNIQUE REFERENCES sessions);
CREATE TABLE outbox(id integer PRIMARY KEY, session_id integer REFERENCES sessions);
BEGIN;
INSERT INTO sessions VALUES (1, 'active');
INSERT INTO ip_leases VALUES ('192.0.2.20', 1);
INSERT INTO outbox VALUES (1, 1);
COMMIT;
SQL
baseline_lsn=$(primary -c 'SELECT pg_current_wal_flush_lsn()')
for ((attempt=0; attempt<30; attempt++)); do
    [[ $(standby -c "SELECT pg_last_wal_replay_lsn() >= '$baseline_lsn'::pg_lsn") = t ]] && break
    sleep 1
done
[[ $(standby -c "SELECT pg_last_wal_replay_lsn() >= '$baseline_lsn'::pg_lsn") = t ]]
replayed=$(standby -c 'SELECT pg_last_wal_replay_lsn()')
as_postgres pg_ctl -D "$tmp/standby" -m fast -w stop >/dev/null
primary >/dev/null <<'SQL'
BEGIN;
INSERT INTO sessions VALUES (2, 'active');
INSERT INTO ip_leases VALUES ('192.0.2.21', 2);
INSERT INTO outbox VALUES (2, 2);
COMMIT;
SQL
lag_bytes=$(primary -c "SELECT pg_wal_lsn_diff(pg_current_wal_flush_lsn(), '$replayed')")
[[ $lag_bytes -gt 0 ]]

# This lab has one machine and owns both processes. Production fencing
# needs an independent mechanism that keeps the old primary from returning.
uptime_centiseconds() {
    local uptime
    read -r uptime _ < /proc/uptime
    uptime=${uptime/./}
    echo "$((10#$uptime))"
}
failed_at=$(uptime_centiseconds)
as_postgres pg_ctl -D "$tmp/primary" -m immediate -w stop >/dev/null
if primary -c 'SELECT 1' >/dev/null 2>&1; then
    echo 'FAIL: fenced primary still accepts connections' >&2
    exit 1
fi
mv -- "$tmp/primary" "$tmp/fenced-primary"
as_postgres pg_ctl -D "$tmp/standby" -l "$tmp/standby.log" -o "-p $standby_port" -w start >/dev/null
as_postgres pg_ctl -D "$tmp/standby" -t 30 -w promote >/dev/null
[[ $(standby -c 'SELECT pg_is_in_recovery()') = f ]]
[[ $(standby -c 'SELECT count(*) FROM sessions JOIN ip_leases ON sessions.id = ip_leases.session_id JOIN outbox ON sessions.id = outbox.session_id') = 1 ]]
for table in sessions ip_leases outbox; do
    [[ $(standby -c "SELECT count(*) FROM $table") = 1 ]]
done
# A committed write confirms the promoted endpoint is writable.
standby -c "INSERT INTO replicated VALUES (3)" >/dev/null
recovered_at=$(uptime_centiseconds)
standby >/dev/null <<'SQL'
BEGIN;
INSERT INTO sessions VALUES (3, 'active');
DO $$
DECLARE
    rejected_constraint text;
BEGIN
    INSERT INTO ip_leases VALUES ('192.0.2.20', 3);
    RAISE EXCEPTION 'promoted database accepted a duplicate address';
EXCEPTION WHEN unique_violation THEN
    GET STACKED DIAGNOSTICS rejected_constraint = CONSTRAINT_NAME;
    IF rejected_constraint <> 'ip_leases_pkey' THEN
        RAISE;
    END IF;
END;
$$;
ROLLBACK;
SQL
printf 'FAILOVER LAB: database RTO=%s ms, RPO=1 synthetic commit (%s bytes behind before failure)\n' \
    "$(((recovered_at - failed_at) * 10))" "$lag_bytes"

# Restore into a separate empty database using the packaged helpers.
as_postgres env PGHOST="$tmp" PGPORT="$standby_port" \
    "$repo/deploy/debian/backup-postgres.sh" --database postgres --output-dir "$tmp/backup" >/dev/null
standby -c 'CREATE DATABASE restored' >/dev/null
as_postgres env PGHOST="$tmp" PGPORT="$standby_port" \
    "$repo/deploy/debian/restore-postgres.sh" --database restored --confirm-database restored \
    --backup-dir "$tmp/backup" >/dev/null
[[ $(standby -d restored -c 'SELECT sum(id) FROM replicated') = 6 ]]
[[ $(standby -d restored -c 'SELECT count(*) FROM ip_leases JOIN outbox USING (session_id)') = 1 ]]

# Rebuild rather than restarting the divergent pre-failover data directory.
standby -c "SELECT pg_create_physical_replication_slot('vpn_rebuilt')" >/dev/null
printf '127.0.0.1:%s:replication:vpn_replica:%s\n' "$standby_port" "$password" >"$passfile"
as_postgres "$bootstrap" --port "$standby_port" --user vpn_replica --slot vpn_rebuilt \
    --ca-cert "$tmp/ca.crt" --passfile "$passfile" --host 127.0.0.1 --data-dir "$tmp/rebuilt"
as_postgres pg_ctl -D "$tmp/rebuilt" -l "$tmp/rebuilt.log" -o "-p $primary_port" -w start >/dev/null
[[ $(primary -c 'SELECT pg_is_in_recovery()') = t ]]
[[ $(primary -c 'SELECT sum(id) FROM replicated') = 6 ]]
if primary -c 'INSERT INTO replicated VALUES (4)' >/dev/null 2>&1; then
    echo 'FAIL: rebuilt standby accepted writes' >&2
    exit 1
fi
echo 'PASS: promoted after fencing, restored backup, and rebuilt a read-only standby'
