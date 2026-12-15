# HiKablue

**An educational VPN, built in public and explained in three languages.**

HiKablue follows one packet end to end: from a Linux client's TUN interface, through a tunnel, across an exit node, and back — then builds the services that provision, monitor, and revoke that connection. Every milestone ships working code *and* the chapter that explains it, so the repository doubles as a course on systems networking in Rust, Go, and C#.

- **Rust** — packet processing where latency and memory control matter (`vpn-engine`, `vpn-cli`)
- **Go** — node operations where concurrency stays simple (`vpn-agent`)
- **C#/.NET** — the control plane where identity and state live (`vpn-control`)
- **Lab target** — Debian 13 (reference), Debian 12 (compatibility check), isolated `netns` environments

## Architecture

```
┌────────────┐   HTTPS    ┌──────────────────┐
│  client    │───────────▶│   vpn-control    │  sessions, IPs,
│  vpn-cli   │            │    (C#/.NET)     │  revocation, state
└─────┬──────┘            └────────▲─────────┘
      │                          │ gRPC + mTLS NodeChannel
      │ UDP (test traffic)  ┌────┴──────┐
      │                     │ vpn-agent │
      ▼                     │   (Go)    │
┌────────────┐   Unix sock  └───────────┘
│ vpn-engine │◀──────────────────┘
│   (Rust)   │  GetMetrics + peer control
└─────┬──────┘
      │ TUN
      ▼
  node kernel
```

Tunneled traffic flows client → engine (UDP in the lab) — the agent stays on the control path.

| Component | Role | Status |
|---|---|---|
| `engine-rust/` | IPv4 TUN ↔ UDP, `GetMetrics`, multi-peer ChaCha20-Poly1305, peer lifecycle and client supervision | Lab dataplane and same-session recovery validated |
| `agent-go/` | Metrics fetcher, `vpn-agent -serve`, mTLS node channel, snapshot reconciliation and local lease expiry | Lab provisioning, revocation and recovery validated |
| `control-dotnet/` | PostgreSQL/EF Core, IPAM, session API, SPIFFE mTLS, outbox and lease reaper. The telemetry lab uses the authenticated NodeChannel. The [legacy HTTP fixture](docs/heartbeat-migration.md) remains available for rollback testing. | Lab session lifecycle and database recovery validated |
| `proto/` | gRPC `NodeChannel` definitions and generated Go/C# bindings | Delivered in M3 |

The custom UDP transport exists **only for isolated lab exercises** with test traffic. The roadmap specifies a WireGuard backend before real traffic is carried.

## Milestones

Keep this table current: every milestone change set updates the status and links the PR that delivered it.

