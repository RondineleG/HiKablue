<!-- chapter-id: ch07-full-tunnel-operation -->
# Chapter 7 — WireGuard Full Tunnel and Node Operations

`ch07-full-tunnel-operation` continues [Chapter 6](ch06-wireguard-split-tunnel.md). The full IPv4 profile adds a default route in a dedicated routing table. The UDP endpoint and the pinned HTTPS control address retain their original paths. The client verifies those paths after applying the policy. A hostname for the control API is resolved before the tunnel starts and TLS still verifies its name.

## Read the routing and firewall code

In [the client policy](../../engine-rust/src/bin/vpn_cli/wireguard_full.rs):

```rust
const TABLE: &str = "hikablue_client_full";
const ROUTES: &str = "51820";
const BYPASS_PRIORITY: &str = "1100";
const TUNNEL_PRIORITY: &str = "1101";
const PROTOCOL: &str = "211";
```

1. `TABLE` owns the client firewall and carries a chain that identifies its creator.
2. `ROUTES` holds the WireGuard default. The original default stays in the main table.
3. `BYPASS_PRIORITY` handles the specific IPv4 destinations for control and transport before the tunnel rule.
4. `TUNNEL_PRIORITY` directs other IPv4 traffic to the tunnel table.
5. `PROTOCOL` tags the rules so recovery can match the resources it created.

The firewall allows local loopback, blocks outbound IPv6 beyond loopback, and allows DNS on the tunnel only to the selected resolver. The client registers that resolver with `systemd-resolved` using the root routing domain `~.`. Cleanup reverts the link’s DNS and removes the owned routing policy and firewall. A private record and file lock let the next client recover the same link after an abrupt exit. A temporary WireGuard name lets it record ownership before giving the interface its configured name.

At the exit node, [the forwarding policy](../../agent-go/wireguard_forwarding.go) constructs these selectors:

```go
fromTunnel := fmt.Sprintf("iifname %q oifname %q ip saddr %s", tunnel, egress, pool)
toTunnel := fmt.Sprintf("iifname %q oifname %q ip daddr %s", egress, tunnel, pool)
```

1. The first selector requires traffic from the VPN pool to enter on WireGuard and leave through the configured egress.
2. The second requires incoming traffic to leave through WireGuard toward that same pool. The rules restrict this direction to established or related connections.

The node masquerades matching egress traffic, blocks other forwarding through the tunnel, and caps advertised TCP MSS for both SYN and SYN-ACK. The forwarding profile uses a 1400-byte inner MTU. This gives 1360 bytes of TCP MSS and 1372 bytes of IPv4 UDP payload with standard headers. The agent reports kernel totals for bytes received, bytes sent, and installed peers. With a configured TCP probe, the client logs when it has actually connected through the interface.

## Reproduce and operate

The client adds existing, more specific DNS suffixes as routing domains
on the tunnel link. It keeps the original links' DNS settings intact for
recovery.

During backend recovery, a provisioned full-tunnel client keeps its
interface, routing rules, DNS, and firewall. After a fresh ACK, the client
updates the WireGuard peer on that same interface.

