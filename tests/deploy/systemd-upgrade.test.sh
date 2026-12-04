#!/usr/bin/env bash
# Run as root inside a fresh, isolated Debian VM with PostgreSQL and .NET installed.
set -euo pipefail
umask 077

repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
wireguard=0
if [ "${1:-}" = --wireguard ]; then
    wireguard=1
    shift
fi
if [ "$#" -ne 2 ]; then
    echo "usage: $0 [--wireguard] RELEASE_V1 RELEASE_V2" >&2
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
namespace_owned=0
link_owned=0
database_owned=0
role_owned=0
units=(hikablue-control.service hikablue-engine.service hikablue-agent.service)
agent_role=node
if [ "$wireguard" -eq 1 ]; then
    units=(hikablue-control.service hikablue-wireguard.service)
    agent_role=wireguard
fi

cleanup() {
    local result=$?
    if [ "$result" -ne 0 ]; then
        for service in "${units[@]}" 'postgresql@*.service'; do
            journalctl -u "$service" -n 15 --no-pager >&2 || true
        done
    fi
    if [ -n "$manager" ]; then kill -TERM "$manager" 2>/dev/null || true; wait "$manager" || true; fi
    if [ -n "$http_pid" ]; then kill -TERM "$http_pid" 2>/dev/null || true; wait "$http_pid" || true; fi
    systemctl stop "${units[@]}" 2>/dev/null || true
    if [ "$link_owned" -eq 1 ]; then ip link del "$veth" 2>/dev/null || true; fi
    if [ "$namespace_owned" -eq 1 ]; then ip netns del "$ns" 2>/dev/null || true; fi
    if [ "$wireguard" -eq 1 ] && [ -s "$work/default-forwarding" ]; then
        sysctl -qw "net.ipv4.conf.default.forwarding=$(cat "$work/default-forwarding")" || true
    fi
    if [ "$database_owned" -eq 1 ]; then runuser -u postgres -- dropdb "$db" || true; fi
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
bash "$repo_root/tests/lab/gen-lab-pki.sh" init "$work/pki"
bash "$repo_root/tests/lab/gen-lab-pki.sh" issue "$work/pki" exit-node
bash "$repo_root/tests/lab/gen-lab-pki.sh" issue-server "$work/pki"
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

prime_wireguard_session_api() {
    local key body id
    key=$(wg genkey | wg pubkey)
    body=$(jq -cn --arg key "$key" '{nodeId:"exit-node",transport:"wireguard",peerPublicKey:$key,ttlSeconds:180}')
    local headers=(-H "Idempotency-Key: $(cat /proc/sys/kernel/random/uuid)"
        -H 'X-Subject: fixture-warmup' -H 'Content-Type: application/json')
    id=$(api --max-time 90 "${headers[@]}" -d "$body" "$url/v1/sessions" | jq -er '.data.sessionId')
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

verify_release() {
    local version=$1 action=$2 unit installed session_id
    local transport=(--peer 10.80.1.1)
    [ "$(readlink /opt/hikablue/current)" = "releases/$version" ]
    for unit in "${units[@]}"; do
        installed="/etc/systemd/system/$unit"
        cmp "/opt/hikablue/current/systemd/$unit" "$installed"
    done
    systemctl start "${units[@]}"
    wait_for api "$url/health/ready"
    wait_for registered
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

    /opt/hikablue/current/bin/vpn-cli --control-url "$url" --node-id exit-node \
        --subject "$action" --ca-cert "$work/pki/ca/ca.crt" --remote 192.168.57.1:51820 \
        "${transport[@]}" --netns "$ns" --state-dir "$work/client-$action" \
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
verify_release "$v2" upgrade
bash "$repo_root/deploy/debian/rollback.sh"
[ "$(readlink /opt/hikablue/previous)" = "releases/$v2" ]
verify_release "$v1" rollback
echo 'systemd-upgrade.test.sh: PASS'
