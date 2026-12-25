# End-to-end session laboratory

`session-e2e.sh` verifies milestones 4 through 6 with test traffic inside
Linux network namespaces. The script removes its namespaces when it exits.

## Topology

```text
client A namespace ─┐
                    ├─ bridge in exit namespace ── exit engine ── service namespace
client B namespace ─┘        (outer veths)          (TUN/UDP)      HTTP 10.80.1.100:8080
```

The exit engine is provisioned through the real control path:

```text
POST /v1/sessions
  -> PostgreSQL session + lease + outbox row
  -> mTLS gRPC NodeChannel
  -> vpn-agent -serve
  -> Rust control socket StagePeer + Activate
  -> CommandAck
  -> session pending -> active
```

The two client namespaces run `vpn-engine client`. For milestone 4 their
first epoch is bootstrapped with the exact keys returned by the lab session
API, but the material never appears on a process command line: the script
writes each key to a `0600` file inside the private run directory and passes
`--tx-key-file`/`--rx-key-file`. The inline forms require the explicit
`--allow-lab-inline-keys` flag and emit a warning. After each client starts, the script reads
`/proc/<pid>/cmdline` and fails if any key material leaked into the argument
list. Status polling and revocation present the bootstrap `sessionToken` as
`X-Session-Token`; the script preserves the create response separately for
that purpose. The client direction is the inverse of the exit engine
direction. This protected-file bootstrap remains for the milestone-4 modes;
milestone 5 uses the lab-only `vpn-cli` manager described below. Neither path
is approved for real or production traffic.

Use `--two-cli` to provision both lab clients through separate `vpn-cli`
managers and revoke one while the other maintains HTTP access. Use
`--wireguard` for the same lifecycle with two kernel WireGuard interfaces.
The WireGuard agent creates a dedicated interface in the exit namespace.
Each client routes only `10.80.1.100/32` through its interface and keeps
the UDP endpoint on its original route. The test checks two handshakes,
bidirectional counters, no default route, no lab key material in PostgreSQL,
and peer removal before lease release. After reconnecting the agent's
control stream, it verifies that the deletion guard preserves a synthetic
peer until an administrator authorizes the exact desired snapshot. The
scenario checks that a request without the administrator token returns
`401` and that the approved command removes the peer.

Use `--wireguard-forwarding` to add the node's IPv4 egress policy and
check masquerading and cleanup of its own table. With `--wireguard-full`,
client A uses the full profile while client B retains a split route. The
control API is reached over the original Ethernet path, with TLS
forwarded intact to the loopback control service. A private resolver,
D-Bus socket, and mount namespace keep the DNS experiment independent
of the host. The two DNS fixtures answer with different addresses so the
lab can identify the path from the observed response.

The `--engine-restart` scenario runs client A's `vpn-cli` manager outside its
network namespace so it can reach the loopback-bound control API. The manager
passes `--netns` to run the child `vpn-engine` inside client A's namespace.
Client B deliberately keeps the bootstrap keys from before the restart; it
proves that old key material cannot authenticate after the backend changes.

The `--database-restore` scenario also restores an earlier active-session
backup into a separate database while client A keeps running. It checks for
HTTP `503` before the exit node registers, then verifies that a fresh
backend can restore HTTP connectivity at a lower numerical key epoch while
preserving client A's session ID, owner token, virtual IP and lease.
The lab compares an audited revocation and its acknowledged command and
released lease with the saved state. It also checks that two sessions
created after the backup are absent. The `APPLICATION RESTORE LAB` line
reports elapsed time from shutdown through HTTP recovery. Compare this
with the [replica lab](../../docs/postgres-failover.md), which times the
first committed write after fencing and promotion.

