# Security hardening audit

Baseline `7910eac`. Scope covers the Go node agent, the Rust engine and client,
the two Rust workflows, the isolated labs, and [ADR-0002](adr/0002-admin-authorization.md).

## Rust panic inventory

The table accounts for all 25 `unwrap()` or `expect()` calls in
`engine-rust/src` outside `#[cfg(test)]` on the baseline. Line numbers refer
to that revision. This review traces the enclosing control flow and lock
ownership. It found no direct input path to a panic at these calls. The
lock rows distinguish a secondary failure observable by a packet or control
operation after an internal unwind poisons the lock.

| File and baseline lines | Call sites | Reachability and disposition |
|---|---|---|
| `bin/vpn-cli.rs` 300 | `run` URL host | Local configuration only. Full-profile preparation has already resolved the host from the same URL. Kept. |
| `control.rs` 142 | `serve` semaphore | Socket activity borrows permits from a private semaphore. Nothing closes it. Kept. |
| `metrics.rs` 271 | `serve` semaphore | Same private semaphore invariant on the metrics listener. Kept. |
| `forward.rs` 605 | `run_loop` plaintext peer | The network branch requires a configured peer. Managed mode uses the authenticated path. An unmanaged server without a peer fails startup validation. Kept. |
| `crypto/session.rs` 221, 243 | `open` replay locks | Inbound packet path after prior internal lock poisoning. Both acquisitions now reject the packet with `ReplayStateUnavailable`. The replay window is never reset to accept more traffic. |
| `sessions.rs` 205, 214, 228, 244, 258, 270, 281, 291 | `keyed`, `rx_lookup`, `single_tx`, `active_targets`, `tx_for_virtual_ip`, `learn_endpoint`, `endpoint_count`, `is_peer_virtual_ip` | Packet, keepalive or telemetry paths after prior lock poisoning. Lookups reject unavailable state, destination classification denies peer forwarding, and keyed mode stays enabled. Keepalives and epoch metrics omit unavailable state. |
| `sessions.rs` 314, 457, 475, 519, 568 | `stage`, `activate`, `retire`, `revoke`, `peers_snapshot` lock acquisitions | Administrative socket paths after prior lock poisoning. Return a `state_unavailable` error in the existing response envelope. `GetSessions` reports a failed read so the agent cannot mistake it for an empty table. |
| `sessions.rs` 447, 522 | `peer_for_op`, `revoke` single-peer selection | The same write guard protects the `len() == 1` test and the first entry. Kept. |
| `sessions.rs` 469, 489 | `activate`, `retire` take the staged epoch | The same write guard protects the check and removal. A missing or wrong epoch takes the error path before the call. Kept. |
| `wire/frame.rs` 64, 65 | `parse` fixed-size integer conversions | Packet input reaches the parser after its 14-byte length check. Widths were guaranteed by the slice bounds. The parser now takes typed byte arrays and reports truncation through `InvalidData`, keeping validation and the read together. |

Eight guarded `unwrap()` or `expect()` calls remain. A separate
`unreachable!()` in `forward.rs` is protected by startup validation of
the directional key pair. The tests poison locks by injecting an internal
unwind in the test process. They exercise rejection after poisoning rather
than assuming that traffic can poison a lock.

## Toolchain and key decisions

