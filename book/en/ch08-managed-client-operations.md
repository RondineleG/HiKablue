<!-- chapter-id: ch08-managed-client-operations -->
# Chapter 8 — Managed Clients and Operations

[Chapter 7](ch07-full-tunnel-operation.md) establishes the IPv4 tunnel and its
cleanup. This chapter follows a client's login, a supervised restart, a
change of uplink, and the operator's work on the control plane and database.

## Login and credentials

In [the OAuth client](../../engine-rust/src/bin/vpn_cli/oauth.rs), `vpn-cli
login` reads the issuer's HTTPS discovery document, checks the issuer name,
and obtains a device code. The operator enters the displayed user code in a
browser. The CLI polls the token endpoint at the issuer's pace and records the
access token, expiration, and refresh token in an owner-only file. The cache
is bound to the control API's origin. A lock coordinates simultaneous
refreshes, and an atomic write saves the rotated token pair.

The [session HTTP client](../../engine-rust/src/bin/vpn-cli.rs) uses the
access token as a bearer and the session capability in a separate header. It
refreshes the bearer before expiry and retries a 401 once with a replacement.
The access token establishes the owner. The session capability identifies
the particular grant. An expired refresh grant requires a new device login.
Use the same identity for an existing session. The VPN lease has its own
expiry and the managed service ends when the lease expires.

## Supervision and roaming

The [client unit](../../deploy/debian/systemd/hikablue-client.service) starts
the packaged [wrapper](../../deploy/debian/service-scripts/hikablue-client-service)
with a private state directory. The CLI records the idempotency key and
original request before contacting the API. After creation, it records the
session ID and capability. If a crash interrupts creation, the replacement
process replays the request. It recovers its interface and routes, revokes the
previous grant, waits for the removal ACK, and then requests a new grant.
A clean stop or an administrator's revocation ends supervision for that grant.

During ordinary roaming, the operating system selects a new underlay route to
the same exit endpoint. WireGuard learns the client's new address from an
authenticated packet while retaining the VPN session and virtual IP. See the
[peer setup](../../engine-rust/src/bin/vpn_cli/wireguard.rs). A 25-second
keepalive helps preserve NAT state, and a zero value disables it. If the
route to the exit or control address disappears, check the host's main routing
table before changing tunnel policy.

## Control-plane operations

The [dashboard](../../control-dotnet/VpnControl/Endpoints/V1/Admin/OperationsEndpoint.cs)
is opt-in. Under `/operations`, the operator supplies the configured admin
token. The browser keeps it in memory for the page's lifetime. The page lists
node health and up to 100 of the newest live sessions, and it allows an
operator to request revocation. The API omits owner subjects and credentials
from the inventory.

In the [session service](../../control-dotnet/VpnControl/Services/SessionService.cs),
the optional owner quota serializes creation requests for the same owner even
when they target different nodes. It counts pending, active, and revoking
sessions. HTTP 429 indicates the quota is full. An idempotent replay still
returns the original result. A lease becomes available after the node confirms
removal.

## Backups, replica, and certificates

The [backup timer](../../deploy/debian/systemd/hikablue-backup.timer) runs daily
at 03:00 UTC with a randomized delay and catches up after downtime. The backup
unit uses an encrypted PostgreSQL passfile and publishes a private archive
with a checksum manifest. Restore a sample into a fresh database to check
that application data returns.

The [replica helper](../../deploy/debian/bootstrap-postgres-replica.sh) verifies
the primary's TLS identity and the base backup before publishing a standby
directory. Start a same-major PostgreSQL service with host-specific settings,
then confirm a write made after the backup arrives over the encrypted streaming
connection. Choose the replica address and WAL retention policy before configuring
the primary.

