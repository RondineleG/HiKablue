#!/usr/bin/env bash
# Helpers sourced by session-e2e.sh after it creates the run-owned namespaces.

full_run_background() {
    local tag=$1
    shift
    local pidfile="$RUN_DIR/full-$tag.pid"
    lab_as_root bash -c 'echo $$ >"$1"; shift; exec "$@"' "$RUN_DIR" "$pidfile" "$@" \
        >"$RUN_DIR/full-$tag.log" 2>&1 &
    wait_for_tenths 50 test -s "$pidfile" || fail "$tag did not start"
    lab_register_root_pid "$(lab_as_root cat "$pidfile")" "$RUN_DIR"
}

full_client_namespace() {
    local mode=$1
    shift
    lab_as_root ip netns exec "$NS_A" unshare --mount --propagation private bash -euc '
        work=$1
        mode=$2
        shift 2
        mount --bind "$work/full-systemd" /run/systemd
        if [ "$mode" = stub ]; then
            mount --bind "$work/full-resolv.conf" /etc/resolv.conf
        fi
        export DBUS_SYSTEM_BUS_ADDRESS="unix:path=/run/systemd/full-dbus.sock"
        exec -a "$work/full-$mode" "$@"
    ' "$RUN_DIR" "$RUN_DIR" "$mode" "$@"
}

