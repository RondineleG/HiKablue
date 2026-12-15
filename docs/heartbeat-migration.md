# Retire the legacy HTTP heartbeat in stages

The [ADR](../.agc/adr/0002-admin-authorization.md) sequences migration,
disablement, and removal. The loopback boundary stays enforced in every stage.

| Caller or fixture | Current path |
| --- | --- |
| Packaged vpn-agent, WireGuard agent and session laboratory | Authenticated mTLS NodeChannel registration and heartbeats |
| Control service startup and deployment readiness | `GET /health/ready`, which checks PostgreSQL |
| Telemetry validation | `tests/lab/session-e2e.sh --telemetry` reads registry state reported by NodeChannel |
| Historical telemetry script, HTTP auth tests and safety fixtures | Retained to verify the legacy path and rollback |

Before disablement, run the NodeChannel and registry tests and the isolated
telemetry and gRPC reconnect lab modes. The telemetry mode requires Debian
lab tools and uses an isolated namespace with one five-byte datagram. It
checks the metric, engine outage and recovery, authenticated reconnect and
the absent legacy route. Verify freshness separately from engine health.
The node registry expires stale nodes independently of the intake protocol.

```bash
bash tests/lab/session-e2e.sh --telemetry
bash tests/lab/session-e2e.sh --drop
bash tests/lab/session-e2e.sh --expire-restart
bash tests/deploy/credentials.test.sh
```

Set `VpnControl__LegacyHeartbeatEnabled=false` once the supported senders
pass. This removes the HTTP route and skips loading its credential in the
application. Preserve the packaged unit's existing credential until the
transition is verified. To provision a fresh credential version without it,
use `provision-credentials.sh --role control --without-legacy-heartbeat`
with the existing source and root arguments. Install the
[example service drop-in](../deploy/debian/systemd/examples/disable-legacy-heartbeat.conf)
under the unit's drop-in directory before restarting a service that uses
this new credential version. Reload systemd and verify readiness plus
the authenticated node stream.

Before applying the example, record every effective credential name and
source from the deployed unit and its drop-ins. The empty
`LoadCredentialEncrypted=` assignment resets the accumulated list. Review the
effective drop-in order and carry forward each existing encrypted credential
except `heartbeat-token` in or after the reset. In particular, retain any
deployment-specific monitoring or issuer credential. Compare the effective
credential list before and after the change and stop before restarting if
any unrelated credential is missing. Keep the original drop-ins available
for rollback.

Use an approved monitoring window and confirm zero legacy callers using
the management-side logs. Treat attempted requests after disablement as
migration gaps. Rollback restores the previous encrypted credential
version when necessary, removes only the migration drop-in, restores
the enable setting, and reloads and restarts the unit. Verify HTTP
authentication and gRPC readiness after rollback. Leave the retained
endpoint, credential provisioning path, and historical fixtures in
place until maintenance owners approve removal in a subsequent change.

## Debian candidate rehearsal

Run the [systemd upgrade test](../tests/deploy/systemd-upgrade.test.sh)
in a new disconnected Debian VM using the [deployment procedure](../deploy/debian/README.md#verify-an-upgrade-and-rollback-under-systemd).
It uses a random lab administrator credential with a one-hour cutoff.
Installation requires an unauthenticated heartbeat to return 401. During
upgrade the test stages the reduced credential set and drop-in and requires
404 with the token file absent. Rollback reactivates the original encrypted
version and requires 401 again. Every phase checks authenticated node
registration, a client HTTP response and revocation. This exercise does
not establish a zero-caller window in a deployment. Leave the compatibility
route available until the owners approve retirement.
