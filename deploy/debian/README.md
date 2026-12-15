# Debian deployment and rollback runbook

This directory installs versioned binaries, systemd units, and editable
sample configuration for the TUN/UDP laboratory and the WireGuard profile.
The installer copies files and ends before service startup. Operators
provision credentials and explicitly select which service to start.

## Contents

- `build-release.sh` — builds the Rust engine and client CLI, the Go agent,
  and the published .NET control plane into one versioned release tree.
- `install.sh` — installs that tree under `/opt/hikablue/releases/<version>`,
  copies units/samples, creates service users on a real host, and atomically
  moves `/opt/hikablue/current`.
- `rollback.sh` — restores the previous release's systemd units and
  atomically switches `/opt/hikablue/current` back to that release.
- `backup-postgres.sh` / `restore-postgres.sh` — create and transactionally
  restore private, checksummed PostgreSQL custom-format backups.
- `bootstrap-postgres-replica.sh` — seed a verified physical standby over TLS.
- `issue-certificates.sh` — sign an approved node or server certificate request.
- `provision-credentials.sh` — encrypts operator-issued credentials with
  `systemd-creds`, rotates versioned credential sets, and rolls them back.
- `systemd/` includes units for the engine, node agent, control plane,
  managed client, and scheduled database backup.
- `config/` — secret-free samples. Copy them once, then edit the root-owned
  live files outside git.
- `lab-node-setup.sh` / `lab-node-cleanup.sh` — the older milestone-2 lab
  helpers; they do not install the milestone-5 services.

## Build

From a clean checkout with the pinned Rust, Go, and .NET toolchains:

```bash
deploy/debian/build-release.sh --force
```

The output is `artifacts/release/hikablue-<commit>` unless `--output` is
given. The directory contains `VERSION`, `BUILD_INFO`, `bin/` (including
`vpn-engine`, `vpn-cli`, and the backup/credential tools), `control/`,
`systemd/`, and `config/`. It must not contain private keys, tokens, or a live
database connection string.

## Install or upgrade

Copy the release directory to the target Debian host, then run:

```bash
sudo deploy/debian/install.sh --release /path/to/hikablue-<version>
```

Repeat installation is intentional and safe: an identical version is reused,
while the same version with different content is rejected instead of being
mutated in place. A different version becomes the new `current`; the former
`current` is recorded as `previous`. Release and parent directories are
normalized to service-readable permissions even under a restrictive umask;
live `.env` files remain root-owned mode `0600`. Services are installed but
not started.

The real install creates these service users when absent:
`hikablue-engine`, `hikablue-agent`, and `hikablue-control`. The engine unit
runs with only `CAP_NET_ADMIN`; the agent and control plane receive no
network-admin capability. The engine unit also joins `hikablue-agent` as a
supplementary group only so the unprivileged engine can group-own its local
Unix sockets. Both sockets are mode `0660`; socket ownership grants the IPC
connection, while the control socket still authorizes every peer with
`SO_PEERCRED` and the numeric agent UID. No unprivileged `chown` is needed.
The agent's expiry state directory is `/var/lib/hikablue/agent-state`,
owner-only (`0700`).

For offline validation or tests, use a temporary root. This touches no host
users, services, routes, or firewall state:

```bash
deploy/debian/install.sh --release /path/to/release --root "$(mktemp -d)" --no-systemctl
bash tests/deploy/install-rollback.test.sh
```

## Encrypted systemd credentials

The samples in `config/` are copied to `/etc/hikablue/*.env` only when those
files do not already exist. They contain non-secret settings only. Issue
certificates and create the source credential directories out of band; each
directory must be mode `0700`, and each credential file mode `0600`.

By default, the control source directory requires these inputs:
`connection-string`, `heartbeat-token`, `admin-token`,
`session-token-secret`, `server.crt`, `server.key`, and `lab-ca.crt`.
To omit `heartbeat-token`, first verify authenticated NodeChannel telemetry
and follow the [staged migration](../../docs/heartbeat-migration.md).
The application flag alone does not change the credentials that systemd
loads before startup. Preserve the other credentials when applying the
drop-in and keep the previous version available for rollback.

The node source directory contains `lab-ca.crt`, `node.crt`, and `node.key`.
The installer never creates these values. The control token secret must be
at least 32 bytes.

