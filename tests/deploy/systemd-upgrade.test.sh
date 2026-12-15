#!/usr/bin/env bash
# Run as root inside a fresh, isolated Debian VM with PostgreSQL and .NET installed.
set -euo pipefail
umask 077

repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
wireguard=0
managed=0
case "${1:-}" in
    --wireguard) wireguard=1; shift ;;
    --managed-client) wireguard=1; managed=1; shift ;;
esac
if [ "$#" -ne 2 ]; then
    echo "usage: $0 [--wireguard|--managed-client] RELEASE_V1 RELEASE_V2" >&2
    exit 2
fi
if [ "$(id -u)" != 0 ] || ! systemd-detect-virt --vm --quiet ||
    [ "$(ps -p 1 -o comm=)" != systemd ] || [ -e /opt/hikablue ] ||
    [ -e /etc/hikablue ]; then
    echo "this test requires root in a fresh Debian VM booted with systemd" >&2
    exit 1
fi
if [ -n "$(ip -4 route show default)" ] || [ -n "$(ip -6 route show default)" ]; then
    echo "disconnect the lab VM from external networks before running this test" >&2
    exit 1
fi

first=$(realpath "$1")
second=$(realpath "$2")
v1=$(cat "$first/VERSION")
v2=$(cat "$second/VERSION")
[ "$v1" != "$v2" ] || { echo "release versions must differ" >&2; exit 1; }
work=$(mktemp -d /run/hikablue-systemd-test.XXXXXX)
tag=$(openssl rand -hex 3)
ns="hkvm-$tag"
veth="hkv-$tag"
peer="hkp-$tag"
db="hkvm_$tag"
manager=""
http_pid=""
relay_pid=""
namespace_owned=0
link_owned=0
database_owned=0
role_owned=0
restore_owned=0
units=(hikablue-control.service hikablue-engine.service hikablue-agent.service)
agent_role=node
if [ "$wireguard" -eq 1 ]; then
    units=(hikablue-control.service hikablue-wireguard.service)
    agent_role=wireguard
fi

cleanup() {
    local result=$?
    if [ "$result" -ne 0 ]; then
        for log in "$work"/client-*.log; do
            [ ! -f "$log" ] || tail -25 "$log" >&2
        done
        for service in "${units[@]}" 'postgresql@*.service'; do
            journalctl -u "$service" -n 15 --no-pager >&2 || true
        done
    fi
    if [ "$managed" -eq 1 ]; then
        if [ "$result" -ne 0 ]; then
            journalctl -u hikablue-client.service -u hikablue-backup.service -n 25 --no-pager >&2 || true
        fi
        systemctl stop hikablue-client.service hikablue-backup.timer hikablue-backup.service 2>/dev/null || true
    fi
    if [ -n "$manager" ]; then kill -TERM "$manager" 2>/dev/null || true; wait "$manager" || true; fi
    if [ -n "$http_pid" ]; then kill -TERM "$http_pid" 2>/dev/null || true; wait "$http_pid" || true; fi
    if [ -n "$relay_pid" ]; then kill -TERM "$relay_pid" 2>/dev/null || true; wait "$relay_pid" || true; fi
    systemctl stop "${units[@]}" 2>/dev/null || true
    if [ "$link_owned" -eq 1 ]; then ip link del "$veth" 2>/dev/null || true; fi
    if [ "$namespace_owned" -eq 1 ]; then ip netns del "$ns" 2>/dev/null || true; fi
    if [ "$wireguard" -eq 1 ] && [ -s "$work/default-forwarding" ]; then
        sysctl -qw "net.ipv4.conf.default.forwarding=$(cat "$work/default-forwarding")" || true
    fi
    if [ "$database_owned" -eq 1 ]; then runuser -u postgres -- dropdb "$db" || true; fi
    if [ "$restore_owned" -eq 1 ]; then runuser -u postgres -- dropdb "${db}_restored" || true; fi
    if [ "$role_owned" -eq 1 ]; then runuser -u postgres -- dropuser "$db" || true; fi
    rm -rf -- "$work"
}
trap cleanup EXIT

