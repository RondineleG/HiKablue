# HiKablue production readiness checklist

**Release decision — HOLD.** Start with M10. The initial target is a managed Debian 13 client and exit node using kernel WireGuard. The experimental Rust UDP engine stays in the isolated lab. M10–M17 are proposed work packages. Confirm their mapping to the [architecture](vpn-debian-specification.md) before changing milestone order.

[Execution prompt](docs/pre-prd-goal.md) · [Engineering rules](.agc/RULES.md) · [Network acceptance](docs/wireguard-network-acceptance.md) · [Release process](docs/release-security.md)

## How to close an item

1. Assign a named owner and reviewer. Record the release SHA, target profile, test environment, approved scope and rollback owner. Replace provisional thresholds with approved values before measurement.
2. Read the implementation first. Reuse existing controls and write a regression test for each gap. Each checkbox includes an action and an observable acceptance condition.
3. Append a row to the evidence log for every attempt. Mark an item `[x]` only after its verification passes for the candidate and the evidence is linked. Reopen affected items when code, infrastructure or policy changes. FAIL, BLOCKED and SKIPPED stay open.
4. P0 blocks beta and production. P1 must pass before public release and before any beta that depends on it. P2 applies to the advertised product scope. Record approved exclusions with rationale and an expiry date. Privacy and legal obligations apply before processing real user data.
5. Work in isolated environments with synthetic data. Obtain explicit owner approval for external networks, disruptive exercises, real identities and deployment. Store raw evidence in restricted storage. Remove tokens, keys, network identifiers, personal data and packet contents from repository evidence.

## Baseline and repeatable checks

Historical evidence through `ca7f491` on Debian 13 includes 145 Rust tests, the Linux parent-death check, Go tests and vet, 187 backend tests with PostgreSQL Testcontainers, five rootless safety cases and same-session engine recovery. Client A recovered HTTP at epoch 3, B's stale keys failed and revocation released A's lease. This covers the lab transport. Record separate results for each WireGuard profile and release SHA.

Run from the repository root with the pinned toolchains, Docker and the dependencies in the [session lab guide](tests/lab/session-e2e.md). Run commands individually and retain each exit code. Keep compilation, packet forwarding and HTTP results separate.

```bash
git rev-parse HEAD
git status --short
bash tests/checks.sh --skip-lab
(cd engine-rust && cargo test --locked --all)
(cd engine-rust && cargo test --locked --bin vpn-cli parent_death_signal_terminates_engine_child)
(cd agent-go && go test ./... && go vet ./...)
dotnet test control-dotnet/VpnControl.Tests
bash tests/coverage.test.sh
COVERAGE_GATE=1 bash tests/coverage.sh
bash tests/check-shell.sh
sh tests/book/check-parity.sh
git diff --check
```

On an isolated Linux runner with TUN and user namespaces, set `HIKABLUE_PGBIN` if PostgreSQL lives outside the default search path. Cache build dependencies before starting.

```bash
tests/lab/session-e2e-rootless.sh --safety
tests/lab/session-e2e-rootless.sh --engine-restart
```

Run these separately on the authorized, privileged lab runner with the documented WireGuard, DNS, database and networking prerequisites. Use a disposable Debian VM for systemd changes. Keep the default full lab and each named scenario as separate evidence.

```bash
bash tests/checks.sh --lab
bash tests/lab/session-e2e.sh --wireguard
bash tests/lab/session-e2e.sh --wireguard-forwarding
bash tests/lab/session-e2e.sh --wireguard-full
bash tests/lab/session-e2e.sh --wireguard-oidc
bash tests/lab/session-e2e.sh --database-failover
bash tests/lab/session-e2e.sh --database-restore
```

## M10 · P0 · Harden the production profile

Owners — platform and security. Inspect [Debian units](deploy/debian/systemd), [control security](control-dotnet/VpnControl/Security), [node networking](agent-go/wireguard.go) and [client routing](engine-rust/src/bin/vpn_cli/wireguard_full.rs).

