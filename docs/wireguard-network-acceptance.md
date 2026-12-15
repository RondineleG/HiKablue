# WireGuard target-network acceptance record

Start with the [Debian 13 isolated lab](../tests/lab/session-e2e.md#prerequisites).
Run each baseline from the tested revision before moving to the target
networks. Preserve evidence from each mode separately.

```bash
bash tests/lab/session-e2e.sh --wireguard
bash tests/lab/session-e2e.sh --wireguard-full
bash tests/lab/session-e2e.sh --wireguard-oidc
```

## Scope to approve before testing

| Item | Value to record |
| --- | --- |
| Authorization | Network owner, approval reference, start and stop times, incident contact |
| Test hosts | Debian 13 node, two independent clients on approved underlays, test service, resolver, issuer, control and WireGuard endpoints |
| Address plan | Allowed test CIDRs, disjoint pools, routes and bypass destinations, egress interfaces, effective MTU |
| Fault injection | Host and interface approved for service restart, underlay change and scoped packet loss; restoration steps |
| Performance | Minimum TCP receiver rate each way, maximum probe latency and recovery time, packet-loss budget, soak length and sampling interval |
| Rollback | Prior package and configuration, who initiates rollback, maximum time allowed to restore baseline |

Start from an approved test account, synthetic payloads, and a service
reachable only on the approved test paths. Capture the release SHA, kernel,
test date and role of each host. Agree the thresholds before the test window.

## Checks and evidence

Record an outcome, timestamp, anonymized host label, and sanitized
observation for every row. Mark blocked and skipped rows explicitly.

| Check | Observation to record |
| --- | --- |
| Split profile | Client IPv4 route lookup for the test service uses WireGuard. Lookups for control and UDP endpoints and an unrelated approved test address use their original paths. |
| Full profile | Lookup for an approved egress address uses the tunnel. Control and transport retain their exceptions. The resolver uses the intended tunnel link and a known test name returns the expected answer. Direct DNS and IPv6 probes to approved bypass fixtures are blocked. |
| Egress NAT and peer isolation | Test service records the expected node source. Each client reaches the service. Both client-to-client directions are blocked. |
| MTU and TCP MSS | In both directions record the TCP receiver rate and complete a transfer larger than one segment. Record the largest working UDP payload and the application's response above the configured IPv4 packet limit. Compare with the approved MTU and interface counters. |
| Latency and soak | Send periodic application probes from both clients to the test service. Record number of samples, failed probes, median and 95th-percentile successful latency, and longest outage. Compare each result with its agreed threshold. |
| Roaming and recovery | Move one client to its second approved underlay. Record time from the move to the first successful tunneled probe and whether its session and leased address survived. Repeat for the approved node/agent restart and packet-loss cases. |
| Revocation | After revoking one session, compare peer removal acknowledgment, lease release and failed probe times. Verify uninterrupted access from the other client. |
| Cleanup and rollback | After abrupt exit/recovery and a normal stop, compare route tables, resolver links and scoped firewall objects with their baselines. Verify unrelated objects still exist and the prior release passes its readiness and application probes. |

Use `ip -4 route get ADDRESS` to resolve the selected device and
`resolvectl status INTERFACE` for the tunnel resolver. Compare per-host
`ip -4 rule show` and `ip -4 route show table all` before and after. Inspect
the deployment's owned nftables objects and aggregate counters locally. Keep
raw commands and outputs in the authorized evidence store. Publish only
redacted observations, units and counts. Exclude credentials, live network
identifiers, packet contents and account information.

Stop the test if routing or DNS reaches an unapproved destination, unrelated
state changes, the safety window closes, or rollback readiness is lost.
Stop traffic generators, stop the test client units, and restore their prior
release and configuration. Use the node's reviewed rollback procedure for
node changes. Verify the route, resolver and firewall baseline before
handing the network back. Preserve the failed case and its elapsed
recovery time in the evidence record.

## Current verification

The three baseline entry points returned the wireguard-tools prerequisite
error on the Codex Debian 13 executor. An interface creation probe in a fresh
unshared network namespace also returned `Unknown device type` for WireGuard.
The subsequent [hosted Ubuntu 24.04 namespace matrix](https://github.com/RondineleG/HiKablue/actions/runs/48062624302)
passed split, full, and OIDC renewal for synthetic traffic. The full
mode observed routing exceptions, scoped NAT, tunnel DNS, IPv6 blocking,
peer isolation, MTU/MSS behavior, revocation, and cleanup. It measured
37 ms to restore HTTP after roaming and TCP receiver rates of 33.5 Mbit/s
in each direction. The figures are lab measurements. Target host details,
network scope, thresholds and soak remain pending.

### Bounded sample window in network namespaces

In the isolated split and full scenarios, each of the two network namespaces
runs [the sampler](../tests/lab/http-samples.py) against the synthetic
service at 10.80.1.100. Each client makes 30 fresh HTTP requests with
one second between attempts. The check fails on any timeout, unexpected
status or incorrect body. Latencies include connection establishment
and use only successful samples. The 95th percentile uses nearest rank.
The outage estimate starts at the first failed attempt and ends at the
next success or the last observation. Shorter interruptions may occur
between probes. This brief exercise provides a repeatable baseline.
The external network matrix and its longer agreed soak remain separate.
