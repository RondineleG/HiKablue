# proto — gRPC contracts

`edge_orchestrator.proto` is the Go agent ↔ C# control plane contract
(spec §5): one authenticated `NodeChannel` stream per node, `AgentMessage`
up (`NodeRegister`, `NodeHeartbeat`, `CommandAck`), `ControlCommand` down
(`ProvisionPeer`, `RevokePeer`, `SyncState`).

Conventions:
- Removed fields are **reserved**, never reused — add `reserved <n>;` when
  deleting a field.
- Every `ControlCommand` carries the command ID, node ID, stream epoch,
  backend instance ID, desired revision and deadline. An ACK reports the
  command ID, stream epoch, agent's current backend instance ID and
  applied revision.
- Snapshots carry the peers as a serialized `PeerList` in `peer_list`,
  and the framing (`declared_peer_count`, `serialized_length`,
  `sha256_digest`) describes those exact bytes — the agent validates
  framing on the received bytes, then decodes. Key material travels only
  in `ProvisionPeer.key_material`, never in a snapshot.

## Regenerate bindings

The C# server bindings are generated at build time by `Grpc.Tools` in
`control-dotnet/VpnControl/VpnControl.csproj`. Build from the repository root
with:

```bash
dotnet build control-dotnet/VpnControl/VpnControl.csproj
```

The Go bindings are checked in under `agent-go/gen/edge/v1/`. The committed
headers record `protoc` 3.12.4 and the generator versions below. With the
repository's Go toolchain and `protoc` on `PATH`, run from the repository root:

```sh
go install google.golang.org/protobuf/cmd/protoc-gen-go@v1.28.1
go install google.golang.org/grpc/cmd/protoc-gen-go-grpc@v1.2.0
export PATH="$(go env GOPATH)/bin:$PATH"
make -C agent-go proto
```

## Lab mTLS identities

`tests/lab/gen-lab-pki.sh` creates the lab CA and per-node certificates
(P-256 ECDSA, unencrypted keys — lab only):

```sh
tests/lab/gen-lab-pki.sh init  tests/lab/pki
tests/lab/gen-lab-pki.sh issue tests/lab/pki node-a
```

Each node cert carries its identity in the CN and in a
`spiffe://lab.hikablue/node/<node-id>` SAN URI; the control plane binds
that identity to the registered node and rejects mismatched `node_id`s.
Rotation: re-run `issue` for the same node-id and restart the agent.
Keys never leave the output dir; add it to `.gitignore` — it already is
(`tests/lab/pki/`).
