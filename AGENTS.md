# The Journey of my VPN

Build an educational VPN in Rust, Go, and C#. Treat learning and verification as deliverables alongside working software. These rules apply to every implementation milestone.

## Agent entry point

Before editing, inspect the repository and read the [architecture specification](vpn-debian-specification.md), `.agc/AGENTS.md`, and `.agc/RULES.md`. Share a short plan, then proceed within the requested scope. For the initial TUN implementation task, also read `.agc/IMPLEMENTATION.md`. Requests limited to analysis must not modify files.

The architecture specification is authoritative for protocol and topology. `.agc/RULES.md` contains project-wide engineering and safety rules; `.agc/AGENTS.md` routes agents to the right workflow. If these documents conflict or a request would change routing, privileges, or milestone order, surface the conflict instead of silently choosing a new design.

## Project-wide deliverables

- Maintain the living ebook **The Journey of my VPN** in English, Spanish, and Brazilian Portuguese. Keep complete, directly readable editions, editable sources, tables of contents, and stable chapter IDs in the repository.
- Update all three editions in the same change set as each implementation milestone. Keep chapter IDs, code references, commands, expected results, and revision notes aligned. Add a chapter-parity check with the first chapter.
- Map implemented requirements to code, tests, and book sections. Explain prerequisites, packet/control flow, design choices, tradeoffs, failure cases, troubleshooting, and reproducible exercises; record deferrals and reasons.
- Preserve learning history across revisions and distinguish observed results from expectations. Report where checks ran and their outcomes; identify unverified behavior and reproduction commands. Report compilation, packet forwarding, and application connectivity separately.
- Raw UDP is for test traffic in an isolated, authorized lab only. See `.agc/RULES.md` for required safeguards.

Name branches `feat/<slug>` for additive work and `fix/<slug>` for bug fixes. Use Conventional Commits and the Git identity configured for the repository. Do not add AI attribution trailers such as `Generated with ...` or `Co-Authored-By`. The pull-request check validates branch names and commit subjects.

## Contribution language and review

- Write source code identifiers and comments, branch names, commit subjects and messages, issue titles and descriptions, and pull request titles and descriptions in English. Use English for technical review summaries and test evidence. The multilingual ebook and localized user-facing content are explicit exceptions.
- Use one scoped branch and one pull request per issue. Link the issue and document dependencies between pull requests. Keep pull requests open for maintainer validation; do not merge automatically when review has been reserved for the maintainer.

## Milestone status

- **Milestone 3 (control-plane components) delivered.** Schema lives in EF Core
  migrations under `control-dotnet/VpnControl/Data/Migrations/`:
  `initial-control-plane` (nodes, sessions, ip_leases, outbox) and
  `outbox-dispatch` (stream_epoch, backend_instance_id, status, attempts,
  next_retry_at, deadline on outbox), and `outbox-delivery-indexes`
  (deadline and per-node ordering indexes). Apply with `dotnet ef database
  update` or `db.Database.MigrateAsync()`. The Go orchestration client is
  delivered as `agent-go/pkg/orchestrator` (mTLS channel, fencing, ACKs).
  Wiring it into `cmd/vpn-agent` and the end-to-end gRPC laboratory were
  milestone-4 integration work and are now covered below.
- **Milestone 4 (end-to-end sessions) validated locally.** Rust has the
  versioned AEAD wire format, directional keys, multi-peer `SessionTable`,
  per-peer endpoint pinning, tombstoned key material and the
  StagePeer/Activate/Retire/RevokePeer/GetSessions control socket. The Go
  `vpn-agent -serve` loop owns the mTLS `NodeChannel`, applies commands to
  that socket, enforces expiration locally and reconciles `SyncState`. The
  C# control plane issues directional key material with a per-node epoch, keeps leases
  reserved through `revoking`, and releases them only on fenced removal
  ACKs. `tests/checks.sh --lab` includes the isolated two-client HTTP
  laboratory in normal-revocation, gRPC-interruption, local-expiry, and
  backend-restart recovery modes.
- **Milestone 5 (deployment and recovery) validated in the isolated Linux
  lab.** Debian release construction,
  idempotent installation, binary upgrade/rollback, PostgreSQL backup/restore,
  and host-key-encrypted systemd credentials live under `deploy/debian/`.
  After a backend restart, confirmed empty-state reconciliation now triggers
  fresh keys, indexes, key epoch, and wire session ID for the same non-expired
  API sessions; their IDs, virtual IPs, tokens, and leases remain stable until
  new provisioning is ACKed. `vpn-cli` polls and restarts its engine with the
  new epoch. The previous observed restart run used fresh-session recovery at
  baseline `c5772ccf7b60`; it does not verify this rekey flow. Re-run
  `tests/lab/session-e2e.sh --database-restore` to reproduce the Debian 13
  run. The same client recovered HTTP traffic at epoch 3 after a backup
  replaced the database that had advanced it to epoch 5. The session ID,
  owner token, virtual IP and lease survived the recovery. Review hardening
  also reloads session rows on ACKs,
  finalizes revocation through the pending reset ACK, measures token secrets
  in UTF-8 bytes, binds the Linux engine child to `vpn-cli` with a parent-death
  signal, and requires a fresh empty PostgreSQL restore target. The lab
  observed TUN and route cleanup after abrupt client termination.
  `tests/deploy/systemd-upgrade.test.sh` passed install, upgrade, and rollback
  with the packaged units on an isolated Debian 13 VM.
- **Milestone 6 (WireGuard IPv4 split tunnel) validated in the isolated lab.**
  Go owns the WireGuard interface and checks peer changes against the kernel.
  The Rust CLI generates WireGuard keys locally and installs one explicit
  private IPv4 route. C# leases addresses and distributes public key material
  only. `tests/lab/session-e2e.sh --wireguard` verifies two clients, HTTP,
  and targeted revocation.
- **WireGuard full IPv4 profile verified in the isolated network lab.**
  `tests/lab/session-e2e.sh --wireguard-full` covers routing, DNS and IPv6
  filtering, scoped NAT and MSS, and recovery after an abrupt exit. The
  dedicated Debian unit, signed user access tokens, and per-node IPv4 pools
  are documented in [Chapter 7](book/en/ch07-full-tunnel-operation.md).
  Acceptance on the intended deployment networks requires an approved
  test there.