Use `--database-failover` to keep the client running through a
[streaming standby promotion](../../docs/postgres-failover.md#streaming-application-handoff).
Compare the time to commit a write with the time to verify HTTP and lease
continuity. The lab waits for replay before fencing the old primary.

Use `--monitoring` on a dedicated runner with native Linux Docker. The lab
starts [Prometheus and Grafana](../../deploy/monitoring/README.md) with
loopback listeners, checks dashboard queries and waits for alerts to fire
and clear during database and node interruptions.

The service namespace runs `python3 -m http.server` bound to
`10.80.1.100:8080` behind the exit node. The control plane leases only
`10.80.1.128/25`, so this test address can never collide with a client VIP.
The lab checks HTTP from inside the service namespace before it starts the
control plane. The two clients then independently verify access through
the tunnel.
Client-to-client hairpinning is
intentionally denied in the milestone-4 policy; forwarded service answers
may keep the service source address.

## Run-scoped resource ownership

Every run generates a random `RUN_TAG`; all namespaces
(`hkm4e<tag>`, `hkm4a<tag>`, `hkm4b<tag>`, `hkm4s<tag>`) and veth/bridge
interface names carry it, so concurrent runs never collide and a stale
pre-run object is detected rather than adopted. Control-plane, proxy, and
PostgreSQL ports are allocated dynamically at run time, so no fixed port is
required to be free.

Privileged resources are tracked in a per-run ownership registry
(`tests/lab/lab-resources.sh`):

- `lab_netns_add` refuses to create a namespace that already exists and
  registers each namespace it successfully creates;
- `lab_root_veth_add` registers both ends of each veth pair it creates;
- `lab_register_root_pid` records privileged background processes together
  with the run directory as an ownership marker;
- `lab_cleanup_scope` kills only registered PIDs whose `/proc` cmdline still
  carries the run-directory marker (protecting against PID reuse), deletes
  only registered links, and removes only registered namespaces — never
  anything a previous run or another user left behind.

Unprivileged children (agent, control plane, proxy, monitor loop) are killed
only while they remain children of the run's own shell (`kill_user_pid`),
so a reused PID can never turn cleanup into a foreign-process kill. Cleanup
is idempotent and also runs on partial-failure paths.

`tests/lab/session-e2e-safety.test.sh` exercises the registry offline:
partial-failure cleanup, preexisting-resource refusal, PID-reuse safety, and
concurrent-scope isolation. The quality gate runs it under `sudo`.

## Prerequisites

Run on a Linux host with:

- Rust (`cargo`), Go 1.27.4, .NET 10, Python 3, `jq`, `curl`, `openssl`,
  `xxd`, `iproute2`, and PostgreSQL server binaries;
- passwordless `sudo` for network namespaces and TUN creation, or the rootless option below for engine restart;
- `/dev/net/tun`.
- For `--wireguard`, install `wireguard-tools` and use a Linux kernel with
  WireGuard enabled.
- For `--wireguard-forwarding`, also install `nftables`. For
  `--wireguard-full`, also install `systemd-resolved`, `dbus`, `dnsutils`,
  `dnsmasq-base`, and `iperf3`. The full lab uses an isolated mount
  namespace for resolver configuration.

### Engine restart without host sudo

Use a non-root account with access to `/dev/net/tun`, Linux user and network
namespaces, and util-linux with `unshare --keep-caps` and `nsenter`. Cache the
build dependencies first because the private network has no external route.
For a local PostgreSQL installation set `HIKABLUE_PGBIN` to the absolute
directory containing `initdb`, `pg_ctl` and `psql`. The default search uses
`/usr/lib/postgresql`.

```sh
tests/lab/session-e2e-rootless.sh --safety
tests/lab/session-e2e-rootless.sh --engine-restart
```

The launcher maps the current user into a new user namespace and brings up
loopback in a private network. Its local `ip` adapter holds each additional
network namespace open with a process instead of a mount under `/run/netns`.
It uses `nsenter` to execute commands there and delegates link and route
changes to iproute2. The original script checks the same PostgreSQL state,
tunnel traffic, key rotation and cleanup. On Debian 13 with PostgreSQL 17.12
all five safety checks passed and the restart run reported
`session-e2e (engine-restart): PASS`. Client A recovered HTTP at epoch 3
while B could no longer use its old keys.

### Resource allocation

Ports and namespace/interface names are allocated per run; nothing needs to
be reserved in advance. The script starts a temporary PostgreSQL cluster
inside its own `mktemp` directory with a random SCRAM password that never
leaves the environment of the run. It does not require Docker. It creates a
lab-only CA, a node client certificate, and a loopback server certificate.
All keys are test material and are deleted with the run directory. The admin
token, heartbeat token, `VpnControl__SessionTokenSecret`, and database
password are random per run and never enter logs.

## Commands

```bash
tests/lab/session-e2e.sh --two-cli
tests/lab/session-e2e.sh --wireguard
tests/lab/session-e2e.sh --wireguard-forwarding
tests/lab/session-e2e.sh --wireguard-full
tests/lab/session-e2e.sh --wireguard-oidc
```

The signed issuer exercise checks device bearer renewal and a scoped service bearer. For the service session, the client must connect to the authorized node and carry HTTP through WireGuard. The final check waits for removal acknowledgment, checks that the lease was released, and probes HTTP after the session is revoked. [Service grant configuration](../../docs/session-automation.md)

From the repository root:

```sh
# normal revocation acceptance
tests/lab/session-e2e.sh

# independent gRPC interruption/reconciliation acceptance
tests/lab/session-e2e.sh --drop

# local expiry enforced across an agent restart (control plane unreachable)
tests/lab/session-e2e.sh --expire-restart

# milestone 5 backend restart, same-session rekey, and client route rollback
tests/lab/session-e2e.sh --engine-restart

# milestone 5 recovery with a live client after restoring an older database
tests/lab/session-e2e.sh --database-restore

# streaming standby handoff and live monitoring, in separate runs
tests/lab/session-e2e.sh --database-failover
tests/lab/session-e2e.sh --monitoring

# repository quality gate, including the privileged labs and the
# ownership-registry safety test
tests/checks.sh --lab
```

The normal run verifies that both clients receive distinct leases, remain
`pending` until valid provisioning ACKs, pass HTTP through the tunnel, and
that revoking A blocks A while continuous requests from B keep succeeding.
The drop run closes a deliberately delayed TCP proxy while revocation is in
flight, checks that A remains `revoking` with its lease reserved, restores
the proxy, and waits for redelivery/reconciliation to finish removal before
the lease is released.

The expire-restart run gives session A a short TTL, then — after proving
both tunnels carry HTTP — drops the gRPC proxy, kills the agent process,
and restarts it (`-state-dir` preserved) while the Rust engine keeps
running and the control plane stays unreachable. The restarted agent
rehydrates the persisted expiry deadline and removes A locally when it
passes; the script proves A lost service access without any control plane
and that B kept working throughout. Restoring the proxy then lets the
fenced removal ACK release A's lease — the script asserts the lease stayed
reserved while removal was unconfirmed and that the expired session is
never resurrected during reconciliation.

The engine-restart run is the milestone-5 backend recovery acceptance.
After both clients reach the test HTTP service, the script restarts the exit
engine. The agent observes the changed `backend_instance_id`, exits for
supervised restart, and reconnects. The control plane rekeys non-expired
pending/active sessions with fresh directional keys, wire indexes,
`key_epoch`, and numeric wire session IDs. It retains each API session UUID,
virtual IP, owner token, and lease. The reset `SyncState` is empty and carries
the old session IDs only as completion metadata; the new `ProvisionPeer`
commands are enqueued only after the backend ACKs that empty state. A session
returns to `active` only after its fresh provision is ACKed.

The scenario then asserts that A's API session/IP/lease are unchanged, B's
old keys cannot pass traffic, and A's manager stops the old client engine
before starting one with the new epoch. It verifies A's HTTP response and
TUN/route recreation. Finally it kills A's engine with `SIGKILL`, proves the
TUN and connected route disappear, and waits for the manager's session
revocation to receive a node ACK before expecting A's lease to be released.
Already-revoking or expired sessions are completed as revoked by the
confirmed empty-state ACK.

## Evidence ordering

`OBSERVED:` lines are emitted only after the assertion they describe. The
scenarios distinguish four distinct events: command dispatched (`sent` in
the outbox), command applied by the agent, node `CommandAck` received, and
lease released. Losing the gRPC channel is never reported as data-plane
loss, and infrastructure failures abort the run instead of counting as
functional success.

## Previously observed laboratory results

The normal-revocation, gRPC-interruption, local-expiry, and old engine-restart
results below were recorded on the Ubuntu development VM before the current
same-session rekey changes. The old `--engine-restart` behavior is pinned to
baseline commit `c5772ccf7b60`; it required a new API session and is historical
evidence, not validation of the current code.

| Area | Result |
|---|---|
| Compilation | Rust release build, Go `vpn-agent` build, and C# `VpnControl` build completed before each laboratory run |
| Packet forwarding | final server metrics in the normal run: `rx_pkts=105`, `tx_pkts=105`, `dropped_pkts=4`, `peers=1`; drop run: `rx_pkts=152`, `tx_pkts=151`, `dropped_pkts=5`, `peers=1` |
| HTTP connectivity | both clients received exactly `hikablue-m4-ok` through the tunnel; the direct-path probe failed before tunnel setup |
| Normal revocation | `session-e2e (normal): PASS` — A lost access, B had no failed continuous responses, and A's lease count changed from 1 to 0 only after the node ACK |
| gRPC interruption | `session-e2e (drop): PASS` — A stayed `revoking` with lease count 1 while the channel was down; restoring the channel completed removal, marked the session `revoked`, released the lease, and A still had no access |
| Agent restart expiry | `session-e2e (expire-restart): PASS` — the restarted agent expired A from its persisted deadline with no control plane, B had zero failed responses, the reconnect reconciled A to `revoked` without resurrecting it, and the lease was released only after the fenced removal ACK |
| Historical engine restart recovery (`c5772ccf7b60`) | `session-e2e (engine-restart): PASS` — the agent detected the fresh backend instance, pre-restart sessions became `failed` only after confirmed empty-state reconciliation, stale keys could not pass traffic, the killed client's TUN/route disappeared, and a fresh session restored HTTP connectivity |
| Key material hygiene | every client engine command line was verified free of key material; keys live only in `0600` files under the private run directory |

Exact counters vary because keepalives and continuous probe timing vary;
the acceptance output lines are the stable result.

## Debian 13 verification

The [milestone review](../../vpn-debian-specification.md#evidence-through-milestone-5)
records Linux rekey and restore results, including HTTP after recovery at a
lower key epoch. The native systemd [deployment check](../../deploy/debian/README.md)
records install, upgrade, and rollback results.

The Debian 13 `--wireguard` run verified two handshakes, bidirectional
traffic and HTTP through the split routes, a snapshot blocked before
approval, and confirmed revocation of A while B continued receiving HTTP.

## Contract notes and explicit deferrals

- `vpn-debian-specification.md` still names the Go↔Rust methods
  `AddPeer`, `RemovePeer`, `SyncPeers`, and `GetMetrics` on
  `/run/vpn/engine.sock`. This change deliberately reuses the control
  boundary already delivered for milestone 4 instead of renaming it: a
  separate control socket carries `StagePeer`, `Activate`, `Retire`,
  `RevokePeer`, and `GetSessions`, while the metrics socket remains
  read-only. That naming/socket divergence is documented here rather than
  silently redesigned during the acceptance work.
- Client keys are delivered through protected files. Use `--allow-lab-inline-keys`
  only with synthetic keys in an isolated lab, where each inline value emits
  a warning about process arguments.
- Snapshots intentionally carry peer/key references, not raw keys, so a new
  backend instance cannot resurrect old epochs from `SyncState`. The
  milestone-5 recovery path applies an empty reset snapshot and then
  explicitly provisions fresh keys for the existing API sessions.
- The expire-restart scenario restarts only the Go agent while the Rust
  backend keeps running; backend restart recovery is covered separately by
  `--engine-restart`.
- The agent persists expiry deadlines in `expiry.json` (`0600`, fsync'd
  write + rename + directory fsync) inside a private `-state-dir` (default
  `/run/vpn/agent-state`, validated `0700` and writable before the channel
  starts). Deadlines already past at startup are enforced immediately.
- The client CLI's TUN/UDP transport is for the isolated laboratory. The
  older bootstrap path remains for the milestone-4 scenarios.
- PostgreSQL backup/restore and encrypted credential scripts are operator
  tools; they do not issue certificates or generate source secrets.

## Cleanup and failure artifacts

The script removes only namespaces, links, processes, PostgreSQL data,
sockets, keys, and temporary files that its own run registered. On failure
it copies the run directory to a unique `/tmp/hk-m4-session-failed-*`
path before cleanup so `control.log`, `agent.log`, engine logs, PostgreSQL
logs, and session JSON can be inspected. Delete that directory manually
after investigation. The copy preserves the owner-only permissions of the
run directory because it contains lab session keys.
It can contain lab key material; never commit it.