wait_for() {
    local _
    for _ in $(seq 120); do
        if "$@" >/dev/null 2>&1; then return 0; fi
        sleep 2
    done
    printf 'timed out waiting for %s\n' "$1" >&2
    return 1
}

ip link set lo up
systemctl start postgresql.service
wait_for runuser -u postgres -- pg_isready
pg_password=$(openssl rand -hex 24)
runuser -u postgres -- psql -q --set ON_ERROR_STOP=1 <<SQL
CREATE ROLE $db LOGIN PASSWORD '$pg_password';
SQL
role_owned=1
runuser -u postgres -- createdb --owner "$db" "$db"
database_owned=1

bash "$repo_root/deploy/debian/install.sh" --release "$first"
printf 'ENGINE_BIND=192.168.57.1:51820\n' >> /etc/hikablue/engine.env
printf 'NODE_ID=exit-node\n' >> /etc/hikablue/agent.env
printf 'Logging__LogLevel__Microsoft=Warning\n' >> /etc/hikablue/control.env
# Temporary lab-only admin access for the authenticated registration probe.
printf 'VpnControl__AdminAuthentication__Mode=Legacy\nVpnControl__AdminAuthentication__LegacyUntilUtc=%s\n' \
    "$(date -u -d '1 hour' +%FT%TZ)" >> /etc/hikablue/control.env
bash "$repo_root/tests/lab/gen-lab-pki.sh" init "$work/pki"
if [ "$managed" -eq 1 ]; then
    mkdir -p "$work/pki/nodes/exit-node" "$work/pki/server"
    issue=/opt/hikablue/current/bin/hikablue-issue-certificates
    issuer_args=(--ca-cert "$work/pki/ca/ca.crt" --ca-key "$work/pki/ca/ca.key" --days 1)
    openssl req -new -newkey ec -pkeyopt ec_paramgen_curve:P-256 -noenc -subj /CN=exit-node \
        -keyout "$work/pki/nodes/exit-node/node.key" -out "$work/node.csr"
    "$issue" node "${issuer_args[@]}" --csr "$work/node.csr" --node-id exit-node \
        --output "$work/pki/nodes/exit-node/node.crt"
    openssl req -new -newkey ec -pkeyopt ec_paramgen_curve:P-256 -noenc -subj /CN=localhost \
        -keyout "$work/pki/server/server.key" -out "$work/server.csr"
    "$issue" server "${issuer_args[@]}" --csr "$work/server.csr" --dns localhost --ip 127.0.0.1 \
        --ip 192.168.57.1 --output "$work/pki/server/server.crt"
else
    bash "$repo_root/tests/lab/gen-lab-pki.sh" issue "$work/pki" exit-node
    bash "$repo_root/tests/lab/gen-lab-pki.sh" issue-server "$work/pki"
fi
mkdir "$work/control" "$work/node" "$work/www"
install -m 0600 "$work/pki/ca/ca.crt" "$work/control/lab-ca.crt"
install -m 0600 "$work/pki/ca/ca.crt" "$work/node/lab-ca.crt"
install -m 0600 "$work/pki/server/server.crt" "$work/pki/server/server.key" "$work/control/"
install -m 0600 "$work/pki/nodes/exit-node/node.crt" "$work/pki/nodes/exit-node/node.key" "$work/node/"
if [ "$wireguard" -eq 1 ]; then
    modprobe wireguard
    mv "$work/node" "$work/wireguard"
    wg genkey >"$work/wireguard/wireguard.key"
    cat >>/etc/hikablue/agent.env <<EOF