Use an isolated Debian lab with the normal [session prerequisites](../../tests/lab/session-e2e.md#prerequisites), `nftables`, `systemd-resolved`, `dbus`, `dnsutils`, `dnsmasq-base`, and `iperf3`.

```bash
bash tests/lab/session-e2e.sh --wireguard-full
sudo bash tests/deploy/systemd-upgrade.test.sh --wireguard /path/to/release-v1 /path/to/release-v2
```

The first command checks route selection, HTTPS over the original network, DNS through the tunnel, blocked underlay DNS and IPv6, payload sizing, and recovery. The second uses a fresh network-isolated Debian VM with systemd, PostgreSQL, and the .NET runtime. It exercises installation, upgrade, and rollback with encrypted WireGuard credentials. Use the [Debian runbook](../../deploy/debian/README.md) to set up the service and [control configuration](../../control-dotnet/README.md) to use a trusted issuer and separate node pools. Enabling authenticated sessions requires a signed, unexpired access token with the configured issuer, audience, subject, and scope. The server derives session ownership from that subject.

If a session is provisioned and the probe fails, inspect the endpoint path, the peer handshake, the resolver configuration, and the exit firewall counters. If startup reports an existing table or interface, check the previous client's state directory and the owning process before changing resources.

## Exercise

In the isolated lab, predict what happens to a direct query to the original underlay DNS server while WireGuard is active. Hint: the filter handles port 53 before the general tunnel-interface rule. Check the prediction with the UDP and TCP DNS assertions in [the full-tunnel lab](../../tests/lab/wireguard-full.sh). Verify that the same original server responds after disconnecting.

## Glossary

- **IPv4 / IPv6** identify the packet address families. This profile routes IPv4 and blocks outbound IPv6 off the local machine.
- **UDP / TCP** are transport protocols. WireGuard uses UDP, and the control HTTPS connection and reachability probe use TCP.
- **HTTPS / TLS** protect the API with encryption and certificate identity. **DNS** translates names to addresses. `~.` assigns the DNS root routing domain to a link.
- **nftables** manages firewall rules. `iifname` and `oifname` match the incoming and outgoing interface, `ip saddr` and `ip daddr` match IPv4 source and destination, and `masquerade` is source NAT using the egress address.
- **NAT** rewrites network addresses. **MTU** limits the size of a whole IP packet. **MSS** limits TCP segment data. **SYN** and **SYN-ACK** negotiate that limit at connection setup. **ICMP** can report that a packet exceeds a path limit.
- **systemd** manages services and their credentials. **D-Bus** provides local process communication for the resolver. `dig` queries DNS, `dnsmasq` serves lab DNS, and `iperf3` transfers test data.
- **Access token** carries the identity and permissions issued for an API. **Issuer**, **audience**, **subject**, and **scope** name the issuer, destination API, user identity, and permitted action.
- **Pool** is a range of IPv4 addresses assigned to a node. The first usable address is reserved for the node interface.
- `bash` runs the test scripts. `sudo` supplies test privileges in the isolated VM. `--wireguard-full` selects the full scenario and `--wireguard` selects the packaged WireGuard service in the VM test.

## Evidence

The isolated Debian 13 network test passed IPv4 routing, DNS, IPv6
filtering, peer isolation, a 4 MiB TCP transfer in each direction with
ICMP filtered, the UDP MTU boundary, and recovery after a forced exit.
The client also updated the peer in place after a node restart. On a
separate Debian 13 QEMU VM, systemd passed installation, upgrade, and
rollback of the packaged WireGuard service. Each phase carried HTTP,
confirmed revocation, and cleaned up the service's resources.

## Revisions

- `r0` — Record the full-tunnel policy, client recovery, node metrics and deployment profile. Network acceptance on the intended deployment still needs an authorized test there.

## Target-network acceptance

Run the split, full, and signed OIDC lab modes before testing the target topology. Agree on the approved endpoints, synthetic workload, fault window, thresholds, and rollback. Complete the observation matrix with measured probe latency, throughput, roaming and cleanup. The Codex run stopped at the missing WireGuard tools check. The target run is pending.

Read the [acceptance record](../../docs/wireguard-network-acceptance.md). For the exercise, pick the test-service address and the outer UDP endpoint from your approved plan. On a split tunnel, compare the devices printed by `ip -4 route get ADDRESS` with the baseline. The first should use the tunnel and the second the underlay. The command asks the kernel to resolve one IPv4 route. OIDC is OpenID Connect, the identity layer used in the signed-token lab.

The hosted isolated matrix later passed all three modes. Its full-tunnel run measured 37 ms HTTP recovery after roaming and 33.5 Mbit/s TCP in each direction.
