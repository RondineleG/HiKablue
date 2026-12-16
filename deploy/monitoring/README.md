# HiKablue monitoring

Run Prometheus on the control host or use an existing private monitoring
proxy for the exact `/metrics` path. The application listener stays on
loopback. Keep the metrics path out of any public proxy mapping. Grafana
needs only read access to Prometheus; it never receives the scrape bearer.

1. Generate a dedicated random bearer of at least 32 bytes and store it as
   a protected control-plane credential. Set
   `VpnControl__Metrics__Enabled=true` and
   `VpnControl__Metrics__TokenFile` to its private file path. For systemd,
   add the encrypted credential in a local service drop-in and point the
   configuration at its delivered credential file. Use the same value in
   the monitoring service's private token file. Rotate both together.
2. Use [prometheus.yml](prometheus.yml) and [alerts.yml](alerts.yml) on the
   monitoring host. Set the target and CA path to match the approved TLS
   listener. The example uses the loopback control listener and a certificate
   valid for its IP. Keep the Prometheus interface itself private.
3. Copy the files in [provisioning](provisioning/) into the corresponding
   Grafana provisioning directories and [the dashboard](dashboards/hikablue.json)
   to the provider's configured path. Set the Prometheus datasource URL to
   its private address. The dashboard leaves missing data as a gap.

## Signals and response

| Signal | Meaning and response |
| --- | --- |
| Prometheus `up` and scrape alert | An unavailable or missing scrape persists for one minute. Check service liveness, route, CA and credential independently. |
| HTTP latency and response classes | The histogram measures completed requests, including long-lived gRPC stream duration when the stream ends. The error rule detects more than 0.1 server errors per second for five minutes. Inspect logs and readiness. |
| Database `up` | A scrape can succeed while PostgreSQL is unavailable. The database alert waits one minute. Check connectivity and follow the PostgreSQL runbook. Session and outbox gauges disappear while database queries fail. |
| Nodes and tunnel activity | A heartbeat older than 30 seconds is stale. The dashboard distinguishes recent nodes, healthy nodes, and stale nodes still in the registry. Missing/unhealthy nodes are excluded from tunnel aggregates. A reported numeric zero remains visible. Investigate mTLS heartbeat or engine failures. |
| Session and outbox indicators | Live session states and commands waiting for acknowledgment are gauges. Dispatcher attempts and failures are process counters. Verify the agent stream and reconciliation if queued commands accumulate. |

Tunnel gauges combine the latest nonnegative values from fresh healthy
nodes. They can fall when a node restarts or stops reporting. Treat them as
snapshots. The exporter uses only constant metric names and fixed status
labels. It excludes node IDs, session IDs, HTTP paths, headers, and secrets.
Scheduled backups remain visible to the local systemd timer and logs.
Where node_exporter's systemd collector is available, monitor the failed
state of `hikablue-backup.service` and review the last verified backup
timestamp in the backup metadata. This control exporter does not read
backup archives or publish their paths.

## Forward metrics to RoggoR

Run an OpenTelemetry Collector Contrib on the control host with [roggor-collector.yml](roggor-collector.yml). Set `HIKABLUE_METRICS_TARGET` to the HiKablue HTTPS listener's host and port and `ROGGOR_OTLP_ENDPOINT` to the private HTTPS origin of RoggoR on the VPN. Mount the existing HiKablue scrape token and CA, the RoggoR CA, and a writable persistent directory at `/var/lib/otelcol/roggor` for the export queue. Supply `ROGGOR_API_KEY` through the Collector's service environment and bind its key ID to `HiKablue` in RoggoR under `Otlp:MetricSources`.

The Collector scrapes the loopback endpoint with its dedicated credential and sends OTLP/HTTP JSON with gzip to `/v1/metrics` over the VPN. The resource processor sets the producer identity to `HiKablue`. RoggoR derives the series identifier from the metric dimensions. The included filter retains the `hikablue_` operational metrics. Keep the Prometheus alerting path for scrape health and for the alert rules below. [Prometheus receiver configuration](https://github.com/open-telemetry/opentelemetry-collector-contrib/blob/v0.118.0/receiver/prometheusreceiver/README.md)

Validate the configuration with `otelcol-contrib validate --config=roggor-collector.yml` using the environment and mounted files. Then query `GET /api/v1/metrics?service=HiKablue&name=hikablue_sessions` with a RoggoR application key. The same active series should rise when a peer is provisioned and fall after the node confirms removal. Stop the forwarding Collector to roll back the integration and keep the local scrape active.

## Verify and roll back

Run these commands with Prometheus 3 and the scraper's real credential
files in place. The rule fixture covers healthy scrape, missing or failed
scrape, database failure, and unhealthy or stale node data. It verifies
that scrape, database and node alerts clear when their input recovers.

```bash
cd deploy/monitoring
promtool check config prometheus.yml
promtool test rules alerts.test.yml
```

The .NET HTTP suite checks credential isolation, metric cardinality,
zero vs missing values, and live PostgreSQL and node failure. In a
supported lab, stop a node agent, wait for the 30-second freshness
window, and stop the test PostgreSQL instance. Verify that each alert
and dashboard panel shows the intended state before restoring both.
Record the node and database recovery times independently. To roll back,
disable the endpoint and remove the scrape job, rules, and dashboard
provisioning. Keep normal service and backup checks active.

## Live recovery lab

On a dedicated, disposable Linux runner with native Docker and the
[session lab prerequisites](../../tests/lab/session-e2e.md), run
`bash tests/lab/session-e2e.sh --monitoring`. The pinned containers share
the runner network to reach the loopback-only HTTPS listener. They listen
only on random loopback ports. Each reads a separate directory, including
a disposable credential. No dashboard or database ports are published.

The test provisions nine panels, queries Prometheus through the Grafana
data source and stops the lab agent and database. The database and healthy
node samples must fall to zero. Three alerts must fire while the scrape
remains healthy. Restarting PostgreSQL and then the agent must restore each
sample to one and clear the alerts. Times include scrape latency. Keep the
production rule durations intact. If a query fails, check the TLS chain,
the dedicated token file and the data source UID. The exit trap removes
only containers created by this run.