The [issuer helper](../../deploy/debian/issue-certificates.sh) signs an approved
CSR. The node profile binds `clientAuth` to the expected SPIFFE URI. The server
profile binds `serverAuth` to the approved DNS or IP names. Keys stay where they
were generated. Renew by signing a new CSR for the same identity and provisioning
a new encrypted credential version. See the [Debian runbook](../../deploy/debian/README.md#issue-and-rotate-tls-certificates).

## Exercises and evidence

```bash
cargo test --manifest-path engine-rust/Cargo.toml --bin vpn-cli oauth::tests
bash tests/deploy/operator-certificates.test.sh
tests/lab/session-e2e.sh --wireguard-oidc
HIKABLUE_MIN_TCP_MBIT=5 HIKABLUE_MAX_ROAM_MS=15000 tests/lab/session-e2e.sh --wireguard-full
```

The OAuth fixture renews a token after HTTP 401 and reuses the same session
capability. With a synthetic signing issuer and the live control API, HTTP
continued through the same VPN session after the original bearer expired.
The isolated WireGuard exercise switched IPv4 subnets, recovered
HTTP in 86 ms, and measured 33.5 Mbit/s at each TCP receiver. The session, IP,
and DNS policy survived. PostgreSQL 16 and 17 containers with loopback TLS
received a write made after seeding the standby. The signing test verified the chain,
approved names, and renewal under the same node identity.

In the Debian 13 VM, the packaged client restarted after `SIGKILL`. The old
lease was released, HTTP returned, and a normal stop cleaned up the new
tunnel. The backup timer produced a private archive whose restore recovered a
test row. Reproduce both checks using the
[managed operations procedure](../../deploy/debian/README.md#reproduce-managed-operations).
The network timings are laboratory measurements. Set the intended network's
throughput, recovery, identity provider, and CA requirements before acceptance.

## Target-network acceptance

Run the split, full, and signed OIDC lab modes before testing the target topology. Agree on the approved endpoints, synthetic workload, fault window, thresholds, and rollback. Complete the observation matrix with measured probe latency, throughput, roaming and cleanup. The Codex run stopped at the missing WireGuard tools check. The target run is pending.

Read the [acceptance record](../../docs/wireguard-network-acceptance.md). For the exercise, pick the test-service address and the outer UDP endpoint from your approved plan. On a split tunnel, compare the devices printed by `ip -4 route get ADDRESS` with the baseline. The first should use the tunnel and the second the underlay. The command asks the kernel to resolve one IPv4 route. OIDC is OpenID Connect, the identity layer used in the signed-token lab.

The hosted isolated matrix later passed all three modes. Its full-tunnel run measured 37 ms HTTP recovery after roaming and 33.5 Mbit/s TCP in each direction.

## Dependency and Secret Scanning

A dependency can introduce a vulnerability even when the application code is
unchanged. Trivy inventories the Cargo, Go, and NuGet dependencies declared by
the committed source. It checks the same snapshot for credential patterns.
The workflow runs on pull requests, main pushes, and a weekly schedule.

The dashboard tests use Playwright to control the browser. The npm package manager
records its version in `tests/dashboard/package-lock.json`. Trivy skips
development dependencies by default. The `--include-dev-deps` flag in
[scan.sh](../../tests/security/scan.sh) includes them in the scan.
Find `test_dashboard_dev_dependency_is_required_and_enforced` in the
[policy tests](../../tests/security/policy_test.py). Why does it
remove the dashboard entry? The first assertion on the scan result blocks
a High advisory. The next check rejects an incomplete report even if all
four remaining inventories are clean.

Read [the policy](../../tests/security/policy.py) in this order.

```python
        inventories.add(target)
```

After validating the inventory's format, package names, and version data,
the line records the analyzed manifest. A missing inventory fails the
gate, including when an otherwise valid report contains no results.
High, Critical, and Unknown advisories block it unless a maintainer approves
an exact, expiring exception tied to a tracking issue. Every renewal requires
a new maintainer review. Secret findings block it without exceptions.

On Linux x86-64, use the [runbook](../../docs/ci-runbook.md#dependency-and-secret-scanning)
to install and run the scanner. Exercise the policy with the following
command, then inspect the fixture that changes the exception date. Predict
what happens when the expiry is today. The fixture checks that the gate fails.

```bash
python3 -B -m unittest discover -s tests/security -p '*_test.py'
```

If the scan is unavailable, check access to the advisory database. Treat a
green scan as coverage of the committed snapshot and known advisories.

**Glossary.** Trivy is the scanner. An advisory is a notice of a known
vulnerability. Cargo, Go modules, and NuGet manage Rust, Go, and .NET
dependencies. A lockfile records resolved versions. In the excerpt,
`result` describes one scan target, `Packages` lists its dependencies, and
`inventories` tracks analyzed targets. `python3` opens Python, `-B` skips
bytecode files, `-m unittest` runs the test runner, and `discover -s -p`
selects a starting directory and filename pattern.

The scan on a5733ba blocked two Go advisories and one .NET advisory. Compare the dependency versions below with the original commit. The Go module file selects the network library. The direct NuGet reference sets the cryptography version for both dependency graphs. Run the scan again after restoring both lockfiles. A passing result covers the current advisory database only.

```text
golang.org/x/net v0.64.0 // indirect
<PackageReference Include="Microsoft.Bcl.Cryptography" Version="10.0.16" />
```

## PostgreSQL failover

The [failover runbook](../../docs/postgres-failover.md) measures the database
recovery window. Fence the old primary, promote the standby, verify a write,
and rebuild the old endpoint from the current primary. Reconnect the
control plane only after verifying the new writer. RTO is the recovery time
objective. RPO is the recovery point objective and accounts for work lost.

The replica lab checks the role returned by PostgreSQL.

```bash
[[ $(standby -c 'SELECT pg_is_in_recovery()') = f ]]
```

The `standby` helper runs the client against the second endpoint. The
`-c` flag sends one SQL statement and the Bash test expects false after
promotion. For an exercise, find the same function invoked on the rebuilt
member. Its result must be true because that member is now a read-only standby.
Read the runbook for independent application-level verification.

The failover lab checks that the promoted database rejects the same address
when requested for a different session.

Compare the [two recovery jobs](https://github.com/RondineleG/HiKablue/actions/runs/48074863837)
on `d5bf3c3`. Which one proves that an administrative revocation survived
a backup restore? Look for `backup_audit_state` in the
[session lab](../../tests/lab/session-e2e.sh). This helper reads the audit
record, session, lease and command state for comparison. The replica test
checks a different event, the first successful write after promotion.
Neither time measures the application switching to a streaming replica.

### Verify protection before signing

Read the [release check](../../tests/security/main_rule.py).

```python
                    and check.get("context") == "Dependency and secret scan"
                    and check.get("integration_id") == 15368):
```

The first line matches the check name. The second identifies GitHub Actions
as its source. Run `python3 tests/security/main_rule.py` with the GitHub
command-line client signed in. Why could it fail after a successful scan?
The [runbook](../../docs/ci-runbook.md#required-check-for-release-candidates)
explains how to check whether the rule actually requires that scan on main.

### Revision exercise · MVP candidate

Read the [lab results](../../docs/release-security.md#mvp-candidate-lab-results)
for `64f8ef7`. Why did the legacy endpoint return `401`, then `404`, then
`401`? Without a valid token the enabled route rejects the request. The
upgrade disabled the route and rollback restored it. The node registered
over mutual TLS at every stage. The exercise used an unsigned build.
Repeat it after verifying the signed package from main.
