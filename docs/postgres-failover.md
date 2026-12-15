# PostgreSQL failover and recovery

Failover is an operator action. A physical standby is asynchronous by
default. An acknowledged commit on the primary may be absent after promotion.
Before testing, agree on application RTO and RPO with the service owner.
RTO measures time from failure to the first successful application transaction.
RPO measures missing acknowledged work and the age of the newest recovered
commit. Record the standby replay position and lag before promotion. The
isolated lab exercises a deliberately lost commit and allows 30 seconds for
promotion. Set deployment targets using application-level evidence.

1. Quiesce the control plane and fence the failed primary using the independent
   infrastructure control for the deployment. Confirm its write endpoint is
   unreachable and its service cannot restart as writable. Stop if fencing
   cannot be proven.
2. Record the candidate's replay position and the lag estimate. Confirm the
   candidate is on the expected timeline and catch up where possible. Obtain
   the operator's decision if acknowledged writes may be missing. Promote the
   chosen standby and verify that `pg_is_in_recovery()` returns false.
3. Change the control-plane database endpoint and TLS identity configuration
   together. Restart its connections and check readiness and a controlled
   session transaction before resuming traffic. Verify session state, IP leases,
   and outbox ACKs. Compare accepted audit entries when audit storage is present.
   Keep the old primary fenced. If data is missing, preserve both histories
   and reconcile with the service owner before allocating addresses again.
4. Rebuild the old server from the current primary into a fresh directory
   using [the standby bootstrap](../deploy/debian/bootstrap-postgres-replica.sh).
   Configure a new physical replication slot and verify the rebuilt member
   is in recovery, rejects writes, and replays a new marker. A later planned
   switchback uses the same fencing and validation sequence.
5. Before promotion, rollback can resume the existing primary only after
   confirming its integrity and ownership. After promotion, use the new
   primary as the source of truth. If promotion or restore fails, keep writes
   paused, preserve evidence, and recover into a fresh target using the
   documented logical restore. Check the archive checksum and restore
   transaction before switching the application endpoint.

## Reproduce the database lab

Run on a disposable Debian 13 host or inside a dedicated loopback-only
container with PostgreSQL 16, Bash, and OpenSSL. The script starts temporary
clusters on loopback with no shared data or ports published to the host.

```bash
bash tests/deploy/postgres-backup-restore.test.sh
sudo bash tests/deploy/postgres-replica.lab.sh
```

The replica lab runs TLS hostname rejection, disconnects the standby, commits
one synthetic session/lease/outbox transaction on the primary, stops and fences
the primary, and promotes the lagged standby. It measures the time to the first
committed SQL write and confirms that the missing transaction is absent in
all three tables. It verifies that the address constraint rejects a lease for
a different session using the same address, restores a
logical dump into a fresh database, and rebuilds the old endpoint as a standby.

The fixture uses synthetic database tables and checks database recovery.
Use [the application restore lab](../tests/lab/session-e2e.md) with
`--database-restore` to validate the running client's recovery on a
capable host. The application lab restores a committed administrative
revocation, its audit identity, acknowledged outbox command, and released lease
from the application schema. It times the observed HTTP recovery after a
logical restore and checks that the two intentionally newer sessions are
absent. Production promotion and full application failover require
deployment-specific fencing, service handoff, and audit checks.

## Recorded run

PostgreSQL 16.16 on Debian 13 in a loopback-only container recorded a
database RTO of 390 ms. The induced lag was 560 bytes and the RPO was one
acknowledged synthetic commit. The promotion preserved the preceding
session/lease/outbox transaction. The logical restore and read-only
standby rebuild passed. This single run measures the lab database path.
The [hosted run on d5bf3c3](https://github.com/RondineleG/HiKablue/actions/runs/48074863837)
subsequently passed both recovery jobs. The application job compared the
restored audit record, session, lease and acknowledged outbox command with
their pre-backup state. It also confirmed that two later sessions were
absent. These checks cover logical restore. Measuring service handoff to a
promoted streaming replica remains open in [#40](https://github.com/RondineleG/HiKablue/issues/40).

## Streaming application handoff

On the same isolated Linux runner as the [session lab](../tests/lab/session-e2e.md),
run `bash tests/lab/session-e2e.sh --database-failover`. The test runs two
private PostgreSQL clusters on loopback with disposable credentials. It
streams changes made after the base backup, waits for the standby to replay
the selected WAL position, stops the old writer immediately and fences its
directory. A reachable old writer or a readiness response other than 503
aborts promotion. The test switches the service to the promoted port and
reconnects the agent with the original client and exit engine still running.

The two clocks start at the stop request. The first ends after a verified
SQL commit, the second after control readiness, node registration, session
authorization, lease continuity and a successful HTTP body check. The latter
is a validation interval, not a measurement of continuous packet loss.
Compare the audited revocation and active lease before and after promotion.
A caught-up replica cannot establish a general zero-loss guarantee. Keep
the lagged database test and the logical restore test as separate cases.
The disposable directory is removed on exit. Never point this lab at a
running deployment.