- [ ] **10.01 Transport selection.** Make the production installer select the WireGuard unit and refuse experimental transport, inline keys and lab bootstrap credentials. Install on a clean VM and inspect enabled services, listeners and process arguments. Each unsafe configuration must fail before accepting sessions.
- [ ] **10.02 Authentication.** Require configured OIDC issuer, audience, signature, lifetime and authorized roles. Disable legacy admin tokens, legacy heartbeat and caller-supplied identities in production. Test valid login and renewal, missing configuration, expired tokens, wrong issuer, wrong audience and denied roles. Verify denied requests create no session or outbox entry.
- [ ] **10.03 Authorization and tenancy.** Bind operations to owner, node and session. Limit automation grants and administrative overrides. With two test accounts verify cross-account reads, changes and revocations fail. Confirm authorized overrides leave a redacted [audit record](docs/admin-audit.md).
- [ ] **10.04 Certificate lifecycle.** Define issuance, trust overlap, expiry alerts, revocation and emergency replacement for node mTLS. Rotate a test CA and leaf certificate. Verify reconnection, rejection of revoked, expired and wrong-node credentials, and fencing of the old stream.
- [ ] **10.05 Secrets and host privileges.** Use protected systemd credentials, dedicated accounts and minimum capabilities. Check file ownership, socket traversal, service sandboxing, backups, logs and crash reports. Verify an unrelated user cannot connect or read credentials. Exercise renewal and restoration without exposing secrets.
- [ ] **10.06 Resource limits.** Bound session counts, request sizes, rate, connection lifetime and queue depth by user and node. Run a bounded synthetic workload at and above configured limits. Check explicit rejection, bounded memory, queue drainage and continued service for an independent account.
- [ ] **10.07 Protocol regression.** Preserve protobuf field numbers and ACK semantics. Compare the actual schema with the approved baseline. Test malformed frames, silent peers, failed stages, stale revisions and duplicate delivery. Verify failure ACKs retain the reason, leave revisions unchanged and never release a live lease.
- [ ] **10.08 Build gate.** Run the baseline commands and CI workflows. Require at least 90% line coverage separately for Rust, Go and .NET, successful security scans, shell checks and book parity. Record all skipped privileged tests separately and schedule their real runner.

## M11 · P0 · Accept the target networks

Depends on M10. Network owner approves the [test matrix](docs/wireguard-network-acceptance.md), hosts, CIDRs, resolver, incident contact, window, performance budgets and restoration procedure. Stop on an unauthorized route, DNS destination or unrelated state change.

- [ ] **11.01 Lab baseline.** Run all four WireGuard commands above with two managed clients. Verify handshake, application response, bidirectional counters, signed login and targeted revocation for the candidate.
- [ ] **11.02 Real paths.** Test approved Ethernet, Wi-Fi, 4G and 5G paths, including NAT and CGNAT where offered. Record split and full profiles separately. Verify intended routes, original control and transport exceptions, expected exit address and successful HTTP from each client.
- [ ] **11.03 Leak prevention.** Verify full-tunnel DNS, IPv6 policy and kill switch during connect, link loss, process failure, reconnect and teardown. Require zero unauthorized DNS, IPv6 or application bypasses. Confirm split-tunnel exceptions match policy and original resolver and route state return on disconnect.
- [ ] **11.04 Isolation.** Use disjoint per-node pools and scoped forwarding/NAT rules. Confirm both directions of client-to-client traffic are denied, permitted service traffic works and unrelated firewall tables remain unchanged.
- [ ] **11.05 Mobility and packet sizing.** Switch a client between approved access networks. Exercise scoped packet loss, restart and reconnect. Measure recovery, session and lease continuity, TCP MSS, bidirectional transfers and largest working UDP payload at each MTU. Verify oversize behavior and no silent stalls.
- [ ] **11.06 Revocation and rollback.** Revoke A under continuous probes from B. Correlate last successful A probe, removal ACK and lease release. Verify B stays connected. Restore the previous package and compare routes, DNS, interfaces and firewall state with the original snapshot.

## M12 · P1 · Establish capacity and service objectives