On Debian 12 or later with `systemd-creds` available, encrypt and stage each
role on the host that will run it:

```bash
sudo deploy/debian/provision-credentials.sh \
  --role control --source-dir /root/hikablue-control-credentials
sudo deploy/debian/provision-credentials.sh \
  --role node --source-dir /root/hikablue-node-credentials
```

`--with-key=host` makes each encrypted credential set specific to that
machine. The script keeps encrypted versions under
`/etc/hikablue/credentials/<role>/versions/` and atomically switches the
`current` symlink; it does not copy plaintext inputs into the store. systemd
decrypts credentials into its private runtime credential directory.
`hikablue-control.service` loads the control files and the .NET startup code
maps them into configuration; the agent wrapper passes the node certificate
paths from `CREDENTIALS_DIRECTORY` to `vpn-agent`.

To rotate credentials, prepare a new private source directory and rerun the
same command for that role, then restart its service. The previous encrypted
version is retained. Roll back by switching the links back and restarting:

```bash
sudo deploy/debian/provision-credentials.sh --role control --rollback
sudo systemctl restart hikablue-control.service
```

Repeat with `--role node` and restart `hikablue-agent.service` for node
credentials. Host-key-encrypted files cannot be moved to another host; issue
or copy the protected source values through the approved secret process and
reprovision there. Never commit source credentials or the encrypted store.

## Start, inspect, and stop

After configuration:

```bash
sudo systemctl enable --now hikablue-engine.service hikablue-agent.service
# on the control-plane host:
sudo systemctl enable --now hikablue-control.service

journalctl -u hikablue-engine.service -f
journalctl -u hikablue-agent.service -f
journalctl -u hikablue-control.service -f
```

The agent unit requires and is part of the engine unit. An engine restart
therefore restarts the agent; the agent also exits by itself when it observes
a changed engine `backend_instance_id`, so `Restart=always` starts it with
the fresh identity even if the engine is replaced outside systemd.

Offline installation and real service startup are separate verifications.
`tests/deploy/install-rollback.test.sh` proves file layout and symlink
transitions in a temporary root; it does not prove that systemd can start
the units. On a real Debian host, verify startup separately. The engine
and agent units must be `active`, the metrics and control sockets must be
group-owned by `hikablue-agent` with mode `0660`, and the agent must be
able to call `GetMetrics` and `GetSessions`.

Stop services explicitly:

```bash
sudo systemctl stop hikablue-agent.service hikablue-engine.service
sudo systemctl stop hikablue-control.service   # control-plane host
```

## Rollback

```bash
sudo deploy/debian/rollback.sh
# Verify the live settings and credentials before restarting.
sudo systemctl restart hikablue-engine.service hikablue-agent.service
# or, on the control-plane host:
sudo systemctl restart hikablue-control.service
```

`rollback.sh` checks and stages the previous release's units before it
changes the installed files. It aborts preflight if a previous unit is
missing or an installed unit path is a directory. It restores the units,
switches `current`, and records the displaced release as the new rollback
target. Before restarting, check that the live settings and credentials
match the restored units.
Keep database migrations backward-compatible within the supported rollback
window. Restore the pre-upgrade database backup if the older release cannot
use the upgraded schema.

Before upgrading the control plane, create a private custom-format backup.
The commands use libpq connection settings and a protected `PGPASSFILE` (or
an equivalent local service identity); do not put database passwords in
arguments. Set `PGUSER` and, when needed, `PGHOST` and `PGPORT` in the
operator environment. Because the helpers run through `sudo`, configure the
sudo policy to permit preserving `PGUSER`, `PGPASSFILE`, `PGHOST`, and
`PGPORT`, then pass those names with `--preserve-env`. If policy does not
permit that option, run the helper from an authorized privileged environment
with the same libpq settings. Create the parent once and record the unique
directory path for the later restore:

```bash
sudo install -d -m 0700 /var/backups/hikablue
backup_dir="/var/backups/hikablue/before-upgrade-$(date -u +%Y%m%dT%H%M%SZ)"
sudo --preserve-env=PGUSER,PGPASSFILE,PGHOST,PGPORT \
  deploy/debian/backup-postgres.sh \
  --database vpn_control \
  --output-dir "$backup_dir"
```