- Go 1.27.4 replaces 1.18.1. The module now uses gRPC 1.85.0,
  `x/net` 0.63.0, `x/sys` 0.50.0, `x/text` 0.44.0, and protobuf
  1.36.12. The deprecated protobuf adapter moves to 1.5.4.
  [Go release history](https://go.dev/doc/devel/release)
- The Rust 1.99.1 pin was introduced in `0b1a6f5`, and `7c4e7fd` added
  the LLVM coverage tools. Both workflows now select tools from the root
  `rust-toolchain.toml`. [Rust 1.99.1 release](https://github.com/rust-lang/rust/releases/tag/1.99.1)
- The Go runtime and library updates use the existing protobuf schema,
  `protoc` pin, and generated stubs. `git diff --name-only origin/main --
  agent-go/gen proto` produced an empty diff.
- The three inline key flags require explicit lab opt-in and warn on use.
  The ping exercise generates a fresh synthetic key in a private directory
  and removes it on exit. Directional keys used by `vpn-cli` already pass
  through short-lived private files.
- Inspection of the packaged systemd paths confirms the engine receives
  dynamic session material through its control socket. The Go agent reads
  the node TLS key from its credential path, and the WireGuard profile
  stages its key from the encrypted credential to a private runtime file.
  The control plane reads its TLS key from the encrypted credential. The
  Go agent's `-key` argument contains a file path. [Engine wrapper](../deploy/debian/service-scripts/hikablue-engine-service)
  [Agent wrapper](../deploy/debian/service-scripts/hikablue-agent-service)
  [Control credentials](../control-dotnet/VpnControl/Security/SystemdCredentialConfiguration.cs)

## Local verification

| Check | Command | Observed result |
|---|---|---|
| Go build and module integrity | `cd agent-go && go version && go mod verify && go vet ./... && go build ./...` | Go 1.27.4, all modules verified, vet and build passed. |
| Go tests | `cd agent-go && go test -count=1 ./...` | All three test-bearing packages passed. |
| Advisory scan | `go install golang.org/x/vuln/cmd/govulncheck@v1.10.0` then `cd agent-go && govulncheck -show=verbose ./...` | Exit 0. Scanned four root packages with eight modules and the Go 1.27.4 standard library. Reported `No vulnerabilities found`. |
| Rust build and lint | `rustup show`, `rustc --version`, then `cd engine-rust && cargo clippy --locked --all-targets -- -D warnings && cargo build --locked --release` | Rust 1.99.1 from the repository pin, Clippy and release build passed. |
| Rust focused tests | `cd engine-rust && cargo test --locked --bin vpn-engine` | 119 passed. Includes all three argument gates, file-mode parser, unavailable locks and every truncated header length. |
| Rust suite | `cd engine-rust && cargo fmt --all -- --check && cargo test --locked` | Formatting passed. 119 engine and 23 client tests passed. |
| Coverage | `COVERAGE_GATE=1 bash tests/coverage.sh` | Rust 91.88% lines, Go 90.1% statements, C# 92.8% lines. All reached the applicable 90% floor. |
| Ebook parity and shell lint | `bash tests/book/check-parity.sh`, `sh -n tests/lab/netns-ping.sh`, `shellcheck -S warning tests/lab/netns-ping.sh` | All passed. The key-input subsection and exercise match the three editions of Chapter 4. |

The release binary was also invoked with each inline flag and a synthetic
invalid value. Omission of opt-in produced exit 2 and a required-flag error.
With the opt-in, exit 2 followed the inline-key warning and hex validation.
Neither diagnostic included the supplied value.

## Isolated lab observations

The tests ran inside a local `--network none` container. The harness confirmed
there was no default route before setup. Each scenario used its own namespaces
and the harness checked namespace cleanup after each invocation.

| Check | Command inside the lab | Observed result |
|---|---|---|
| Bidirectional encrypted packet forwarding | `sh /audit/netns-ping.sh /audit/vpn-engine`, with the updated script and release executable mounted read-only | Three pings sent and received in each direction. The two namespace names and the private key directory were removed. |
| Two managed clients through the Go agent | `tests/lab/session-e2e.sh --two-cli` | Both clients reached the HTTP service. Revoking A left B connected and released A's lease after the node ACK. |
| WireGuard and OIDC | `tests/lab/session-e2e.sh --wireguard-oidc` | The signed issuer, upgraded Go agent and .NET control plane interoperated. The client renewed its bearer and carried HTTP through the same VPN session after the original token expired. |

## Changed files

| Files | Reason |
|---|---|
| `.github/workflows/netns-ping.yml`, `.github/workflows/rust-ci.yml` | Select and print the same pinned Rust toolchain. |
| `agent-go/.go-version`, `agent-go/Makefile`, `agent-go/go.mod`, `agent-go/go.sum` | Record the supported Go release, update dependencies and remove the stale development-tool prerequisite. |
| `engine-rust/src/cli.rs` | Require explicit opt-in and test inline and file key arguments. |
| `engine-rust/src/control.rs`, `engine-rust/src/crypto/session.rs`, `engine-rust/src/sessions.rs`, `engine-rust/src/wire/frame.rs` | Handle unavailable state and truncated headers on the packet and control paths and verify rejection. |
| `tests/lab/netns-ping.sh`, `tests/lab/session-e2e.md` | Exercise private key files, isolate cleanup, and record current lab prerequisites. |
| `book/en/ch04-data-plane-crypto.md`, `book/es/ch04-data-plane-crypto.md`, `book/pt-BR/ch04-data-plane-crypto.md` | Document key entry, toolchain pins, and the same exercise in the three editions. |
| `.agc/adr/0002-admin-authorization.md` | Record the requested authorization and heartbeat retirement proposal. |
| `.agc/security-hardening-audit.md` | Preserve the requested complete Rust panic inventory, exact checks, and scope evidence. |

## Pending deployment checks and decisions

- The administrative authorization and heartbeat retirement are proposals
  awaiting approval. The running endpoint and administrative implementation
  retain their current behavior.
- Hosted CI and a deployment-network acceptance run are outside the observed
  local checks. The isolated lab uses synthetic traffic and credentials.
