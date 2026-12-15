#!/usr/bin/env bash
# Sourced only by session-e2e.sh. Both clusters belong to its private run directory.
# shellcheck disable=SC2154
start_streaming_standby() {
    STANDBY_PORT=$1
    local conn
    printf '127.0.0.1:%s:replication:%s:%s\n' "$PGPORT" "$(id -un)" "$PGPASSWORD" >"$RUN_DIR/replica.pass"
    conn="host=127.0.0.1 port=$PGPORT user=$(id -un) passfile=$RUN_DIR/replica.pass"
    env -u PGPASSWORD "$PGBIN/pg_basebackup" -d "$conn" -D "$RUN_DIR/standby" \
        --no-password --write-recovery-conf --wal-method=stream --checkpoint=fast
    "$PGBIN/pg_ctl" -D "$RUN_DIR/standby" -l "$RUN_DIR/standby.log" \
        -o "-p $STANDBY_PORT -k $RUN_DIR -h 127.0.0.1" -t 30 -w start
    [ "$(PGPORT=$STANDBY_PORT psql_lab 'SELECT pg_is_in_recovery()')" = t ] ||
        fail "replica is not in recovery"
}

replica_replayed() {
    [ "$(PGPORT=$STANDBY_PORT psql_lab "SELECT pg_last_wal_replay_lsn() >= '$1' AND EXISTS
        (SELECT FROM pg_stat_wal_receiver WHERE status='streaming')")" = t ]
}

failover_clock() { python3 -c 'import time; print(time.monotonic_ns() // 1000000)'; }

promote_application_standby() {
    local lsn start promoted ready
    lsn=$(psql_lab 'SELECT pg_current_wal_flush_lsn()')
    [[ "$lsn" =~ ^[0-9A-F]+/[0-9A-F]+$ ]] || fail "invalid WAL position"
    wait_for 20 replica_replayed "$lsn" || fail "standby missed the application checkpoint"
    start=$(failover_clock)
    "$PGBIN/pg_ctl" -D "$PGDATA" -m immediate -w -t 15 stop
    if "$PGBIN/pg_isready" -h 127.0.0.1 -p "$PGPORT" -t 1; then
        fail "old writer is reachable"
    fi
    mv "$PGDATA" "$RUN_DIR/fenced-primary"
    ready=$(curl --cacert "$RUN_DIR/pki/ca/ca.crt" --max-time 10 -sS -o /dev/null \
        -w '%{http_code}' "$CTRL_URL/health/ready")
    [ "$ready" = 503 ] || fail "readiness did not detect database loss"

    stop_agent
    kill_user_pid "$CTRL_PID"
    wait "$CTRL_PID" 2>/dev/null || true
    CTRL_PID=""
    "$PGBIN/pg_ctl" -D "$RUN_DIR/standby" -w -t 30 promote
    PGPORT=$STANDBY_PORT
    [ "$(psql_lab 'SELECT pg_is_in_recovery()')" = f ] || fail "promotion failed"
    psql_lab 'CREATE TABLE failover_probe (id integer PRIMARY KEY); INSERT INTO failover_probe VALUES (1)' >/dev/null
    [ "$(psql_lab 'SELECT id FROM failover_probe')" = 1 ] || fail "new primary did not commit"
    promoted=$(failover_clock)
    [ "$(backup_audit_state)" = "$BACKUP_AUDIT_STATE" ] || fail "revocation lost during promotion"
    start_control "$RUN_DIR/promoted-control.log"
    start_agent "$CTRL_PORT" "$RUN_DIR/promoted-agent.log"
    wait_for 20 node_registered || fail "no agent registration after promotion"
    wait_for_tenths 200 session_is_active "$A_ID" alice "$A_TOKEN" || fail "lost active session"
    [ "$(lease_count "$A_ID")" = 1 ] || fail "lease missing after promotion"
    [ "$(psql_lab "select host(virtual_ip) from sessions where session_id='$A_ID'")" = "$A_IP" ] ||
        fail "virtual IP changed after promotion"
    [ "$(curl_client_fast "$NS_A")" = hikablue-m4-ok ] || fail "client HTTP failed after promotion"
    printf 'STREAMING FAILOVER LAB: write=%s ms, verified application=%s ms, audited revocation and active lease retained\n' \
        "$((promoted - start))" "$(($(failover_clock) - start))"
}
