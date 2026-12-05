#!/usr/bin/env bash
# Run as root inside an isolated lab container with PostgreSQL and OpenSSL.
set -euo pipefail

repo=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
tmp=$(mktemp -d /tmp/hikablue-postgres-replica.XXXXXXXX)
PG_BIN=$(pg_config --bindir)
export PATH="$PG_BIN:$PATH"
as_postgres() { runuser -u postgres -- env PATH="$PATH" "$@"; }
cleanup() {
    for dir in "$tmp/standby" "$tmp/primary"; do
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
as_postgres pg_ctl -D "$tmp/standby" -l "$tmp/standby.log" -o "-p $standby_port -c ssl=off" -w start >/dev/null
[[ $(standby -c 'SELECT pg_is_in_recovery()') = t ]]
primary -c 'INSERT INTO replicated VALUES (2)' >/dev/null
for ((attempt=0; attempt<30; attempt++)); do
    [[ $(standby -c 'SELECT count(*) FROM replicated') = 2 ]] && break
    sleep 1
done
[[ $(standby -c 'SELECT sum(id) FROM replicated') = 3 ]]
[[ $(primary -c "SELECT s.ssl FROM pg_stat_ssl s JOIN pg_stat_replication r USING (pid) WHERE r.usename = 'vpn_replica'") = t ]]
echo 'PASS: TLS-authenticated standby replicated a write made after the base backup'