full_prepare() {
    local original_gateway=192.168.50.254
    : "${HIKABLUE_MIN_TCP_MBIT:=5}" "${HIKABLUE_MAX_ROAM_MS:=15000}"
    [[ "$HIKABLUE_MIN_TCP_MBIT" =~ ^[1-9][0-9]{0,5}$ && "$HIKABLUE_MAX_ROAM_MS" =~ ^[1-9][0-9]{0,5}$ ]] ||
        fail "performance thresholds must be positive integers"
    lab_as_root ip -n "$NS_A" -4 route add default via "$original_gateway" dev "$A_PEER_IF"
    lab_as_root ip netns exec "$NS_A" nft add table inet hk_lab_client_unrelated
    lab_as_root ip -n "$NS_A" -6 addr add fd29:ab::2/64 dev "$A_PEER_IF" nodad
    lab_as_root ip -n "$NS_EXIT" -6 addr add fd29:ab::1/64 dev "$BR_IF" nodad

    cat >"$RUN_DIR/full-relay.py" <<'PY'
import asyncio
import sys

mode, socket_path, port = sys.argv[1:]


async def copy(reader, writer):
    while data := await reader.read(65536):
        writer.write(data)
        await writer.drain()
    writer.write_eof()


async def accept(reader, writer):
    target = None
    try:
        if mode == "unix":
            upstream, target = await asyncio.open_connection("127.0.0.1", int(port))
        else:
            upstream, target = await asyncio.open_unix_connection(socket_path)
        await asyncio.gather(copy(reader, target), copy(upstream, writer))
    except OSError:
        pass
    finally:
        if target is not None:
            target.close()
        writer.close()


async def main():
    if mode == "unix":
        server = await asyncio.start_unix_server(accept, socket_path)
    else:
        server = await asyncio.start_server(accept, "192.168.50.1", int(port))
    async with server:
        await server.serve_forever()


asyncio.run(main())
PY
    full_run_background relay-local python3 "$RUN_DIR/full-relay.py" unix "$RUN_DIR/full-api.sock" "$CTRL_PORT"
    wait_for 5 test -S "$RUN_DIR/full-api.sock" || fail "control relay did not create its socket"
    full_run_background relay-exit ip netns exec "$NS_EXIT" python3 "$RUN_DIR/full-relay.py" tcp "$RUN_DIR/full-api.sock" "$CTRL_PORT"
    LAB_FULL_CTRL_URL="https://192.168.50.1:$CTRL_PORT"
    wait_for 10 lab_as_root ip netns exec "$NS_A" curl --noproxy '*' -fsS \
        --cacert "$RUN_DIR/pki/ca/ca.crt" "$LAB_FULL_CTRL_URL/health/ready" ||
        fail "client cannot reach the control API on the original underlay"

    mkdir -p "$RUN_DIR/full-systemd/resolve"
    chmod 0755 "$RUN_DIR/full-systemd" "$RUN_DIR/full-systemd/resolve"
    printf 'nameserver 127.0.0.53\n' >"$RUN_DIR/full-resolv.conf"
    cp "$RUN_DIR/full-resolv.conf" "$RUN_DIR/full-systemd/resolve/stub-resolv.conf"
    lab_as_root chown -R systemd-resolve:systemd-resolve "$RUN_DIR/full-systemd/resolve"
    cat >"$RUN_DIR/full-systemd/dbus.conf" <<'XML'
<busconfig>
  <type>system</type>
  <auth>EXTERNAL</auth>
  <listen>unix:path=/run/systemd/full-dbus.sock</listen>
  <policy context="default">
    <allow user="*"/>
    <allow own="org.freedesktop.resolve1"/>
    <allow send_destination="*"/>
    <allow receive_sender="*"/>
  </policy>
</busconfig>
XML
    printf '[Resolve]\nFallbackDNS=\nLLMNR=no\nMulticastDNS=no\n' >"$RUN_DIR/full-systemd/resolved.conf"
    full_run_background dbus unshare --mount --propagation private bash -euc '
        mount --bind "$1/full-systemd" /run/systemd
        exec -a "$1/full-dbus" dbus-daemon --nofork --nopidfile \
            --config-file=/run/systemd/dbus.conf
    ' "$RUN_DIR" "$RUN_DIR"
    wait_for 5 test -S "$RUN_DIR/full-systemd/full-dbus.sock" || fail "the private D-Bus did not start"
    full_run_background resolved ip netns exec "$NS_A" unshare --mount --propagation private bash -euc '
        mount --bind "$1/full-systemd" /run/systemd
        mount --bind "$1/full-resolv.conf" /etc/resolv.conf
        mount --bind /run/systemd/resolved.conf /etc/systemd/resolved.conf
        export DBUS_SYSTEM_BUS_ADDRESS="unix:path=/run/systemd/full-dbus.sock"
        exec -a "$1/full-resolved" /usr/lib/systemd/systemd-resolved
    ' "$RUN_DIR" "$RUN_DIR"
    wait_for 10 full_client_namespace stub resolvectl status || {
        full_client_namespace stub resolvectl status >&2 || true
        cat "$RUN_DIR/full-resolved.log" "$RUN_DIR/full-dbus.log" >&2
        fail "the client resolver did not start"
    }
    full_client_namespace stub resolvectl dns "$A_PEER_IF" 192.168.50.1 ||
        fail "could not save a synthetic original DNS setting"
    full_client_namespace stub resolvectl domain "$A_PEER_IF" '~hikablue.test' ||
        fail "could not save an original specific DNS route"

    full_run_background dns-tunnel ip netns exec "$NS_SVC" dnsmasq --keep-in-foreground \
        --no-resolv --no-hosts --bind-interfaces --listen-address=10.80.1.100 \
        --address=/svc.hikablue.test/10.80.1.100 --pid-file="$RUN_DIR/full-dns-tunnel.server"
    full_run_background dns-underlay ip netns exec "$NS_EXIT" dnsmasq --keep-in-foreground \
        --no-resolv --no-hosts --bind-interfaces --listen-address=192.168.50.1 \
        --address=/svc.hikablue.test/192.168.50.1 --pid-file="$RUN_DIR/full-dns-underlay.server"
    wait_for 5 full_client_namespace stub dig +short +tries=1 +time=1 @192.168.50.1 svc.hikablue.test ||
        fail "synthetic underlay DNS server did not start"
    lab_as_root ip netns exec "$NS_A" ping -6 -c 1 -W 2 fd29:ab::1 >/dev/null ||
        fail "IPv6 baseline path did not work"
}

full_dns_ready() {
    full_client_namespace stub resolvectl dns tun0 | grep -Fq 10.80.1.100
}

