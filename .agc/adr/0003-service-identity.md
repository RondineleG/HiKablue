# ADR-0003 — Product identity and application authorization

- Status: Decided for planning, implementation gated by HK-1
- Date: 2026-12-28
- Program: F0-ADR-HK00
- Related specification: [Integration contracts](../../vpn-debian-specification.md#5-integration-contracts)

## Context

The [node validator](../../control-dotnet/VpnControl/Security/SpiffeCertificateValidator.cs)
binds one node URI to a NodeChannel peer. A node can carry traffic from several
products. A WireGuard route proves reachability. Neither that route nor the node
registration identifies the product requesting a document or the user delegating
access. [Administrative roles](0002-admin-authorization.md) have a separate purpose.

## Decision

Require mutual TLS for each product workload and explicit authorization at
the receiving application. Issue a distinct credential per workload and
environment. Map a single verified service URI to a registered product and
instance in a dedicated service trust configuration. Never reuse a node URI,
node key or admin credential. Keep the existing node validator unchanged.
Validate the intended server identity on the client as well.

For HTTP, the receiver binds the authenticated caller to the token's authorized
client and checks issuer, audience, lifetime, tenant, delegated subject when
required and operation scope. Reject missing or conflicting identity. Never
trust identity headers supplied by the caller. If a proxy terminates TLS, it
must authenticate the next hop and convey verified identity over a protected
channel before this route can be enabled.

For events, authenticate the producer at ingress and authorize publication
by product, tenant, type and version. Authenticate consumers independently.
On replay recheck authorization and deduplicate the event ID within its scope.
Log the decision, correlation ID and policy revision without tokens or payloads.

## Alternatives and consequences

Certificate-only access cannot distinguish two delegated users. HTTP-only
access leaves peer identity unchecked at the transport boundary. Combining
both requires issuance, rotation and policy distribution. Start disabled.
HK-2 must document enrollment, bounded overlap during rotation and revocation.
HK-3 supplies authenticated discovery and HK-4 defines the default-deny matrix.

## Acceptance and rollback

HK-6 must exchange one authorized request and one event between two products
in an approved lab. Repeat with a node certificate, wrong audience, expired
credential, wrong tenant, revoked producer and duplicate delivery. Require
denial before side effects or a single effect for the duplicate. Demonstrate
rotation and retirement of the old key. HK-7 requires separate deployment
network evidence. Disable the service route and revoke the workload credential
to roll back, preserving existing node sessions and administrative access.

This record changes no runtime, certificate, routing, book milestone or network.