| # | Milestone | Status |
|---|---|---|
| 0 | Foundation — monorepo + toolchains | **Delivered** — Rust, Go, and C# all run real components; versions pinned (`rust-toolchain.toml`, `global.json`, `go.mod` + `.go-version`) |
| 1 | **Telemetry** — metrics socket, Go fetcher, C# heartbeat registry | **Delivered** — [PR #6](https://github.com/RondineleG/HiKablue/pull/6); hardened in [PR #8](https://github.com/RondineleG/HiKablue/pull/8) (registry snapshots, heartbeat token auth, payload limits, node expiry, coverage-gate self-tests) |
| 2 | Raw TUN ↔ UDP tunnel | **Delivered** in [PR #4](https://github.com/RondineleG/HiKablue/pull/4) — ping verified both ways on Debian 12/13 (delivered out of order, ahead of milestone 1) |
| 3 | Control plane — PostgreSQL, IPAM, session states, outbox and mTLS `NodeChannel` | **Components delivered** in [PR #11](https://github.com/RondineleG/HiKablue/pull/11), [PR #12](https://github.com/RondineleG/HiKablue/pull/12) and [PR #13](https://github.com/RondineleG/HiKablue/pull/13). M4 integrated them with the running Go agent and Rust engine. |
| 4 | End-to-end session — encrypted Rust backend, peer lifecycle, local expiration and reconciliation | **Validated in the lab** — [PR #14](https://github.com/RondineleG/HiKablue/pull/14) added the protected dataplane and [PR #21](https://github.com/RondineleG/HiKablue/pull/21) integrated it. The [session lab](tests/lab/session-e2e.md) verifies two-client HTTP, loss of gRPC, expiry and lease release after confirmation. |
| 5 | Debian deployment, restart recovery, backups and route rollback | **Recovery validated in the lab** — [PR #26](https://github.com/RondineleG/HiKablue/pull/26) delivered same-session recovery. [PR #27](https://github.com/RondineleG/HiKablue/pull/27) verified recovery after engine restart and database restore. [PR #46](https://github.com/RondineleG/HiKablue/pull/46) adds fenced PostgreSQL promotion and checks that an audited revocation survives a logical restore. [PR #29](https://github.com/RondineleG/HiKablue/pull/29) verifies install, upgrade, and rollback with systemd on Debian 13. |
| 6 | WireGuard — agent backend and client configuration | **IPv4 split and full tunnels validated in the lab** — independent WireGuard clients reached the private HTTP service. The full profile adds restricted underlay paths, per-link DNS, NAT, and recovery. [PR #29](https://github.com/RondineleG/HiKablue/pull/29) · [PR #30](https://github.com/RondineleG/HiKablue/pull/30) · [Chapter 7](book/en/ch07-full-tunnel-operation.md) |
| Post-MVP | Managed WireGuard clients and operations | Device login, bearer renewal, systemd client recovery, dashboard, owner quotas, roaming measurements, backup scheduling, TLS replication, and certificate issuance. [PR #31](https://github.com/RondineleG/HiKablue/pull/31) · [Chapter 8](book/en/ch08-managed-client-operations.md) |

The M2 point-to-point test verifies virtual-IP ping. The M4/M5 lab adds IPv4
forwarding and an isolated HTTP service through the exit node.

The packaged TUN release upgrade and rollback were verified on an isolated
Debian 13 VM with systemd. The WireGuard full-tunnel laboratory verifies
default routing, DNS, outbound IPv6 blocking, NAT, packet sizing, and
recovery. [Debian runbook](deploy/debian/README.md#wireguard-systemd-profile) · [Remaining work](vpn-debian-specification.md#remaining-work)

### Operational checks

| Area | What the repository verifies | Next deployment check |
|---|---|---|
| [Database recovery](docs/postgres-failover.md) · [#46](https://github.com/RondineleG/HiKablue/pull/46) | The streaming lab times the first commit and checks client HTTP recovery, audit and lease state after promotion. | Measure recovery and data loss with deployment-specific fencing and replica lag. |
| [Network acceptance](docs/wireguard-network-acceptance.md) · [#45](https://github.com/RondineleG/HiKablue/pull/45) | Isolated split and full profiles with two-client HTTP sampling, roaming and signed renewal checks | Agree on thresholds and record results on authorized target networks. |
| [Telemetry migration](docs/heartbeat-migration.md) · [#50](https://github.com/RondineleG/HiKablue/pull/50) | NodeChannel recovery and reversible HTTP disablement with versioned systemd credentials | Observe legacy callers and obtain owner approval before removing the route. |
| [Monitoring](deploy/monitoring/README.md) · [#51](https://github.com/RondineleG/HiKablue/pull/51) | Live Grafana queries and three Prometheus alerts firing and clearing in the lab | Confirm notification delivery to the deployment on-call team. |
| [Security checks](docs/ci-runbook.md#dependency-and-secret-scanning) · [#44](https://github.com/RondineleG/HiKablue/pull/44) | Dependency and secret scans plus a pre-signing ruleset check | Activate and verify the required check on main and obtain independent review. |
| [Debian release](docs/release-security.md) · [#52](https://github.com/RondineleG/HiKablue/pull/52) | Unsigned candidate, dependency inventory, installation and rollback | Verify a signed candidate from main and its upgrade under systemd. |

See the [MVP candidate lab results](docs/release-security.md#mvp-candidate-lab-results) for the tested revisions and remaining release steps.

## Validate locally

One command runs the whole gate — commit conventions, diff safety, shellcheck, Rust fmt + clippy + tests + release build, Go gofmt + vet + tests, .NET build + tests, book parity, line coverage ≥ 90% per component (`tests/coverage.sh`, rule TEST-02 — Rust lines in `src/` excluding test code and `// coverage: lab-only` spans, Go statements via `-coverpkg=./...`, C# lines via coverlet), and the lab integration tests (`--lab` also builds and runs the agent binary):

```bash
bash tests/checks.sh          # everything except privileged lab steps
bash tests/checks.sh --lab    # full gate: TUN/UDP ping + telemetry E2E + resource safety + session E2E
```

The lab steps use `sudo` only where TUN creation and namespaces require it, run in `mktemp`-isolated directories, refuse to touch resources they did not create, and clean up after themselves.

Docker supplies PostgreSQL to the .NET test suite through Testcontainers.
The privileged lab scripts run on Linux with `/dev/net/tun`, `iproute2` and
the tools listed in the [lab prerequisites](tests/lab/session-e2e.md#prerequisites).
They can also run inside a dedicated test container with isolated network
namespaces and synthetic traffic. The Debian release installs native
systemd services.

Run the local gate on a `fix/<slug>` or `feat/<slug>` branch. GitHub runs the
quality, safety, shell lint, Rust, and ebook jobs for PRs targeting `main`
and pushes to `main`. Commit validation applies to the PR source branch.
The path-filtered TUN/UDP job checks bidirectional ping. Use the dedicated
lab for the full forwarding and application scenarios.

See the [CI runbook](docs/ci-runbook.md) for GitHub billing evidence, job
names for branch protection, and verification commands.

## The Journey of my VPN

The living ebook ships in **English, Spanish, and Brazilian Portuguese**, updated in the same change set as each milestone. Chapters map requirements to code and tests, explain the decisions and tradeoffs, and end with a reproducible lab exercise. Revision notes preserve the history when later chapters replace earlier approaches.

| Chapter | Milestone | en | es | pt-BR |
|---|---|---|---|---|
| 1 — Raw TUN ↔ UDP | 2 | [read](book/en/ch01-raw-tun-udp.md) | [leer](book/es/ch01-raw-tun-udp.md) | [ler](book/pt-BR/ch01-raw-tun-udp.md) |
| 2 — Telemetry loop | 1 | [read](book/en/ch02-telemetry-loop.md) | [leer](book/es/ch02-telemetry-loop.md) | [ler](book/pt-BR/ch02-telemetry-loop.md) |
| 3 — Control plane | 3 | [read](book/en/ch03-control-plane.md) | [leer](book/es/ch03-control-plane.md) | [ler](book/pt-BR/ch03-control-plane.md) |
| 4 — Data-plane crypto | 4 | [read](book/en/ch04-data-plane-crypto.md) | [leer](book/es/ch04-data-plane-crypto.md) | [ler](book/pt-BR/ch04-data-plane-crypto.md) |
| 5 — Deployment and recovery | 5 | [read](book/en/ch05-deployment-recovery.md) | [leer](book/es/ch05-deployment-recovery.md) | [ler](book/pt-BR/ch05-deployment-recovery.md) |
| 6 — WireGuard split tunnel | 6 | [read](book/en/ch06-wireguard-split-tunnel.md) | [leer](book/es/ch06-wireguard-split-tunnel.md) | [ler](book/pt-BR/ch06-wireguard-split-tunnel.md) |
| 7 — WireGuard full tunnel and node operations | 6 | [read](book/en/ch07-full-tunnel-operation.md) | [leer](book/es/ch07-full-tunnel-operation.md) | [ler](book/pt-BR/ch07-full-tunnel-operation.md) |
| 8 — Managed clients and operations | Post-MVP | [read](book/en/ch08-managed-client-operations.md) | [leer](book/es/ch08-managed-client-operations.md) | [ler](book/pt-BR/ch08-managed-client-operations.md) |

## Project documents

- [Architecture specification and learning roadmap](vpn-debian-specification.md)
- [Repository instructions and ebook requirements](AGENTS.md)
- [Agent workflow and project rules](.agc/README.md)
- [Reusable agent skills](docs/skills/README.md)
- [License](LICENSE)