full_verify() {
    wait_for 15 full_dns_ready || fail "the full tunnel did not install DNS"
    [ "$(full_client_namespace stub dig +short +tries=1 +time=2 svc.hikablue.test)" = 10.80.1.100 ] ||
        fail "the resolver did not use the DNS service through WireGuard"
    if full_client_namespace stub dig +tries=1 +time=1 @192.168.50.1 svc.hikablue.test >/dev/null 2>&1; then
        fail "underlay DNS traffic escaped the tunnel"
    fi
    if full_client_namespace stub dig +tcp +tries=1 +time=1 @192.168.50.1 svc.hikablue.test >/dev/null 2>&1; then
        fail "underlay DNS over TCP escaped the tunnel"
    fi
    if lab_as_root ip netns exec "$NS_A" ping -6 -c 1 -W 1 fd29:ab::1 >/dev/null 2>&1; then
        fail "IPv6 traffic escaped the IPv4 full tunnel"
    fi
    lab_as_root ip -n "$NS_A" -4 route show table 51820 | grep -Fq 'default dev tun0' ||
        fail "WireGuard default route is missing"
    wait_for 10 grep -Fq ' connected' "$RUN_DIR/client-a-cli.log" ||
        fail "vpn-cli did not prove tunnel connectivity"
    full_run_background peer-http ip netns exec "$NS_B" python3 -m http.server 8083 \
        --bind "$B_IP" --directory "$RUN_DIR/www"
    wait_for 5 lab_as_root ip netns exec "$NS_B" curl --noproxy '*' -fsS "http://$B_IP:8083/" ||
        fail "the synthetic peer listener did not start"
    if lab_as_root ip netns exec "$NS_A" curl --noproxy '*' --max-time 2 -fsS \
        "http://$B_IP:8083/" >/dev/null 2>&1; then
        fail "traffic between WireGuard clients escaped the node firewall"
    fi
    lab_as_root ip netns exec "$NS_EXIT" nft -j list ruleset |
        jq -e '[.nftables[] | .rule? // empty | select(.table | startswith("hk_wg_")) |
            select(any(.expr[]; has("drop"))) | .expr[] | .counter? // empty | .packets] |
            any(. > 0)' >/dev/null || fail "the peer probe did not hit the node firewall"
    echo "  OBSERVED: WireGuard traffic between clients hit the node drop rule"
    echo "  OBSERVED: default routing, original control/UDP paths, DNS in tunnel, underlay DNS and IPv6 blocked"
}

full_clock_ms() {
    python3 -c 'import time; print(time.monotonic_ns() // 1_000_000)'
}

