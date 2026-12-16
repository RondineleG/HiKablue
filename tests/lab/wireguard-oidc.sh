#!/usr/bin/env bash
# Helpers for the signed OIDC exercise in session-e2e.sh.

start_oidc_issuer() {
    python3 tests/lab/signed-oidc-issuer.py "$RUN_DIR" >"$RUN_DIR/oidc-issuer.log" 2>&1 &
    OIDC_PID=$!
    wait_for 10 test -s "$RUN_DIR/issuer" || fail "the lab issuer did not start"
    export SSL_CERT_FILE="$RUN_DIR/pki/ca/ca.crt"
    export VpnControl__UserAuthentication__Enabled=true
    VpnControl__UserAuthentication__Authority=$(cat "$RUN_DIR/issuer")
    export VpnControl__UserAuthentication__Authority
    export VpnControl__UserAuthentication__Audience=hikablue-api
    export VpnControl__UserAuthentication__RequiredScope=vpn.sessions
    control_settings+=("VpnControl__NodePools__exit-node=10.80.1.0/24")
    control_settings+=("VpnControl__SessionAutomation__Grants__review__Subject=norand-lab-service"
        "VpnControl__SessionAutomation__Grants__review__NodeId=exit-node"
        "VpnControl__SessionAutomation__Grants__review__MaxTtlSeconds=120")
}

stop_oidc_issuer() {
    kill_user_pid "${OIDC_PID:-}"
}

oidc_grant_rotated() {
    lab_as_root jq -e '.refresh_token == "lab-refresh-two"' "$RUN_DIR/oauth-state/login.json"
}

oidc_original_expired() {
    [ "$(date +%s)" -gt "$(cat "$RUN_DIR/original-expiry")" ]
}

verify_wireguard_oidc() {
    local id address manager ca="$RUN_DIR/pki/ca/ca.crt" login="$RUN_DIR/oauth-state/login.json"
    log "exercise signed device login and access-token renewal against the control plane"
    lab_as_root install -d -m 0700 "$RUN_DIR/oauth-state"
    lab_as_root "$VPN_CLI" login --issuer "$VpnControl__UserAuthentication__Authority" \
        --client-id hikablue-lab --scope 'vpn.sessions offline_access' --control-url "$CTRL_URL" \
        --oidc-token-file "$login" --issuer-ca-cert "$ca"
    lab_as_root sh -c 'echo "$$" >"$1"; shift; exec "$@"' sh "$RUN_DIR/device-manager.pid" \
        "$VPN_CLI" --control-url "$CTRL_URL" --node-id exit-node --ca-cert "$ca" \
        --oidc-token-file "$login" --issuer-ca-cert "$ca" --remote 192.168.50.1:51820 \
        --wireguard-route 10.80.1.100/32 --netns "$NS_A" --state-dir "$RUN_DIR/device-state" \
        --session-info "$RUN_DIR/device-session.json" >"$RUN_DIR/device.log" 2>&1 &
    wait_for_tenths 50 test -s "$RUN_DIR/device-manager.pid" || fail "the device client did not start"
    manager=$(lab_as_root cat "$RUN_DIR/device-manager.pid")
    lab_register_root_pid "$manager" "$RUN_DIR"
    wait_for 20 test -s "$RUN_DIR/device-session.json" || { tail -20 "$RUN_DIR/device.log" >&2; fail "signed login did not create a session"; }
    wait_for 15 curl_client "$NS_A" || fail "the signed login tunnel did not carry HTTP"
    id=$(client_info_field "$RUN_DIR/device-session.json" '.sessionId')
    address=$(client_info_field "$RUN_DIR/device-session.json" '.virtualIp')
    wait_for 40 oidc_grant_rotated || { tail -20 "$RUN_DIR/device.log" >&2; fail "the bearer did not renew"; }
    wait_for 20 oidc_original_expired || fail "the original bearer did not expire during the test"
    [ "$(curl_client "$NS_A")" = hikablue-m4-ok ] || fail "HTTP failed after the original signed bearer expired"
    api -H "X-Admin-Token: $ADMIN_TOKEN" "$CTRL_URL/v1/sessions/$id" |
        jq -e --arg ip "$address" '.data.status == "active" and .data.virtualIp == $ip' >/dev/null ||
        fail "the bearer renewal changed the active session or address"
    [ "$(psql_lab "SELECT count(*) FROM sessions WHERE owner_subject = 'device-user'")" = 1 ] ||
        fail "the CLI created a second session during bearer renewal"
    stop_root_owned_pid "$manager" TERM || fail "the authenticated client did not stop"
    echo "session-e2e (wireguard-oidc): PASS — signed device login, bearer rotation, and HTTP after original expiry"
}

verify_wireguard_automation() {
    local id manager ca="$RUN_DIR/pki/ca/ca.crt" info="$RUN_DIR/automation-session.json"
    log "exercise a bounded service session and revoke its WireGuard peer"
    lab_as_root sh -c 'echo "$$" >"$1"; shift; exec "$@"' sh "$RUN_DIR/automation-manager.pid" \
        "$VPN_CLI" --control-url "$CTRL_URL" --node-id exit-node --ca-cert "$ca" \
        --access-token-file "$RUN_DIR/automation-token" --remote 192.168.50.1:51820 --ttl-seconds 60 \
        --wireguard-route 10.80.1.100/32 --netns "$NS_B" --state-dir "$RUN_DIR/automation-state" \
        --session-info "$info" >"$RUN_DIR/automation.log" 2>&1 &
    wait_for_tenths 50 test -s "$RUN_DIR/automation-manager.pid" || fail "the automation client did not start"
    manager=$(lab_as_root cat "$RUN_DIR/automation-manager.pid")
    lab_register_root_pid "$manager" "$RUN_DIR"
    wait_for 20 test -s "$info" || { tail -20 "$RUN_DIR/automation.log" >&2; fail "automation did not create a session"; }
    wait_for 15 curl_client "$NS_B" || fail "the automation tunnel did not carry HTTP"
    id=$(client_info_field "$info" '.sessionId')
    [ "$(psql_lab "select count(*) from sessions where session_id = '$id' and node_id = 'exit-node'
        and owner_subject like 'automation:%' and status = 'Active'
        and expires_at - created_at <= interval '120 seconds'")" = 1 ] || fail "automation session exceeded the service grant"
    stop_root_owned_pid "$manager" TERM || fail "automation client did not stop"
    automation_revoked() {
        [ "$(psql_lab "select status from sessions where session_id = '$id' and expires_at > now()")" = Revoked ] &&
            [ "$(lease_count "$id")" = 0 ]
    }
    wait_for 20 automation_revoked || fail "the automation peer removal was not acknowledged"
    if curl_client "$NS_B" >/dev/null; then fail "HTTP continued after automation revocation"; fi
    echo "session-e2e (wireguard-automation): PASS — signed service scope, authorized node, HTTP, and confirmed revocation"
}
