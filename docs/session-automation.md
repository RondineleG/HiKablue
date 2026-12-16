# Service access to WireGuard sessions

Give each orchestrator environment a distinct subject at the existing HTTPS token issuer and assign only the `vpn.sessions.automation` scope. The bearer must target the configured API audience and carry an issue time and an expiration no more than ten minutes apart. Configure the subject, the exact eligible WireGuard node and a session lifetime ceiling in seconds.

```json
{
  "VpnControl": {
    "SessionAutomation": {
      "Grants": {
        "review": {
          "Subject": "norand-review-service",
          "NodeId": "review-edge",
          "MaxTtlSeconds": 120
        }
      }
    }
  }
}
```

Enable `VpnControl:UserAuthentication` and configure its authority, audience and human session scope before applying a service grant. The server requires HTTPS, checks the service scope independently and refuses administrative operations by a configured service subject. Keep the control plane listener on loopback and use the deployment's authorized private access path with TLS through to the control plane. Store the credential in the orchestrator's secret provider.

1. Generate a WireGuard key pair in the authorized runner. Keep the private key there. Use `POST /v1/sessions` with the public key, `transport` set to `wireguard`, the granted `nodeId` and a positive `ttlSeconds` within the grant. Send the signed bearer and an `Idempotency-Key` derived from the approved operation. Reuse the key for retries of that operation.
2. Store the returned `sessionToken` as a secret and poll `GET /v1/sessions/{id}` with the service bearer and `X-Session-Token`. Start the runner's connection once the state is `active`. A pending lease is waiting for the node to apply the peer and acknowledge it.
3. Call `DELETE /v1/sessions/{id}` with the same two credentials to revoke access. Poll until `revoked` before using the address for another operation. The control plane holds the lease until the node acknowledges removal. The service can renew its bearer under the same subject during a session.

The issuer, subject and node determine the owner stored for a service session. Another service subject cannot use the session even if it knows its identifier and session token. The same approved operation returns its established session. Reusing its key with different parameters returns a conflict. The platform enforces the configured duration on the receiver and caps grants at 900 seconds.

To remove a service's authority, revoke its issuer credential and remove its grant. An operator can revoke outstanding sessions through the existing administrative flow. The outstanding leases also expire at their configured deadlines. Use the session receipt and existing node acknowledgments to verify that removal has reached the data plane.

The signed service path is covered by the HTTP tests against PostgreSQL. The isolated `tests/lab/session-e2e.sh --wireguard-oidc` exercise uses a disposable issuer, a test session, an HTTP request through WireGuard, and receipt of the removal acknowledgment. [Lab prerequisites](../tests/lab/session-e2e.md)