full_verify_roaming() {
    local secondary="hkm4a1$RUN_TAG" secondary_host="hkm4vr$RUN_TAG" peer epoch initial_alias
    local started elapsed
    peer=$(lab_as_root ip netns exec "$NS_A" wg show tun0 public-key)
    epoch=$(session_epoch "$A_ID" alice "$A_TOKEN")
    initial_alias=$(lab_as_root ip -n "$NS_A" -j link show dev tun0 | jq -er '.[0].ifalias')
    lab_as_root ip -n "$NS_EXIT" addr add 192.168.51.1/24 dev "$BR_IF"
    make_client_link "$NS_A" "$secondary_host" "$secondary" 192.168.51.2
    started=$(full_clock_ms)
    lab_as_root ip -n "$NS_A" link set "$A_PEER_IF" down
    lab_as_root ip -n "$NS_A" -4 route replace default via 192.168.51.1 dev "$secondary"
    wait_for_tenths "$(( (HIKABLUE_MAX_ROAM_MS + 99) / 100 ))" curl_client_fast "$NS_A" ||
        fail "the tunnel did not carry HTTP after the underlay changed"
    elapsed=$(( $(full_clock_ms) - started ))
    [ "$elapsed" -le "$HIKABLUE_MAX_ROAM_MS" ] || fail "roaming took ${elapsed}ms, above the ${HIKABLUE_MAX_ROAM_MS}ms target"
    lab_as_root ip netns exec "$NS_EXIT" wg show hkwg0 endpoints |
        awk -v key="$peer" '$1 == key && $2 ~ /^192\.168\.51\.2:/ {roamed = 1} END {exit !roamed}' ||
        fail "the exit did not learn the new authenticated peer endpoint"
    [ "$(session_epoch "$A_ID" alice "$A_TOKEN")" = "$epoch" ] &&
        session_is_active "$A_ID" alice "$A_TOKEN" &&
        [ "$(lab_as_root ip -n "$NS_A" -j link show dev tun0 | jq -er '.[0].ifalias')" = "$initial_alias" ] &&
        lab_as_root ip -n "$NS_A" -4 addr show dev tun0 | grep -Fq "$A_IP/32" ||
        fail "roaming replaced the session, lease, or tunnel interface"
    [ "$(curl_client "$NS_B")" = hikablue-m4-ok ] || fail "B lost HTTP while A roamed"
    if full_client_namespace stub dig +tries=1 +time=1 @192.168.50.1 svc.hikablue.test >/dev/null 2>&1; then
        fail "the alternate underlay allowed direct DNS"
    fi
    [ "$(full_client_namespace stub dig +short +tries=1 +time=2 svc.hikablue.test)" = 10.80.1.100 ] ||
        fail "the tunnel resolver stopped serving DNS after roaming"
    lab_as_root ip -n "$NS_A" link set "$A_PEER_IF" up
    lab_as_root ip -n "$NS_A" -6 addr replace fd29:ab::2/64 dev "$A_PEER_IF" nodad
    lab_as_root ip -n "$NS_A" -4 route replace default via 192.168.50.254 dev "$A_PEER_IF"
    lab_as_root ip -n "$NS_A" link del "$secondary"
    lab_as_root ip -n "$NS_EXIT" addr del 192.168.51.1/24 dev "$BR_IF"
    wait_for_tenths "$(( (HIKABLUE_MAX_ROAM_MS + 99) / 100 ))" curl_client_fast "$NS_A" ||
        fail "HTTP did not recover on the original underlay"
    echo "  OBSERVED: roaming recovered HTTP in ${elapsed}ms (target <= ${HIKABLUE_MAX_ROAM_MS}ms) with the same session, lease, and DNS policy"
}

