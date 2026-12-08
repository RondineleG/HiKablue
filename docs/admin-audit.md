# Administrative audit operations

Apply the `admin-audit` migration before admitting OIDC operators or
snapshot approvers. A successful privileged state change and its audit
row are written in one PostgreSQL transaction. A failed insert rolls
back the session/outbox change or snapshot binding. Repeated revocation
requests that observe the already-transitioned session do not create
another mutation record. The snapshot path records a repeat as a denial.

Each record contains UTC time, trace correlation identifier, action,
target identifier, outcome and bounded reason code. Identified operations
record the verified issuer, subject and authority. A denied token records
identity only after verification, and no role is asserted for a request
that failed its role check. Snapshot approvals record the actual actor and
the exact node, backend, revision and digest. The free-form confirmation
text may be validated at input and is never persisted in the audit row or
new outbox binding. Do not include keys, tokens, headers or payloads in
confirmation text or operational evidence. Failed denial writes are
reported without request content and the operation remains denied.

## Access and retention

Migrate with a dedicated schema owner. Set
`VpnControl:ApplyMigrations=false` when starting under a separate runtime
database role. Preserve the runtime role's existing application-table
permissions and grant only `INSERT` on `public.admin_audit`. Grant
`SELECT` on that table only to an authorized reviewer role. Keep those
roles distinct from the owner and PostgreSQL superuser. Check with the
actual runtime credentials that inserts succeed and direct reads and
rewrites fail. The migration revokes public access and rejects update,
delete, and truncate even if a role receives those privileges accidentally.

Review by correlation identifier and time range from the authorized
database connection. Denials on administrative surfaces are persisted.
Successful administrative reads generate no durable audit event under
this policy. Enable database access logging for the reviewer role if the
deployment requires traces of audit reads.

Agree the retention period with the deployment owner before rollout.
Use 90 days as the starting policy and confirm applicable requirements.
Schedule retention as an owner's maintenance task. Export any required
records to an encrypted restricted archive and verify it first. During a
controlled transaction, lock the table exclusively, disable the append-only
trigger, delete only records older than the approved cutoff, and re-enable
the trigger before commit. The database owner can override the protection,
so restrict and log maintenance access. Preserve audit data across an
application rollback and retain the expanded database schema. A migration
downgrade drops the audit table and needs a verified export and approval.

## Verification

Run the signed-token, snapshot binding, and audit failure tests in
`control-dotnet/VpnControl.Tests/SessionHttpTests.cs` against PostgreSQL.
The audit failure fixture rejects an insert and verifies no session or
outbox mutation escaped the transaction. Concurrent retries commit only
one change and one matching audit record. The permissions fixture migrates
a disposable PostgreSQL database, then tests EF inserts as the runtime role
and reads as the separate reviewer. It verifies that updates, deletes and
truncates are blocked even after those privileges are granted to the reviewer.
