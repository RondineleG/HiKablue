# ADR-0002 — OIDC roles and audit for administrative operations

- **Status** Proposed. Implementation requires approval.
- **Date** 2026-12-05
- **Related specification** [API surface and trust boundaries](../../vpn-debian-specification.md#5-integration-contracts)

## Context

The control plane authorizes administrative reads, revocation and snapshot
overrides with one shared `X-Admin-Token`. A shared token cannot attribute an
action to an individual operator. The existing OIDC integration already
validates signed access tokens for user sessions, and the node channel uses
mutual TLS for an independent machine identity. [Current token validation](../../control-dotnet/VpnControl/Security/SessionIdentity.cs)

## Proposed decision

Reuse the configured OIDC issuer and API audience. Require a signed, unexpired
access token with a single valid `sub`, the configured administrative scope
and an allowlisted issuer role claim. Define the claim name and allowed role
values as deployment configuration. Fail closed on missing or malformed
claims or when OIDC is disabled. Configure separate authorization policies for
administrative capabilities. Existing owner-authorized session reads and
revocations keep their owner and session-capability checks.

| Proposed role | Administrative capability |
|---|---|
| `vpn-operations-reader` | Read nodes and session inventory, inspect a session or preview a snapshot override |
| `vpn-session-operator` | Revoke a session using administrative authority |
| `vpn-snapshot-approver` | Approve a snapshot override bound to its current node, backend, revision and digest |

Use a public administrative client with authorization code and PKCE for the
dashboard. Keep its short-lived access token in page memory and request only
the administrative scope. Start integration tests with a separate operator
account and an ordinary user account at the same issuer. Preserve the existing
snapshot confirmation and payload binding when moving the authorization check.
[Dashboard endpoints](../../control-dotnet/VpnControl/Endpoints/V1/Admin/OperationsEndpoint.cs)
[Snapshot override endpoints](../../control-dotnet/VpnControl/Endpoints/V1/Nodes/SnapshotOverrideEndpoint.cs)

## Audit trail

Record UTC time, correlation ID, verified issuer and subject, applicable
role, action, target, outcome and a bounded reason code. Record authorized
mutations and denials. Record administrative reads according to an explicit
retention policy. Log the authenticated subject only when token validation
succeeds. Omit tokens, headers, private keys and request bodies. Use structured
fields and restrict access to the audit store. Persist successful mutations
and their audit records in one database transaction. For snapshot approval,
retain the existing backend and digest binding and record the actual actor.
Define how operators examine denied events and how long records are retained
before rollout.

## Cutover and risks

Introduce the policies and test them in an isolated deployment. Exercise valid
roles, ordinary users, a missing scope, a different issuer or audience,
expired tokens and a rejected audit write. Preserve owner access in the same
tests. Switch the dashboard and operational tooling to bearer authentication.
Keep the old token restricted to an explicitly chosen migration mode and set a
cutoff date. Remove the old header and its encrypted credential after the
cutoff. Document a timed rollback to the previous release. Never treat a failed
OIDC check as an automatic cue to retry with the old shared token.

Role claims can vary by issuer and may remain valid until an access token
expires. Pin the claim mapping and use short token lifetimes. Issuer outages
can remove operator access, so define who may invoke rollback and how they
verify and audit it. The dashboard callback must validate state, and browser
script access to bearer tokens makes same-origin controls and CSP important.
Rejecting a mutation when its audit write fails may delay recovery operations.

## Alternatives

- Keep rotating the shared token. Deployment is simple, with coarse access
  and no verified operator identity.
- Issue a unique mTLS certificate to each administrator. This provides strong
  actor identity but adds a separate client and certificate lifecycle, and it
  complicates browser enrollment.
- Store an application-side privilege table keyed by issuer and subject.
  Role changes take effect at the application, at the cost of maintaining a
  second authorization directory with its own lifecycle and recovery needs.

## Retire the HTTP heartbeat after migration

1. Inventory callers of `POST /internal/heartbeats`, including the telemetry
   demo, readiness checks and lab fixtures. Keep the endpoint loopback-only
   and authenticated with its existing shared credential during migration.
   [Current HTTP intake](../../control-dotnet/VpnControl/Endpoints/Internal/HeartbeatEndpoint.cs)
2. Move remaining legitimate heartbeat senders and exercises to the mTLS
   `NodeChannel`. Verify registration, health changes, metrics, expiry and
   reconnection. Compare the node list and alerting expectations with the
   existing demo. [gRPC heartbeat handling](../../control-dotnet/VpnControl/Services/NodeChannelService.cs)
3. In a later approved release, support starting with the legacy intake
   disabled. Tie the startup requirement for `heartbeat-token` to that
   intake. Validate disabled behavior and credential rollback in a Debian VM.
4. Once monitored deployments have no legacy callers for an agreed window,
   remove the route, shared secret and obsolete test fixtures in a subsequent
   change. Keep listener exposure subject to a separate review. The retirement
   of one loopback route does not authorize new public listeners.