Depends on M11 lab fixtures and M14 instrumentation. Performance owner approves budgets before testing. The following values are proposals, not measured capacity or contractual guarantees.

- [ ] **12.01 Workload.** Build a repeatable synthetic harness for 100, 500 and 1,000 simultaneous clients. Size test pools and quotas first. Ramp in stages with stop limits for CPU, memory, errors and queue age. Record hardware, version, session churn, handshakes, throughput each way, loss, p50/p95/p99 latency and saturation point. Publish a supported limit with headroom.
- [ ] **12.02 Stability.** Sustain the approved load for 72 hours with reconnects and revocations. Compare equivalent steady-state windows after warm-up and after drain. Require no sustained unexplained growth in memory, descriptors, tasks, leases or outbox backlog. Retain time series and failed probe counts.
- [ ] **12.03 Recovery and revocation.** Measure node loss to first successful tunneled HTTP response and revoke request to confirmed traffic denial. Proposed limits are 30 seconds for recovery and 5 seconds for normal revocation. Report worst case and percentiles across repeated runs, including failures.
- [ ] **12.04 Availability.** Define eligible end-to-end probes, sampling cadence, missing-data policy and maintenance exclusions. Compute successful divided by eligible probes for a full month. Proposed target is 99.9%. Use beta observation to establish this result. A short soak cannot establish monthly availability.

## M13 · P1 · High availability and disaster recovery

Owners — platform and database operations. Use the [PostgreSQL runbook](docs/postgres-failover.md) and the two database scenarios above. Exercise failure only on disposable replicas and restore targets.

- [ ] **13.01 Control plane.** Run two .NET instances behind a health-aware load balancer. Coordinate migrations, node stream ownership, lease reaping and outbox dispatch. Stop one instance mid-command. Verify reconnect, single effective application, no duplicate allocation and stale ACK rejection.
- [ ] **13.02 Database failover.** Agree recovery time and allowable data loss (RTO and RPO). Monitor replica lag, fence the old writer, promote the standby and reconnect applications. Verify a single writer and compare last committed state, session ownership, leases and audit rows against the approved recovery point.
- [ ] **13.03 Backup recovery.** Encrypt scheduled off-host backups under separately controlled keys. Test retention, key recovery and restoration into a fresh empty database. Check integrity, migrations, revocation history, rekeying, restored HTTP and elapsed time against RTO/RPO.
- [ ] **13.04 Exit redundancy.** Provision independent nodes and document whether reassignment preserves a session or requires reauthentication. Simulate total node loss. Verify client recovery within budget, rejection of old keys, consistent address ownership and no duplicate peers when the old node returns.
- [ ] **13.05 Rehearsal.** Exercise unavailable identity provider, database, agent and control channel separately. Verify bounded retries, safe denial, local expiry, reconciliation and rollback. Record incident owner, timeline and corrective actions.

## M14 · P1 · Operate and monitor

Start instrumentation alongside M10. Operations owns alert delivery. Establish privacy controls before collecting user telemetry.

- [ ] **14.01 Metrics.** Export authenticated aggregate metrics to Prometheus and build Grafana views for availability, latency, throughput, packet drops, node health, reconnects, CPU, memory, certificate expiry, outbox depth and oldest pending ACK. Compare dashboards against fixture counts. Exclude session IDs and user data from labels.
- [ ] **14.02 Alerts.** Configure thresholds, escalation, deduplication and recovery notifications for outages, saturation, stalled commands, stale backups and expiring certificates. Exercise each alert on a test receiver and measure detection and acknowledgment time.
- [ ] **14.03 Audit and privacy.** Centralize restricted administrative events with integrity controls. Define retention, anonymization, access review and deletion rules. Test role separation, redaction, expiry and audit retrieval with synthetic records.
- [ ] **14.04 Incident response.** Document on-call ownership and procedures for lost credentials, compromised nodes, data exposure, network leaks and rollback. Rehearse containment, credential replacement, recovery and post-incident review. Verify every action has a named owner.

## M15 · P0 · Independent review and release integrity

Depends on a frozen candidate and relevant M10–M14 evidence. A maintainer and independent reviewer must sign off.

