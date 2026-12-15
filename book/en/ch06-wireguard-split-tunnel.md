<!-- chapter-id: ch06-wireguard-split-tunnel -->
# Chapter 6 — WireGuard and an Explicit Split Route

The preceding chapters built a transport for learning. Here Linux
WireGuard handles encryption, key agreement, and peer traffic. HiKablue
still decides who gets an IP address, applies and acknowledges changes, and
takes the lease back after confirmed revocation.

## From a local key to an active session

1. `vpn-cli` generates a private key with `wg genkey`, derives its public
   key locally with `wg pubkey`, and submits the public key over HTTPS.
2. The C# control plane selects a WireGuard node, reserves an IPv4 address
   in PostgreSQL, and records a provisioning command in the outbox. The
   authenticated gRPC stream delivers the client public key and leased
   address to the Go agent.
3. The agent installs that public key with the assigned address as a
   `/32` AllowedIPs entry. It reads back the kernel configuration before
   returning the ACK that makes the session active.
4. The active response supplies the node public key and UDP endpoint.
   The client programs its private key through standard input and installs
   a route for the configured private service prefix. The endpoint stays
   reachable on the underlay.
5. Revocation removes the corresponding kernel peer and confirms its
   absence before the control plane releases the lease. Other peers keep
   their routes and keys.

## Reading the code

In [`vpn-cli.rs`](../../engine-rust/src/bin/vpn-cli.rs), the create request
adds just two fields for WireGuard.

```rust
if let Some(public_key) = wireguard_public_key {
    payload["transport"] = "wireguard".into();
    payload["peerPublicKey"] = public_key.into();
}
```

- The condition selects the explicit WireGuard profile when a local public
  key exists. Clients running earlier exercises can continue using the lab
  transport.
- `transport` makes node selection and the provisioning format explicit.
- `peerPublicKey` is the exchangeable half of the keypair. The private
  bytes stay in the client's process and kernel interface. They never go
  into REST, the outbox, or the process arguments.

In [`wireguard.go`](../../agent-go/wireguard.go), provisioning checks actual
kernel state before returning success.

```go
applied, err := h.appliedPeers(ctx)
if err != nil {
    return err
}
if applied[peer.key] != peer.address {
    return fmt.Errorf("WireGuard peer did not install the assigned address")
}
```

- `appliedPeers` reads AllowedIPs from `wg` after the apply. An unreadable
  response is an error, so there is no successful ACK.
- The result is indexed by public key and must match the leased `/32`.
  If it differs, the dispatcher can retry without treating the peer as
  active.

## Run the isolated exercise

Follow the [session lab prerequisites](../../tests/lab/session-e2e.md#prerequisites)
on Debian. Install `wireguard-tools` and use a kernel with WireGuard support.
Run the exercise with synthetic traffic in the isolated lab:

```bash
tests/lab/session-e2e.sh --wireguard
```

The node's test endpoint is `192.168.50.1:51820` and the private HTTP
service is at `10.80.1.100:8080`. Each client routes `10.80.1.100/32`
through its own WireGuard interface. The test checks the underlay route,
the absence of a default route, and the public key stored for each session.
On Debian 13 in a network-isolated container, both clients completed a
handshake and retrieved the expected HTTP body. Revoking A removed its
peer and tunnel while B kept receiving responses. Stopping the agent
removed its owned interface.

Reconnecting the control stream triggered a snapshot that would remove a
synthetic peer. The deletion guard kept the peer until an administrator
authorized that snapshot by its backend instance, revision, and digest.

A Debian 13 VM also reached a WireGuard node on a Debian 13 host through
an isolated network. The client checked the split route, handshake,
bidirectional traffic, and HTTP. Revocation released the lease and each
side removed its interface on exit.

If the control plane reports `active` but HTTP fails, check the endpoint
route and the timestamp from `wg show` first. A successful handshake
without an HTTP response calls for checking the service route and return
path. An interface ownership error means another process owns the name or
the current state directory lacks the prior ownership record.

## Exercise — protect the underlay

Predict what happens if you give the client `192.168.50.0/24` as its split
route while retaining the same endpoint. Hint: compare the destination of
the encrypted UDP packets with the proposed route. Check the answer with
`wireguard_cli_keeps_the_endpoint_on_the_underlay` in the Rust CLI tests.
The client refuses the configuration before installing the interface.

## Glossary

- **WireGuard** is the Linux VPN transport used here. `wg` is its
  configuration and inspection tool. `genkey` creates a private key and
  `pubkey` derives the shareable public key.
- **AllowedIPs** associates a peer with address prefixes for packet
  selection and source validation. A `/32` is a single IPv4 address.
- **Split tunnel** sends selected routes through the VPN. The **underlay**
  is the original network the encrypted UDP packets use.
- **Outbox** is PostgreSQL's pending-command table. **ACK** is the agent's
  acknowledgement that it applied and verified a command.
- **HTTPS** protects the client API connection. **gRPC** carries control
  messages to the agent. **mTLS** authenticates both ends of that channel.
- **Namespace** is a Linux network stack with its own interfaces and
  routes. The automated lab gives each client and the exit node its own.

## Revisions

- `r0` — Deliver public-key provisioning, a kernel WireGuard backend and
  an IPv4 split route. Record the isolated two-client HTTP and revocation
  exercise. Full tunneling has its own DNS, IPv6, NAT, and route tests.

## Target-network acceptance

Run the split, full, and signed OIDC lab modes before testing the target topology. Agree on the approved endpoints, synthetic workload, fault window, thresholds, and rollback. Complete the observation matrix with measured probe latency, throughput, roaming and cleanup. The Codex run stopped at the missing WireGuard tools check. The target run is pending.

Read the [acceptance record](../../docs/wireguard-network-acceptance.md). For the exercise, pick the test-service address and the outer UDP endpoint from your approved plan. On a split tunnel, compare the devices printed by `ip -4 route get ADDRESS` with the baseline. The first should use the tunnel and the second the underlay. The command asks the kernel to resolve one IPv4 route. OIDC is OpenID Connect, the identity layer used in the signed-token lab.

The hosted isolated matrix later passed all three modes. Its full-tunnel run measured 37 ms HTTP recovery after roaming and 33.5 Mbit/s TCP in each direction.

### Check both clients
Read the [HTTP sampler](../../tests/lab/http-samples.py).

```python
        p95 = samples[ceil(0.95 * len(samples)) - 1]
```

The sorted list contains successful probes. The ceiling function rounds
the rank up and subtracting one converts it to a zero-based index.
With 30 successes, which sample gives the 95th percentile (p95)?
Check that the result is the 29th. Compare the two client reports in the
[isolated lab](../../docs/wireguard-network-acceptance.md#bounded-sample-window-in-network-namespaces).
Even one failed probe fails the run.