The output directory must not already exist. The script writes a mode-`0600`
archive, metadata, and SHA-256 checksum in a mode-`0700` directory.
Restore requires an existing, empty target database, the exact
`--confirm-database` value, and a valid archive/checksum. The target may use a
different name from the source database recorded in the backup; this lets an
operator retain the original database until the restored copy is verified.
Create a new target from `template0` using the same database administrator
identity configured for libpq. `template0` guarantees a pristine schema; if
the source uses non-default encoding or locale settings, pass matching
`--encoding`, `--lc-collate`, and `--lc-ctype` values to `createdb` (and the
matching ICU provider/locale options when applicable). The restore does not
use `--create`, so apply any database-level owner, privileges, comments, or
settings the application requires after restoring and before starting the
control plane. Set `PGUSER` to the database administrator role and configure
protected authentication through `PGPASSFILE` or an approved local identity;
set `PGHOST` and `PGPORT` when needed. Do not put passwords in command
arguments:

```bash
restore_database="vpn_control_restore"
: "${PGUSER:?set PGUSER to the database administrator role}"
createdb --username="$PGUSER" --template=template0 "$restore_database"
sudo systemctl stop hikablue-agent.service hikablue-engine.service
sudo systemctl stop hikablue-control.service
sudo --preserve-env=PGUSER,PGPASSFILE,PGHOST,PGPORT \
  deploy/debian/restore-postgres.sh \
  --database "$restore_database" \
  --backup-dir "$backup_dir" \
  --confirm-database "$restore_database"
# Verify the restored database, update the protected connection-string credential,
# then start the services.
sudo deploy/debian/provision-credentials.sh \
  --role control --source-dir /root/hikablue-control-credentials
sudo systemctl start hikablue-control.service
sudo systemctl start hikablue-engine.service hikablue-agent.service
```

Run the stop/start commands on the hosts that own those services; keep all
nodes stopped while restoring the database. Reuse the exact `backup_dir`
value recorded when creating the backup. `pg_restore` validates the archive before applying it and uses one
transaction. The helper checks that the target has no user-created schemas
or objects before restoring, including large objects, subscriptions,
foreign-data objects, nonstandard procedural languages, default privileges,
event triggers, publications, and database-scoped settings. `--clean` only
drops objects listed in the archive and would leave later, unlisted objects
behind, so the helper refuses to merge into a populated database.
This keeps the old database available for rollback while the restored target
is checked. After verification, update the protected control-plane
`connection-string` credential to point to the restored database and restart
the services. `pg_restore --create` is not used because PostgreSQL does not
allow it with `--single-transaction`.
Restoring only PostgreSQL while agents or engines retain newer in-memory
state can make desired and applied state disagree. Starting a node after a
restore changes its backend identity; the control plane reconciles the empty
backend and rekeys eligible sessions before they become active again. While
the control plane awaits authenticated registration, it returns HTTP `503`
for archived active sessions. After a fresh session provision is ACKed, the
API returns the registered backend identity with the keys. A running
`vpn-cli` can then replace its engine even if the backup rewound the numeric
key epoch. Update the control plane before clients so they can read this
identity. Verify connectivity with `tests/lab/session-e2e.sh --database-restore`
in the isolated lab. The checksum verifies archive integrity against the
manifest. Apply EF Core migrations with `dotnet ef database update` or
the service startup path used by the deployment. Roll back the database only
from a backup or an explicitly tested reverse migration.

## Verify an upgrade and rollback under systemd

The temporary-root test verifies release selection and file contents. The
Debian 13 session lab exercises recovery with processes started by the
test script. Use a disposable Debian VM with systemd as PID 1 to verify the
packaged service lifecycle. Prepare two versioned releases with compatible
database schemas, an isolated test network and database, and the test
credentials described above. Use only synthetic traffic.

The automated check provisions test-only credentials and a temporary
database and client network inside a fresh VM. Run it with PostgreSQL,
the .NET runtime, `/dev/net/tun`, and the common lab tools available.

```bash
sudo bash tests/deploy/systemd-upgrade.test.sh /path/to/release-v1 /path/to/release-v2
```

In an isolated Debian 13 QEMU VM, install `f438f0095a4d`, upgrade to
`5a3a7a7e5447`, and rollback to `f438f0095a4d` all passed. Each phase
verified database readiness, mTLS registration, socket ownership, HTTP
through the tunnel, confirmed revocation, and transient route cleanup.