WIREGUARD_INTERFACE=hk-vm-wg
WIREGUARD_CIDR=10.80.1.1/24
WIREGUARD_ENDPOINT=192.168.57.1:51820
WIREGUARD_EGRESS=$veth
EOF
    sysctl -n net.ipv4.conf.default.forwarding >"$work/default-forwarding"
    sysctl -qw net.ipv4.conf.default.forwarding=1
fi
printf 'Host=127.0.0.1;Database=%s;Username=%s;Password=%s\n' "$db" "$db" "$pg_password" > "$work/control/connection-string"
for token in heartbeat-token admin-token session-token-secret; do
    openssl rand -hex 32 > "$work/control/$token"
done
printf 'X-Admin-Token: %s\n' "$(cat "$work/control/admin-token")" > "$work/admin.headers"
for role in control "$agent_role"; do
    bash "$repo_root/deploy/debian/provision-credentials.sh" --role "$role" --source-dir "$work/$role"
done

ip netns add "$ns"
namespace_owned=1
ip link add "$veth" type veth peer name "$peer"
link_owned=1
ip link set "$peer" netns "$ns"
ip address add 192.168.57.1/30 dev "$veth"
ip link set "$veth" up
if [ "$wireguard" -eq 1 ]; then
    sysctl -qw "net.ipv4.conf.$veth.forwarding=1"
fi
ip -n "$ns" address add 192.168.57.2/30 dev "$peer"
ip -n "$ns" link set "$peer" up
ip -n "$ns" link set lo up
printf 'hikablue-systemd-ok\n' > "$work/www/index.html"
python3 -m http.server 8080 --bind 0.0.0.0 --directory "$work/www" >"$work/http.log" 2>&1 &
http_pid=$!
if [ "$managed" -eq 1 ]; then
    # Forward TLS unchanged from the isolated client's underlay to the
    # control plane's loopback listener.
    python3 -u - >"$work/relay.log" 2>&1 <<'PY' &
import asyncio


async def copy(source, target):
    while data := await source.read(65536):
        target.write(data)
        await target.drain()
    target.write_eof()


async def relay(reader, writer):
    upstream = None
    try:
        response, upstream = await asyncio.open_connection("127.0.0.1", 7443)
        await asyncio.gather(copy(reader, upstream), copy(response, writer))
    except OSError:
        pass
    finally:
        writer.close()
        if upstream is not None:
            upstream.close()


async def main():
    server = await asyncio.start_server(relay, "192.168.57.1", 7443)
    async with server:
        await server.serve_forever()


asyncio.run(main())
PY
    relay_pid=$!
    mkdir /etc/systemd/system/hikablue-client.service.d
    printf '[Service]\nNetworkNamespacePath=/run/netns/%s\n' "$ns" > /etc/systemd/system/hikablue-client.service.d/lab.conf
    cat >/etc/hikablue/client.env <<EOF
CONTROL_URL=https://192.168.57.1:7443
NODE_ID=exit-node
CA_CERT=$work/pki/ca/ca.crt
WIREGUARD_ENDPOINT=192.168.57.1:51820
WIREGUARD_INTERFACE=hkc0
WIREGUARD_ROUTE=10.80.1.1/32
WIREGUARD_PROBE=10.80.1.1:8080
LAB_SUBJECT=supervised-client
EOF
    systemctl daemon-reload
fi

