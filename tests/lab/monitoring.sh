#!/usr/bin/env bash
# Sourced by session-e2e.sh on a dedicated Linux runner with native Docker.
# shellcheck disable=SC2154
prom_image=prom/prometheus@sha256:d936808bdea528155c0154a922cd42fd75716b8bb7ba302641350f9f3eaeba09
graf_image=grafana/grafana@sha256:70d9599b186ce287be0d2c5ba9a78acb2e86c1a68c9c41449454d0fc3eeb84e8
prom_id=
graf_id=

stop_monitoring() {
    local id
    for id in "$graf_id" "$prom_id"; do
        if [ -n "$id" ]; then docker rm -f "$id" >/dev/null || true; fi
    done
}

prepare_monitoring() {
    PROM_PORT=$1
    GRAF_PORT=$2
    local prom="$RUN_DIR/prom" graf="$RUN_DIR/graf"
    mkdir -p "$prom" "$graf"
    openssl rand -hex 32 >"$prom/control.token"
    openssl rand -hex 32 >"$graf/admin"
    printf 'user = "admin:%s"\n' "$(cat "$graf/admin")" >"$RUN_DIR/grafana.curl"
    cp "$RUN_DIR/pki/ca/ca.crt" "$prom/control-ca.crt"
    cp deploy/monitoring/alerts*.yml "$prom/"
    sed "s/127.0.0.1:7443/127.0.0.1:$CTRL_PORT/" deploy/monitoring/prometheus.yml >"$prom/prometheus.yml"
    cp -r deploy/monitoring/{provisioning,dashboards} "$graf/"
    sed -i "s/127.0.0.1:9090/127.0.0.1:$PROM_PORT/" "$graf/provisioning/datasources/hikablue.yml"
    control_settings+=("VpnControl__Metrics__Enabled=true" "VpnControl__Metrics__TokenFile=$prom/control.token")
}

grafana() {
    curl --noproxy '*' -fsS --max-time 4 --config "$RUN_DIR/grafana.curl" "http://127.0.0.1:$GRAF_PORT/api/$1"
}

monitor_sample() {
    local query=$1 value=$2
    grafana "datasources/proxy/uid/hikablue-prometheus/api/v1/query?query=$query" |
        jq -e --arg expected "$value" '.status=="success" and (.data.result|length)==1 and .data.result[0].value[1]==$expected'
}

alert_state() {
    local name=$1 expected=$2
    curl --noproxy '*' -fsS --max-time 4 "http://127.0.0.1:$PROM_PORT/api/v1/rules" |
        jq -e --arg name "$name" --arg expected "$expected" '
            [.data.groups[].rules[] | select(.name==$name and .health=="ok") | .state] == [$expected]'
}

monitoring_lab() {
    local root=/etc/hikablue-monitoring user start alert
    user="$(id -u):$(id -g)"
    local -a restricted=(--user "$user" --cap-drop=ALL --security-opt=no-new-privileges)
    local -a prom_mount=(-v "$RUN_DIR/prom:$root:ro" -w "$root")
    docker run --rm --network none "${restricted[@]}" "${prom_mount[@]}" --entrypoint /bin/promtool "$prom_image" check config prometheus.yml
    docker run --rm --network none "${restricted[@]}" "${prom_mount[@]}" --entrypoint /bin/promtool "$prom_image" test rules alerts.test.yml
    prom_id=$(docker run -d --network host "${restricted[@]}" "${prom_mount[@]}" "$prom_image" \
        --config.file="$root/prometheus.yml" --storage.tsdb.path=/tmp/data \
        --web.listen-address="127.0.0.1:$PROM_PORT")
    graf_id=$(docker run -d --network host "${restricted[@]}" -v "$RUN_DIR/graf:$root:ro" \
        -e GF_SERVER_HTTP_ADDR=127.0.0.1 -e GF_SERVER_HTTP_PORT="$GRAF_PORT" \
        -e GF_PATHS_DATA=/tmp/data -e GF_PATHS_PLUGINS=/tmp/plugins -e GF_PATHS_LOGS=/tmp/logs \
        -e GF_PATHS_PROVISIONING="$root/provisioning" -e GF_SECURITY_ADMIN_PASSWORD__FILE="$root/admin" \
        -e GF_ANALYTICS_REPORTING_ENABLED=false -e GF_ANALYTICS_CHECK_FOR_UPDATES=false \
        -e GF_PLUGINS_PREINSTALL_DISABLED=true "$graf_image")
    wait_for 60 grafana health || fail "Grafana startup failed"
    grafana dashboards/uid/hikablue-operations | jq -e '.dashboard.panels | length == 9' >/dev/null ||
        fail "dashboard provisioning failed"
    wait_for 60 monitor_sample hikablue_database_up 1 || fail "database metric unavailable through Grafana"
    wait_for 30 monitor_sample hikablue_nodes_healthy 1 || fail "agent missing from dashboard data"
    log "stop the lab agent and database, preserving the control process"
    stop_agent
    "$PGBIN/pg_ctl" -D "$PGDATA" -m fast -w stop
    wait_for 60 monitor_sample hikablue_database_up 0 || fail "database failure not visible"
    wait_for 60 monitor_sample hikablue_nodes_healthy 0 || fail "agent loss not visible"
    for alert in HiKablueDatabaseUnavailable HiKablueNodeTelemetryStale HiKablueNoHealthyNodes; do
        wait_for 120 alert_state "$alert" firing || fail "$alert did not fire"
        echo "OBSERVED: $alert firing"
    done
    alert_state HiKablueScrapeUnavailable inactive >/dev/null || fail "exporter itself failed"
    start=$SECONDS
    "$PGBIN/pg_ctl" -D "$PGDATA" -l "$RUN_DIR/postgres.log" -o "-p $PGPORT -k $RUN_DIR" -w start
    wait_for 60 monitor_sample hikablue_database_up 1 || fail "database failed to recover"
    echo "OBSERVED: database recovery visible in $((SECONDS-start)) seconds"
    start=$SECONDS
    start_agent "$CTRL_PORT" "$RUN_DIR/monitor-reconnect.log"
    wait_for 60 monitor_sample hikablue_nodes_healthy 1 || fail "agent failed to recover"
    echo "OBSERVED: node recovery visible in $((SECONDS-start)) seconds"
    for alert in HiKablueDatabaseUnavailable HiKablueNodeTelemetryStale HiKablueNoHealthyNodes; do
        wait_for 45 alert_state "$alert" inactive || fail "$alert did not clear"
    done
    echo "PASS: nine panels, live Grafana queries and three alerts fired and cleared"
}