full_verify_mtu() {
    local rates
    lab_as_root ip netns exec "$NS_EXIT" nft '
        create table ip hk_lab_mtu;
        add chain ip hk_lab_mtu control { type filter hook output priority filter; policy accept; };
        add chain ip hk_lab_mtu forward { type filter hook forward priority filter; policy accept; };
        add rule ip hk_lab_mtu control icmp type destination-unreachable icmp code frag-needed drop;
        add rule ip hk_lab_mtu forward icmp type destination-unreachable icmp code frag-needed drop'
    lab_as_root ip -n "$NS_A" link set tun0 mtu 1500
    full_run_background bulk ip netns exec "$NS_SVC" iperf3 --server --one-off --forceflush \
        --bind 10.80.1.100 --pidfile "$RUN_DIR/full-iperf.server"
    wait_for 5 grep -Fq 'Server listening' "$RUN_DIR/full-bulk.log" || {
        cat "$RUN_DIR/full-bulk.log" >&2
        fail "TCP bulk server did not start"
    }
    lab_as_root ip netns exec "$NS_A" iperf3 --client 10.80.1.100 --bytes 4M --bidir --json \
        --connect-timeout 2000 >"$RUN_DIR/full-iperf.json" || fail "bidirectional TCP transfer failed with ICMP filtered"
    jq -e '(.end.sum_sent.bytes >= 4194304) and (.end.sum_received_bidir_reverse.bytes >= 4194304)' \
        "$RUN_DIR/full-iperf.json" >/dev/null || fail "the complete TCP payload did not arrive in each direction"
    rates=$(jq -er --argjson threshold "$HIKABLUE_MIN_TCP_MBIT" '
        [.end.sum_received.bits_per_second, .end.sum_received_bidir_reverse.bits_per_second]
        | map(. / 1000000)
        | select(all(. >= $threshold))
        | map(. * 10 | round / 10 | tostring) | join(" and ")' "$RUN_DIR/full-iperf.json") ||
        fail "TCP throughput fell below ${HIKABLUE_MIN_TCP_MBIT} Mbit/s in at least one direction"
    echo "  OBSERVED: TCP receiver rates were $rates Mbit/s (target >= ${HIKABLUE_MIN_TCP_MBIT} Mbit/s in each direction)"
    lab_as_root ip netns exec "$NS_EXIT" nft -j list ruleset |
        jq -e '[.nftables[] | .rule? // empty | select(.table | startswith("hk_wg_")) |
            select(any(.expr[]; has("mangle"))) |
            .expr[] | .counter? // empty | .packets] | length == 2 and all(. > 0)' >/dev/null ||
        fail "the node did not clamp MSS in both forwarding directions"
    lab_as_root ip -n "$NS_A" link set tun0 mtu 1400
    lab_as_root ip netns exec "$NS_EXIT" nft delete table ip hk_lab_mtu

    cat >"$RUN_DIR/full-udp.py" <<'PY'
import errno
import socket
import sys

limit = 1400 - 20 - 8
data = b"h" * limit
service = ("10.80.1.100", 8081)
with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
    sock.settimeout(8)
    if sys.argv[1] == "server":
        sock.bind(service)
        print("ready", flush=True)
        received, peer = sock.recvfrom(2048)
        assert received == data
        sock.sendto(received, peer)
    else:
        # Linux IP_MTU_DISCOVER with IP_PMTUDISC_DO sets DF.
        sock.setsockopt(socket.IPPROTO_IP, 10, 2)
        sock.connect(service)
        assert sock.send(data) == limit
        assert sock.recv(2048) == data
        try:
            sock.send(data + b"x")
        except OSError as error:
            assert error.errno == errno.EMSGSIZE
        else:
            raise AssertionError("sent an oversized datagram")
PY
    full_run_background udp ip netns exec "$NS_SVC" python3 "$RUN_DIR/full-udp.py" server
    wait_for 5 grep -Fxq ready "$RUN_DIR/full-udp.log" || fail "UDP boundary server did not start"
    lab_as_root ip netns exec "$NS_A" python3 "$RUN_DIR/full-udp.py" client ||
        fail "WireGuard did not enforce the UDP payload boundary"
    echo "  OBSERVED: TCP transferred 4 MiB each way with ICMP filtered, MSS clamps matched both directions, and UDP respected MTU"
}

full_verify_restored() {
    [ -z "$(lab_as_root ip -n "$NS_A" -4 rule show | grep -E '^110[01]:' || true)" ] ||
        fail "the client left full-tunnel policy rules installed"
    [ "$(lab_as_root ip netns exec "$NS_A" nft -j list tables |
        jq -r '.nftables[] | select(.table) | .table.name')" = hk_lab_client_unrelated ] ||
        fail "the client left its firewall installed or changed the unrelated table"
    lab_as_root ip -n "$NS_A" -4 route show default | grep -Fq 'via 192.168.50.254' ||
        fail "the client changed the original default route"
    full_client_namespace stub resolvectl dns "$A_PEER_IF" | grep -Fq 192.168.50.1 ||
        fail "the client changed the original DNS link configuration"
    full_client_namespace stub resolvectl domain "$A_PEER_IF" | grep -Fq '~hikablue.test' ||
        fail "the client changed the original DNS routing domain"
    lab_as_root ip netns exec "$NS_A" ping -6 -c 1 -W 2 fd29:ab::1 >/dev/null ||
        fail "IPv6 did not return after cleanup"
    [ "$(full_client_namespace stub dig +short +tries=1 +time=2 @192.168.50.1 svc.hikablue.test)" = 192.168.50.1 ] ||
        fail "the original DNS path did not return after cleanup"
    echo "  OBSERVED: original routing, DNS and IPv6 worked after full-tunnel cleanup"
}

full_epoch_applied() {
    local previous_epoch=$1 current_epoch
    current_epoch=$(session_epoch "$A_ID" alice "$A_TOKEN")
    [ "$current_epoch" -gt "$previous_epoch" ] &&
        grep -Fq "vpn-cli: session $A_ID provisioned at epoch $current_epoch " "$RUN_DIR/client-a-cli.log"
}

full_verify_backend_refresh() {
    local original_alias original_peer previous_epoch
    original_alias=$(lab_as_root ip -n "$NS_A" -j link show dev tun0 | jq -er '.[0].ifalias')
    original_peer=$(lab_as_root ip netns exec "$NS_A" wg show tun0 peers)
    previous_epoch=$(session_epoch "$A_ID" alice "$A_TOKEN")
    stop_root_owned_pid "$WG_AGENT_PID" TERM || fail "the original WireGuard backend did not stop"
    if full_client_namespace stub dig +tries=1 +time=1 @192.168.50.1 svc.hikablue.test >/dev/null 2>&1; then
        fail "the full tunnel leaked DNS during the backend outage"
    fi
    start_agent "$TARGET_PORT" "$RUN_DIR/agent-wireguard-refreshed.log"
    wait_for 35 full_epoch_applied "$previous_epoch" ||
        fail "client A did not update after backend replacement"
    wait_for 15 curl_client "$NS_A" || fail "A did not regain HTTP after backend replacement"
    wait_for 15 curl_client "$NS_B" || fail "B did not regain HTTP after backend replacement"
    [ "$(lab_as_root ip -n "$NS_A" -j link show dev tun0 | jq -er '.[0].ifalias')" = "$original_alias" ] ||
        fail "the full tunnel replaced its interface while the backend recovered"
    [ "$(lab_as_root ip netns exec "$NS_A" wg show tun0 peers)" != "$original_peer" ] ||
        fail "A retained the old backend WireGuard key"
    if full_client_namespace stub dig +tries=1 +time=1 @192.168.50.1 svc.hikablue.test >/dev/null 2>&1; then
        fail "the full tunnel leaked DNS after backend recovery"
    fi
    echo "  OBSERVED: the full client updated its peer in place and kept the underlay DNS block"
}

full_verify_crash_recovery() {
    local tag=full-crash info="$RUN_DIR/full-crash-session-info.json" initial_id new_id manager alias
    start_client_supervisor "$NS_A" crash-client "$tag"
    initial_id=$(client_info_field "$info" '.sessionId')
    manager=$(lab_as_root cat "$RUN_DIR/$tag-state/$initial_id/manager.pid")
    alias=$(lab_as_root ip -n "$NS_A" -j link show dev tun0 | jq -er '.[0].ifalias')
    stop_root_owned_pid "$manager" KILL || fail "could not terminate the full-tunnel client abruptly"
    lab_as_root ip -n "$NS_A" link show dev tun0 >/dev/null ||
        fail "the crash did not leave an interface for the recovery test"
    lab_as_root mv "$info" "$RUN_DIR/full-crash-old.json"
    start_client_supervisor "$NS_A" recovered-client "$tag"
    new_id=$(client_info_field "$info" '.sessionId')
    [ "$new_id" != "$initial_id" ] || fail "the recovered client reused the old session"
    [ "$(lab_as_root ip -n "$NS_A" -j link show dev tun0 | jq -er '.[0].ifalias')" != "$alias" ] ||
        fail "the recovered client kept the old interface owner"
    [ "$(curl_client "$NS_A")" = hikablue-m4-ok ] || fail "the recovered full tunnel did not carry HTTP"
    [ "$(curl_client "$NS_B")" = hikablue-m4-ok ] || fail "client B lost HTTP during full-tunnel recovery"
    manager=$(lab_as_root cat "$RUN_DIR/$tag-state/$new_id/manager.pid")
    stop_root_owned_pid "$manager" TERM || fail "the recovered manager did not stop cleanly"
    api -X DELETE -H 'X-Subject: crash-client' \
        -H "X-Session-Token: $(client_info_field "$RUN_DIR/full-crash-old.json" '.sessionToken')" \
        "$CTRL_URL/v1/sessions/$initial_id" >/dev/null
    full_verify_restored
    echo "  OBSERVED: a new client recovered the orphaned WireGuard resources and left B connected"
}