1. Install the first release, stage its credentials, and start the services
   as described above. Record the release version, confirm each required
   unit is active, and verify database readiness, agent registration, and
   both engine sockets. Provision a test session and record the expected
   HTTP body returned through the tunnel.
2. Follow the install or upgrade procedure for the second release and
   restart the units. Check that `current` selects the second release and
   `previous` selects the first. Repeat the readiness, registration,
   socket, and tunnel checks with a test session.
3. Follow the rollback procedure and restart the units. Check that
   `current` again selects the first release and that the installed unit
   files match that release. Repeat the same service and HTTP checks.
   The backup and restore procedure applies separately if the schema
   changes.
4. Stop the three services and verify that the engine's transient TUN
   interface and connected route are removed. Record the two release
   versions and the observed results without including keys or tokens.

On the VM, run the relevant checks for each role after starting its units.
Agent registration also checks access to the control socket because the
agent reads the backend identity through `GetSessions` before registering.

```bash
readlink /opt/hikablue/current
systemctl is-active hikablue-engine.service
systemctl is-active hikablue-agent.service
systemctl is-active hikablue-control.service
stat -c '%a %U %G %n' /run/hikablue-engine/engine.sock /run/hikablue-engine/control.sock
sudo -u hikablue-agent /opt/hikablue/current/bin/vpn-agent \
  --metrics-sock /run/hikablue-engine/engine.sock
```

## Backend-reset ordering

Backend registration, old-generation command invalidation, and reset snapshot
enqueue are one PostgreSQL transaction under the same node-row `FOR UPDATE`
lock used by session creation. Reconnecting the same backend before the reset
ACK reuses the pending reset row rather than enqueueing another snapshot that
contains old sessions. While that row is `pending` or `sent`, the node is
ineligible for new sessions. The reset snapshot is empty; it carries the
pre-restart session IDs only as completion metadata. After its valid applied
ACK, each non-expired pending/active session receives new directional keys,
wire indexes, `key_epoch`, and lab wire-session ID. Its API session ID,
virtual IP, owner token, and lease remain unchanged. A new `ProvisionPeer`
command is then ACKed before the session returns to `active`. Sessions already
revoking or expired become `revoked` and release their lease only after this
confirmed empty-state ACK.

## Failure tracing order

When a tunnel carries no traffic, inspect in this order:

1. control-plane session status and failure reason;
2. outbox command state and ACK (`sent` is not application);
3. `journalctl -u hikablue-agent.service` for registration, fencing, and
   backend-instance messages;
4. `GetSessions`/`GetMetrics` through the engine Unix sockets;
5. client route and TUN existence;
6. node forwarding and return-path configuration.

A backend restart is not a transparent continuation of the old data plane:
old key epochs and counters are gone with the process. After the fresh backend
confirms its empty state, eligible API sessions are reprovisioned with fresh
keys while retaining their IDs and leases. The `vpn-cli` client polls the
owner-authenticated status endpoint, stops its old engine when it sees a
pending/new epoch, and starts a new engine only after the session is active.
Clients not managed by `vpn-cli` must obtain and install the new keys through
their authorized client flow; stale keys cannot authenticate packets.

## WireGuard systemd profile

Install `wireguard-tools`, `iproute2`, and `nftables` on the dedicated
Debian node. Set the node identity and the WireGuard interface address,
endpoint, and egress in the root-owned `/etc/hikablue/agent.env`.
For forwarding, configure the dedicated node so that new interfaces inherit
IPv4 forwarding from `net.ipv4.conf.default.forwarding` and the configured
egress has IPv4 forwarding enabled. The agent checks both settings and
owns a separate nftables table for forwarding, MSS, and NAT.

Put the node certificate, its private key, CA certificate, and WireGuard
private key in an owner-only input directory. Use `wireguard.key` for the
WireGuard key filename. Provision the encrypted profile and start the
service on the authorized node.

```bash
sudo bash deploy/debian/provision-credentials.sh --role wireguard --source-dir /path/to/private/node-credentials
sudo systemctl start hikablue-wireguard.service
```

The service runs under the existing agent account with `CAP_NET_ADMIN`.
It stages the decrypted WireGuard key in its private `/run` directory with
mode `0600`. systemd removes that directory when the service stops.
The lab agent and the WireGuard service use separate systemd units. Select
one for the node. Apply the same explicit stop, install, and start sequence
for upgrade or rollback. To test both releases, run the following command
in a fresh Debian systemd VM with its external network disconnected.