- [ ] **15.01 Security review.** Produce a threat model and data-flow inventory covering identity, APIs, IPC, key handling, client routing, update chain and node isolation. Obtain an independent assessment of the approved scope. Track findings by severity and owner, fix and retest release blockers. Keep the experimental transport out of production.
- [ ] **15.02 Supply chain.** Follow the [release workflow](docs/release-security.md). Verify dependency locks, secret and vulnerability scans, CycloneDX inventory, archive checksums and Sigstore provenance against the approved revision. Confirm a modified artifact is rejected in an isolated verification test.
- [ ] **15.03 Deployment.** On a disposable Debian VM use the [WireGuard systemd profile](deploy/debian/README.md#wireguard-systemd-profile). Test clean install, upgrade, failed upgrade and rollback with compatible database migrations. Verify readiness, actual tunneled HTTP, revocation and cleanup on both versions.

## M16 · P1 · Private beta

- [ ] **16.01 Entry review.** Require signed P0 evidence, applicable P1 safeguards, privacy clearance and rollback rehearsal. Approve the cohort size, support channel, duration and stop thresholds. Use only consenting participants on approved networks.
- [ ] **16.02 Controlled rollout.** Start with a small cohort and expand only after each observation window passes. Track failures, support reports and the M12 monthly objective. Pause enrollment and restore the prior release on leakage, broken isolation or loss of revocation control.
- [ ] **16.03 Exit review.** Reconcile incidents, performance, unresolved risks and support capacity. Require regression evidence for fixes and documented reviewer acceptance of residual risks.

## Commercial scope · P2 · Before advertising each capability

- [ ] **C.01 Client platforms.** Specify Windows, macOS, Android and iOS support individually. Use platform-native VPN and protected key storage APIs. Validate install, login, sleep, roaming, leak protection, revocation and uninstall on each supported OS version.
- [ ] **C.02 Signed updates.** Verify publisher identity and version before installation. Stage delivery and provide a known-good recovery version. Test tampering, interruption, downgrade policy and restoration.
- [ ] **C.03 Devices and portal.** Provide device enrollment, listing, limits and remote revocation. Require reauthentication for sensitive changes. Verify lost-device removal and account isolation end to end.
- [ ] **C.04 Plans and subscriptions.** Define entitlements, quotas and lifecycle states. Use sandbox billing events to test idempotency, renewal, cancellation, refunds and failed payments. Verify entitlements reconcile without orphaned access.
- [ ] **C.05 Legal and support.** Map personal data and processors, document legal basis, publish reviewed privacy terms and establish LGPD request, retention and incident procedures. Assign support and abuse-response owners. Rehearse a synthetic deletion request, abuse report and escalation with evidence of resolution.

## M17 · Public release decision

- [ ] **17.01 Go or hold.** Assemble the exact signed candidate, target networks, supported platforms, capacity, backup and rollback proof, risk register and M16 report. Verify every applicable item has current evidence. Record explicit release authority and decision. Missing mandatory evidence means HOLD.
- [ ] **17.02 Authorized deployment.** After separate deployment approval, roll out by node group. Compare canary probes and error budgets to baseline before expanding. Stop and roll back on a security regression or breached threshold. Verify service recovery and record the deployed SHA, final metrics and review date.

## Evidence log

Append rows without overwriting earlier failures. For a blocked item record the missing resource, accountable owner and exact next action. Use a restricted evidence reference for sensitive reports.

| ID | UTC date | SHA and profile | Owner and reviewer | Command or procedure | Expected and observed | Status | Evidence link | Next action |
|---|---|---|---|---|---|---|---|---|
| Template | YYYY-MM-DD | SHA / environment | names | exact invocation | threshold / measurement | OPEN | sanitized reference | follow-up |

## Decision record

| Candidate | Scope and exclusions | Outstanding IDs | Risk owner | Rollback trigger and version | Approver and date | Decision |
|---|---|---|---|---|---|---|
| Unassigned | Debian 13 WireGuard | All open items | Unassigned | Pending rehearsal | Pending | HOLD |
