<!-- chapter-id: ch09-administrative-authorization -->
# Administrative authorization

A verified access token establishes an administrative identity. The API reuses
the configured issuer and audience, requires one subject and an unexpired
signature, and checks the dedicated scope and role before accessing a resource.
The operations reader can inspect nodes, sessions, and snapshot metadata.
The session operator and snapshot approver each have one mutation, gated
until the audit migration. Owners continue to present their user identity
and their separate session capability.

```csharp
        var subject = SingleString(principal.FindAll("sub"), 256);
        var issuer = SingleString(principal.FindAll("iss"), 512);
```

The first line requires a single subject claim within 256 characters.
The second bounds the verified issuer identifier. The configurable role
claim is matched against the three literal role values explained in the
[control-plane runbook](../../control-dotnet/README.md#administrative-authorization).

To exercise negative cases, run the .NET `SessionHttpTests` using the
[CI prerequisites](../../docs/ci-runbook.md#validate-a-change-locally).
Find the case that supplies the shared header and a token from the wrong
issuer. The node list must return 401 even though the header has the
legacy value. The deployment selects one mode and legacy access expires
at its configured cutoff.

**Glossary.** OIDC is OpenID Connect. A claim is a signed token field,
`sub` identifies the subject, `iss` identifies the issuer, and scope
limits the intended use. The audience identifies the API. A role grants an
operation within that scope. `principal` contains the authenticated
claims. `SingleString` rejects duplicate, malformed or oversized claims.
HTTP 401 is an unauthorized response.

Administrative validation also rejects repeated JWT field names and duplicate
entries in the role claim. JWT stands for JSON Web Token.

## Transactional audit

Both administrative mutations now commit with their audit record. The record
holds verified actor, operation, target, result, time and trace correlation.
Snapshot approval also records its backend, revision and digest. The
[operator runbook](../../docs/admin-audit.md) explains privacy and access.

```csharp
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
```

The first line sends the tracked session, outbox and audit changes to the
database. The second commits their shared transaction. If either fails,
the operation does not report success. Run the audit failure HTTP test as
an exercise and check the pending session and empty audit list after the
rejected insert. EF Core is the .NET database mapper. `db` is the context,
`tx` is the transaction, and `cancellationToken` carries request cancellation.

The PostgreSQL permissions test verifies an append using the runtime role,
a read using the reviewer role, and rejection of updates, deletes and truncation.

## Dashboard sign-in with PKCE

The browser saves a short-lived state and verifier across the redirect.
It consumes them before exchanging the code, then keeps the API token in
page memory. The [Debian runbook](../../deploy/debian/README.md#operations-dashboard-and-owner-quota)
lists the exact redirect and allowed issuer endpoints.

```javascript
    const state = base64Url(crypto.getRandomValues(new Uint8Array(32)));
    const verifier = base64Url(crypto.getRandomValues(new Uint8Array(32)));
```

The first line creates random callback state. The second creates a separate
random PKCE verifier. The browser sends a SHA-256 challenge and later proves
it has the verifier. Try the mismatching-state case in the browser fixture.
The token exchange count must stay at zero. PKCE means Proof Key for Code
Exchange, S256 is the SHA-256 challenge method, and `base64Url` encodes
bytes for a URL. Access tokens disappear on sign-out or expiry.

The one-time callback exercise confirms that reopening the same callback
URL leaves the exchange count at one.