```bash
sudo bash tests/deploy/systemd-upgrade.test.sh --wireguard /path/to/release-v1 /path/to/release-v2
```

An isolated Debian 13 QEMU VM passed install at `7472d954eff8`, upgrade
to `4ef40c4539ed`, and rollback to `7472d954eff8`. Each phase verified
the service capability and runtime key mode, node registration, HTTP
over WireGuard, confirmed revocation, and cleanup on shutdown.

The full-tunnel client requires `systemd-resolved` using its
`127.0.0.53` DNS stub, and uses `--wireguard-full --wireguard-dns
ADDRESS --wireguard-probe ADDRESS:PORT`. The probe and resolver should
be reachable only through the intended tunnel. See [Chapter 7](../../book/en/ch07-full-tunnel-operation.md)
for the packet paths and the isolated acceptance scenario. Use the
[control-plane configuration](../../control-dotnet/README.md#authenticated-wireguard-sessions)
to enable real user authentication and per-node pools.

## WireGuard target-network acceptance

Use the [acceptance record](../../docs/wireguard-network-acceptance.md) for
the isolated baseline, approval scope, measurement matrix, and rollback evidence.

Use an approved node and two test clients with a test account at the
configured issuer. Record the versions, node pools, allowed egress
interface, control and UDP endpoints, resolver, and test service before
connecting.

1. Record the clients' original routes and resolver settings. Connect
   both clients and wait for the tunneled probe to report connectivity.
   Check the control API over its original path and confirm the assigned
   addresses fall inside the corresponding node pools.
2. Verify the expected DNS answer through the tunnel. Use an approved
   underlay resolver and IPv6 destination to check that both bypass
   attempts are blocked during a full IPv4 session.
3. Send only test data to the approved service. Check TCP transfer in
   both directions and UDP at the agreed MTU. Inspect the exit
   counters and confirm clients cannot reach each other through the node.
4. Revoke one session, verify access stops, and confirm the lease is
   released only after the node acknowledges peer removal. Check that
   the other client remains connected.
5. Recover one test client from abrupt termination, then disconnect it
   normally. Compare the final routes, resolver, and owned firewall
   objects with the baseline.

## Managed WireGuard client

Install the release on the client host and configure `/etc/hikablue/client.env`
using [the sample](config/client.env.sample). Match the WireGuard endpoint to
the registered node. Select `WIREGUARD_ROUTE` for split tunneling, or remove it
and configure `WIREGUARD_DNS` and `WIREGUARD_PROBE` for full tunneling. The full
profile uses `systemd-resolved` with its local stub. The WireGuard keepalive
defaults to 25 seconds. Set `WIREGUARD_KEEPALIVE_SECONDS=0` to disable it.

Register a public OAuth client with device authorization and refresh support.
The issuer must provide OIDC discovery, issue access tokens for the API's
configured audience and scope, and issue a refresh token to the device flow.
The audience is configured at the identity provider for that client. Have the
operator sign in using a browser and keep the resulting credentials owned by the
account running `vpn-cli`. The packaged system service runs as root.

```bash
sudo install -d -m 0700 /var/lib/hikablue-client
sudo /opt/hikablue/current/bin/vpn-cli login \
  --issuer https://identity.example.test --client-id hikablue-cli \
  --scope 'vpn.sessions offline_access' --control-url https://control.example.test \
  --oidc-token-file /var/lib/hikablue-client/oauth.json
sudo systemctl enable --now hikablue-client.service
sudo journalctl -u hikablue-client.service -f
```

For an issuer with a private CA, pass `--issuer-ca-cert` to the login command
and set `ISSUER_CA_CERT` in `client.env`. Set `CA_CERT` separately for the
control API. Keep the OAuth credential path in a private directory. The
client refreshes the bearer before expiry and can repeat an API request with a
new token after a 401. A rejected refresh grant requires a new device login.
Use the same account so an existing session remains accessible to recovery.

The state directory holds the client link ownership and the session request
and capability. On failure, systemd restarts the client. It recovers owned
network objects, revokes the old session, waits for the node to confirm removal,
and requests a new session. An interrupted creation replays the saved request
using the same idempotency key. An intentional service stop, operator revocation,
or normal lease expiry ends the managed session. The OAuth expiration and the
VPN lease lifetime are separate. Check `SESSION_TTL_SECONDS` if the service
stopped at the expected lease deadline.

WireGuard follows the host's IPv4 route to the configured exit address. An
authenticated packet from the new underlay lets the exit learn the client's
new endpoint. Both units can continue using the same public keys and lease.
If roaming stalls, check the original `main` table path to the endpoint and
control address, the exit peer's latest handshake, and the local firewall.

## Operations dashboard and owner quota

Register a public Authorization Code client with S256 PKCE at the configured
issuer. Register the exact HTTPS `/operations` redirect URI. Allow its HTTPS
origin in the token endpoint's CORS policy. Configure
`VpnControl__OperationsDashboardEnabled=true` and
`VpnControl__AdminAuthentication__Mode=Oidc`, then set these non-secret values
under `VpnControl__DashboardAuthentication__` in the control environment.

| Setting | Purpose |
| --- | --- |
| `ClientId` | Public client identifier, with no client secret |
| `RedirectUri` | Canonical HTTPS origin followed by `/operations` |
| `AuthorizationEndpoint` | Issuer's HTTPS authorization URL |
| `TokenEndpoint` | Issuer's HTTPS token URL |
| `LogoutEndpoint` | Optional same-issuer logout endpoint if it supports a public client identifier and the registered redirect |

Open the canonical `/operations` URL and sign in at the identity provider.
The browser requests only the configured administrative scope, validates the
returned state, and keeps the bearer in page memory for at most 15 minutes
and no longer than the issuer reports. Sign out clears local access and
invokes provider logout when configured. The API independently verifies
the bearer and applicable role for every action. Readers can view inventory.
Operators can revoke a known session and approvers can submit a checked
snapshot binding. A revoking session counts as in use until peer removal
is acknowledged.

Use the explicit Legacy mode only for an approved migration or rollback
window ending at `VpnControl__AdminAuthentication__LegacyUntilUtc`. This
dashboard has no legacy entry field. Before the cutoff, roll back to the
previous approved dashboard release and matching encrypted configuration
if needed. After the deployment owner approves the cutoff, retire and
rotate the shared credential and update its packaged systemd load and
provisioning configuration before removing the encrypted file. Until
then keep it protected for the approved rollback window.

Set `VpnControl__MaxConcurrentSessionsPerOwner` to a value between `1` and
`1024` to limit `pending`, `active`, and `revoking` sessions across all exit
nodes for one authenticated owner. `0` disables the limit. A new request over
the limit returns HTTP 429. The same idempotency key and payload still replay
the original session result. If a revoked session still counts toward the
limit, check agent connectivity and the pending removal ACK.

## Schedule PostgreSQL backups

Configure [backup.env](config/backup.env.sample) and place a PostgreSQL
password file named `pgpass` in a private credential source directory. Give
the backup database role the read access required by `pg_dump`. Use a verified
TLS connection for a remote primary. The daily timer is scheduled at 03:00 UTC
with up to 15 minutes of random delay and catches up after downtime.

```bash
sudo /opt/hikablue/current/bin/hikablue-provision-credentials \
  --role backup --source-dir /root/hikablue-backup-credentials
sudo systemctl enable --now hikablue-backup.timer
systemctl list-timers hikablue-backup.timer
sudo journalctl -u hikablue-backup.service
```

To run a backup on demand through the same unit, use
`sudo systemctl start hikablue-backup.service`. A successful run publishes a
unique private directory in `/var/lib/hikablue-backup`. Confirm the checksum
and perform the restore procedure against a fresh isolated database. Check the
unit journal for authentication errors or failed dumps, and manage retention
and off-host copies according to the deployment's recovery policy.

## Initialize a remote PostgreSQL standby

Use the same PostgreSQL major version on both machines. On the primary, create
a login role with `REPLICATION`, configure a dedicated `hostssl replication`
`pg_hba.conf` entry for the replica's address with `scram-sha-256`, and allow
two replication connections during the base backup. Configure PostgreSQL with a
TLS certificate for the primary name used below. The optional named physical
slot must already exist. Monitor slot lag and retained WAL to size storage.

On the standby host, create an owner-only `pgpass` file with a line for the
primary host, port, `replication`, role, and password. Run the command with the
PostgreSQL service account. Select a new absolute data directory whose parent
already exists and is writable by that account.

```bash
sudo -u postgres /opt/hikablue/current/bin/hikablue-bootstrap-postgres-replica \
  --host primary.example.test --port 5432 --user hikablue_replica \
  --ca-cert /etc/hikablue/database-ca.crt --passfile /var/lib/postgresql/replica.pgpass \
  --data-dir /var/lib/postgresql/hikablue-standby --slot hikablue_standby
```

The helper verifies the primary's TLS identity and the backup manifest, then
publishes a new standby directory. It supports PostgreSQL clusters with default
tablespaces. It writes its own `postgresql.auto.conf` with a reference to the
passfile. Before starting PostgreSQL, configure the standby's port, listen
addresses, local TLS files, audit settings, and service according to that host's
layout. The primary's ordinary configuration files inside `PGDATA` may be
present in the clone. After startup, check `pg_is_in_recovery()` and confirm a
known write reaches the standby. On the primary, compare `pg_stat_replication`
with `pg_stat_ssl`. Plan retention, promotion, and failback separately.

## Issue and rotate TLS certificates

Create the private key and certificate signing request on the endpoint host
and keep the private key there. Transport the CSR to the CA operator through
the approved channel. For example, generate a new node CSR from a private
credential source directory on the node host.

```bash
umask 077
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out node.key
openssl req -new -key node.key -subj /CN=exit-node -out node.csr
```

On the issuer host, authorize the node ID against the inventory before signing.
Use a preconfigured CA with an owner-only key. Replace the paths and names in
these examples with the approved values.

```bash
hikablue-issue-certificates node --csr node.csr --node-id exit-node \
  --ca-cert issuer.crt --ca-key issuer.key --days 90 --output node.crt
hikablue-issue-certificates server --csr server.csr --dns control.example.test \
  --ca-cert issuer.crt --ca-key issuer.key --days 90 --output server.crt
```

The node certificate gets `clientAuth` and the SPIFFE URI expected by the
control plane. Server certificates get `serverAuth` and approved DNS or IP
SANs. The signer ignores extensions supplied by the CSR. For an intermediate
issuer, use `--trust-root` to verify the chain and supply the required
intermediates at the TLS terminator. The packaged control and WireGuard units
can use a directly configured trust anchor and certificates signed by it.
Place the signed certificate beside its original private key and provision a
new encrypted credential version. Reissue before expiry with the same node ID
or server names, update the source directory, and restart the corresponding
service. Verify node registration and an authenticated TLS request after rotation.

## Reproduce managed operations

```bash
cargo test --manifest-path engine-rust/Cargo.toml --bin vpn-cli oauth::tests
bash tests/deploy/operator-certificates.test.sh
tests/lab/session-e2e.sh --wireguard-oidc
HIKABLUE_MIN_TCP_MBIT=5 HIKABLUE_MAX_ROAM_MS=15000 tests/lab/session-e2e.sh --wireguard-full
```

Run both network exercises in the isolated lab. The OIDC scenario uses a
synthetic signing issuer and the live control API. It checks that bearer
renewal preserves the session and HTTP connectivity past the original token's
expiry. The full-tunnel scenario switches one client's
underlay subnet and measures HTTP recovery with the same VPN session while the
other client stays connected. It reports TCP receiver throughput in each
direction. The defaults are lab targets. Set deployment targets using the
capacity and recovery requirements of the intended networks.

In a fresh isolated Debian VM with PostgreSQL and systemd, use
`tests/deploy/systemd-upgrade.test.sh --managed-client RELEASE_V1 RELEASE_V2`
with two releases that contain the managed units. For the PostgreSQL streaming
check, run `bash tests/deploy/postgres-replica.lab.sh` as root in an isolated
container or disposable VM with PostgreSQL and OpenSSL. The streaming check
uses temporary databases and loopback TLS.

## Explicit limits

- Acceptance for real traffic requires an authorized check in the target
  network, including the deployment's resolver, identity provider, MTU,
  firewall, and recovery paths.
- The custom UDP engine remains lab-only; do not use these units for real
  traffic.
- The operator configures PostgreSQL, authorizes certificate requests, selects
  which units to enable, and provisions the encrypted credential sets.
