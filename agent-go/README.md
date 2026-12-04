# agent-go — vpn-agent

`vpn-agent` (Go) reads engine metrics and applies peer commands from the
control plane over the authenticated gRPC `NodeChannel` in `-serve` mode.

Milestone 1 slice (telemetry):

- `FetchMetrics(ctx, socketPath)` — dials `/run/vpn/engine.sock`, sends a
  `{"request_id":"req-1","version":1,"op":"GetMetrics","payload":{}}` envelope
  (u32-BE length + JSON), checks the echoed `request_id`, and decodes the
  counters from `result`. The context deadline is applied to the socket, so a silent peer
  cannot stall the collection loop (`metrics_test.go` reproduces that case).
- `cmd/vpn-agent` — one-shot CLI: `vpn-agent --metrics-sock PATH [--timeout 2s]`
  prints the decoded counters as JSON.

In `-serve` mode the agent opens the engine's control socket, registers the
backend instance and handles provisioning, revocation and reconciliation.
It records peer expiration deadlines in its private state directory and
checks snapshot IPs and active key epochs against the engine before applying
changes. See the [Debian runbook](../deploy/debian/README.md) for certificates
and service settings, or the [session lab](../tests/lab/session-e2e.md) to
observe the full path.

Run tests with `go test ./...` and build with `go build ./cmd/vpn-agent`.

For the WireGuard lab, use `-serve` with `-wireguard-interface`,
`-wireguard-private-key`, `-wireguard-cidr` and `-wireguard-endpoint`.
Use an owner-only file for the local node key and a private `-state-dir`.
The agent creates and owns the interface. The lab uses `-wireguard-netns`
to put it in the exit namespace. A failed ownership probe reports degraded
health. A successful probe that finds the interface missing or replaced
triggers a supervised restart. Reproduce provisioning, connectivity and
revocation with [the WireGuard session lab](../tests/lab/session-e2e.md).