api() { curl --noproxy '*' --cacert "$work/pki/ca/ca.crt" --max-time 15 -fsS "$@"; }
url=https://127.0.0.1:7443
registered() { api -H "@$work/admin.headers" "$url/v1/nodes" | jq -e '.data[] | select(.nodeId == "exit-node" and .engineHealthy)'; }
probe() {
    local body
    body=$(ip netns exec "$ns" curl --noproxy '*' --max-time 2 -fsS http://10.80.1.1:8080/) &&
        [ "$body" = hikablue-systemd-ok ]
}
session_revoked() {
    api -H "@$work/client.headers" "$url/v1/sessions/$session_id" |
        jq -e '.data.status == "revoked"'
}

admin_session_state() {
    api -H "@$work/admin.headers" "$url/v1/sessions/$1" | jq -e --arg status "$2" '.data.status == $status'
}

managed_session_id() {
    jq -er '.session_id' /var/lib/hikablue-client/managed-session-hkc0.json
}

managed_session_is_new() {
    local current
    current=$(managed_session_id) && [ "$current" != "$1" ] && admin_session_state "$current" active
}

verify_managed_client() {
    local action=$1 old new pid
    cmp /opt/hikablue/current/systemd/hikablue-client.service /etc/systemd/system/hikablue-client.service
    systemctl start hikablue-client.service
    wait_for probe
    old=$(managed_session_id)
    wait_for admin_session_state "$old" active
    new=$old
    if [ "$action" = install ]; then
        pid=$(systemctl show -p MainPID --value hikablue-client.service)
        [ "$pid" -gt 1 ]
        systemctl kill --kill-whom=main --signal=SIGKILL hikablue-client.service
        wait_for managed_session_is_new "$old"
        new=$(managed_session_id)
        [ "$(systemctl show -p MainPID --value hikablue-client.service)" != "$pid" ]
        [ "$(systemctl show -p NRestarts --value hikablue-client.service)" -ge 1 ]
        [ "$(stat -c '%a %U' /var/lib/hikablue-client/managed-session-hkc0.json)" = '600 root' ]
        wait_for admin_session_state "$old" revoked
        [ "$(runuser -u postgres -- psql -d "$db" -Atc "SELECT count(*) FROM ip_leases WHERE session_id = '$old'")" = 0 ]
        wait_for probe
        echo 'managed client: systemd recovered from SIGKILL, released the old lease, and restored HTTP'
    fi
    systemctl stop hikablue-client.service
    [ "$(systemctl show -p Result --value hikablue-client.service)" = success ]
    wait_for admin_session_state "$new" revoked
    if ip -n "$ns" link show dev hkc0 >/dev/null 2>&1; then
        echo 'managed client interface survived shutdown' >&2
        return 1
    fi
    echo "managed client: $action ended with a successful stop and removed the tunnel"
}

scheduled_backup() {
    local path
    for path in /var/lib/hikablue-backup/*/SHA256SUMS; do
        [ -f "$path" ] || continue
        printf '%s\n' "${path%/*}"
        return 0
    done
    return 1
}

verify_backup_timer() {
    local backup restore_db="${db}_restored"
    cmp /opt/hikablue/current/systemd/hikablue-backup.timer /etc/systemd/system/hikablue-backup.timer
    mkdir "$work/backup" /etc/systemd/system/hikablue-backup.timer.d
    printf '127.0.0.1:5432:%s:%s:%s\n' "$db" "$db" "$pg_password" >"$work/backup/pgpass"
    printf '127.0.0.1:5432:%s:%s:%s\n' "$restore_db" "$db" "$pg_password" >"$work/restore.pgpass"
    /opt/hikablue/current/bin/hikablue-provision-credentials --role backup --source-dir "$work/backup"
    cat >/etc/hikablue/backup.env <<EOF
DATABASE=$db
PGHOST=127.0.0.1
PGPORT=5432
PGUSER=$db
EOF
    runuser -u postgres -- psql -d "$db" -v ON_ERROR_STOP=1 -c \
        "SET ROLE $db; CREATE TABLE backup_marker(id integer); INSERT INTO backup_marker VALUES (42);" >/dev/null
    # Exercise timer activation without waiting until the configured daily schedule.
    printf '[Timer]\nOnCalendar=\nOnActiveSec=2s\nRandomizedDelaySec=0\n' > /etc/systemd/system/hikablue-backup.timer.d/lab.conf
    systemctl daemon-reload
    systemctl start hikablue-backup.timer
    wait_for scheduled_backup
    backup=$(scheduled_backup)
    [ "$(stat -c '%a %U' "$backup/backup.dump")" = '600 hikablue-backup' ]
    runuser -u postgres -- createdb --owner "$db" "$restore_db"
    restore_owned=1
    PGHOST=127.0.0.1 PGUSER="$db" PGPASSFILE="$work/restore.pgpass" \
        /opt/hikablue/current/bin/hikablue-restore-postgres --backup-dir "$backup" \
        --database "$restore_db" --confirm-database "$restore_db"
    [ "$(runuser -u postgres -- psql -d "$restore_db" -Atc 'SELECT id FROM backup_marker')" = 42 ]
    systemctl stop hikablue-backup.timer
    echo 'backup timer: systemd generated an owner-only archive and its restore retained the marker row'
}

prime_wireguard_session_api() {
    local key body id
    key=$(wg genkey | wg pubkey)
    body=$(jq -cn --arg key "$key" '{nodeId:"exit-node",transport:"wireguard",peerPublicKey:$key,ttlSeconds:180}')
    local headers=(-H "Idempotency-Key: $(cat /proc/sys/kernel/random/uuid)"
        -H 'X-Subject: fixture-warmup' -H 'Content-Type: application/json')
    # An agent heartbeat can precede the empty-state ACK that opens its pool.
    id=$(api --max-time 90 --retry 10 --retry-delay 2 --retry-max-time 90 \
        "${headers[@]}" -d "$body" "$url/v1/sessions" | jq -er '.data.sessionId')
    wait_for admin_session_state "$id" active
    api -X DELETE -H "@$work/admin.headers" "$url/v1/sessions/$id" >/dev/null
    wait_for admin_session_state "$id" revoked
}

wait_for_client_info() {
    local action=$1
    for _ in $(seq 30); do
        [ ! -s "$work/session-$action.json" ] || return 0
        kill -0 "$manager" 2>/dev/null || break
        sleep 2
    done
    cat "$work/client-$action.log" >&2
    printf 'client failed to create a session during %s\n' "$action" >&2
    return 1
}

verify_standalone_client() {
    local action=$1 session_id
    shift
    /opt/hikablue/current/bin/vpn-cli --control-url "$url" --node-id exit-node \
        --subject "$action" --ca-cert "$work/pki/ca/ca.crt" --remote 192.168.57.1:51820 \
        "$@" --netns "$ns" --state-dir "$work/client-$action" \
        --session-info "$work/session-$action.json" > "$work/client-$action.log" 2>&1 &
    manager=$!
    wait_for_client_info "$action"
    wait_for probe
    session_id=$(jq -er '.sessionId' "$work/session-$action.json")
    printf 'X-Subject: %s\nX-Session-Token: %s\n' "$action" \
        "$(jq -er '.sessionToken' "$work/session-$action.json")" > "$work/client.headers"
    kill -TERM "$manager"
    wait "$manager"
    manager=""
    wait_for session_revoked
    if ip -n "$ns" link show dev tun0 >/dev/null 2>&1; then
        echo "client tunnel survived shutdown" >&2
        return 1
    fi
}

verify_release() {
    local version=$1 action=$2 unit installed
    local transport=(--peer 10.80.1.1)
    [ "$(readlink /opt/hikablue/current)" = "releases/$version" ]
    for unit in "${units[@]}"; do
        installed="/etc/systemd/system/$unit"
        cmp "/opt/hikablue/current/systemd/$unit" "$installed"
    done
    systemctl start "${units[@]}"
    wait_for api "$url/health/ready"
    wait_for registered
    local heartbeat_status
    heartbeat_status=$(curl --noproxy '*' --cacert "$work/pki/ca/ca.crt" --max-time 15 -sS \
        -o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' \
        --data '{"nodeId":"lab-probe","engineHealthy":true}' "$url/internal/heartbeats")
    if [ "$action" = upgrade ]; then
        [ "$heartbeat_status" = 404 ]
        [ ! -e /etc/hikablue/credentials/control/current/heartbeat-token ]
    else
        [ "$heartbeat_status" = 401 ]
        [ -s /etc/hikablue/credentials/control/current/heartbeat-token ]
    fi
    echo "$action: legacy heartbeat returned $heartbeat_status, mTLS node registered"
    for unit in "${units[@]}"; do systemctl is-active --quiet "$unit"; done
    if [ "$wireguard" -eq 1 ]; then
        transport=(--wireguard-route 10.80.1.1/32)
        ip -4 -o address show dev hk-vm-wg | grep -Fq '10.80.1.1/24'
        wg show hk-vm-wg listen-port | grep -Fxq 51820
        systemctl show -P CapabilityBoundingSet hikablue-wireguard.service | grep -Fxq cap_net_admin
        [ "$(stat -c '%a %U' /run/hikablue-wireguard/wireguard.key)" = "600 hikablue-agent" ]
        echo "$action $version: WireGuard agent registered with the expected interface and permissions"
        # CPU emulation can make the first ASP.NET and EF request slower
        # than the normal CLI request deadline.
        prime_wireguard_session_api
    else
        for socket in engine control; do
            [ "$(stat -c '%a %U %G' "/run/hikablue-engine/$socket.sock")" = "660 hikablue-engine hikablue-agent" ]
        done
        runuser -u hikablue-agent -- /opt/hikablue/current/bin/vpn-agent \
            --metrics-sock /run/hikablue-engine/engine.sock >/dev/null
    fi

    if [ "$managed" -eq 1 ]; then
        verify_managed_client "$action"
        if [ "$action" = install ]; then verify_backup_timer; fi
    else
        verify_standalone_client "$action" "${transport[@]}"
    fi
    if [ "$wireguard" -eq 1 ]; then
        [ -z "$(wg show hk-vm-wg peers)" ]
    fi
    echo "$action $version: services ready, admin list authorized, HTTP passed, session revoked"
    systemctl stop "${units[@]}"
    if [ "$wireguard" -eq 1 ]; then
        if [ -e /run/hikablue-wireguard/wireguard.key ] ||
            ip link show dev hk-vm-wg >/dev/null 2>&1 ||
            nft list tables | grep -F 'table ip hk_wg_'; then
            echo "WireGuard interface or its firewall survived shutdown" >&2
            return 1
        fi
    fi
    [ -z "$(ip -4 route show dev tun0 2>/dev/null || true)" ]
    if ip link show dev tun0 >/dev/null 2>&1; then
        echo "engine tunnel survived shutdown" >&2
        return 1
    fi
}

verify_release "$v1" install
bash "$repo_root/deploy/debian/install.sh" --release "$second"
[ "$(readlink /opt/hikablue/previous)" = "releases/$v1" ]
# Exercise the migration only after authenticated telemetry works on v1.
drop_dir=/etc/systemd/system/hikablue-control.service.d
mkdir "$drop_dir"
install -m 0644 "$repo_root/deploy/debian/systemd/examples/disable-legacy-heartbeat.conf" "$drop_dir/migration.conf"
printf 'VpnControl__LegacyHeartbeatEnabled=false\n' >> /etc/hikablue/control.env
bash "$repo_root/deploy/debian/provision-credentials.sh" --role control --source-dir "$work/control" --without-legacy-heartbeat
systemctl daemon-reload
verify_release "$v2" upgrade
bash "$repo_root/deploy/debian/provision-credentials.sh" --role control --rollback
rm "$drop_dir/migration.conf"
rmdir "$drop_dir"
sed -i '/^VpnControl__LegacyHeartbeatEnabled=false$/d' /etc/hikablue/control.env
systemctl daemon-reload
bash "$repo_root/deploy/debian/rollback.sh"
[ "$(readlink /opt/hikablue/previous)" = "releases/$v2" ]
verify_release "$v1" rollback
echo 'systemd-upgrade.test.sh: PASS'
