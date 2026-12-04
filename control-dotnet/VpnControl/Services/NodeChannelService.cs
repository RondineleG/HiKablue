using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using VpnControl.Data;
using VpnControl.Proto;
using VpnControl.Security;

namespace VpnControl.Services;

/// <summary>
/// The gRPC half of the control loop (M3): one bidirectional
/// <c>NodeChannel</c> stream per authenticated node. Identity comes from
/// the mTLS client certificate's SPIFFE SAN — the register's node_id must
/// match it or the stream closes. Heartbeats refresh liveness; command
/// ACKs drive the outbox state machine (and the lease release on
/// RevokePeer confirmation).
/// </summary>
public sealed class NodeChannelService(
    ControlDbContext db,
    NodeStreamRegistry streams,
    NodeRegistry nodeRegistry,
    ILogger<NodeChannelService> logger,
    IConfiguration? configuration = null) : EdgeOrchestrator.EdgeOrchestratorBase
{
    private const int MaxNodes = 1024;

    public override async Task NodeChannel(
        IAsyncStreamReader<AgentMessage> requestStream,
        IServerStreamWriter<ControlCommand> responseStream,
        ServerCallContext context)
    {
        var certificate = context.GetHttpContext().Connection.ClientCertificate;
        if (!SpiffeCertificateValidator.TryGetNodeId(certificate, out var nodeId))
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated,
                "client certificate must carry a spiffe://lab.hikablue/node/<id> SAN"));
        }
        context.UserState["NodeId"] = nodeId;
        await NodeChannelCore(nodeId, requestStream, responseStream,
            context.CancellationToken);
    }

    /// The stream body, separated from the ServerCallContext plumbing so
    /// tests can drive it without gRPC test doubles.
    public async Task NodeChannelCore(string nodeId,
        IAsyncStreamReader<AgentMessage> requestStream,
        IServerStreamWriter<ControlCommand> responseStream,
        CancellationToken ct)
    {
        if (!await requestStream.MoveNext(ct) ||
            requestStream.Current.PayloadCase != AgentMessage.PayloadOneofCase.Register)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument,
                "first message on the stream must be NodeRegister"));
        }

        var register = requestStream.Current.Register;
        if (!string.Equals(register.NodeId, nodeId, StringComparison.Ordinal))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied,
                "register node_id does not match the certificate identity"));
        }

        var closed = new CancellationTokenSource();
        // Hide the previous stream before touching registration state, but do
        // not publish this stream yet. The dispatcher must not stamp commands
        // with a generation whose invalidation/reset transaction is still open.
        var prepared = streams.BeginAttach(nodeId, register.BackendInstanceId,
            responseStream, closed);
        var streamEpoch = prepared.StreamEpoch;
        ActiveStream? active = null;

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                ct, closed.Token);
            await OnRegisterAsync(nodeId, register, linked.Token, streamEpoch);
            if (!streams.Publish(nodeId, prepared))
            {
                throw new RpcException(new Status(StatusCode.Aborted,
                    "stream superseded by a newer registration"));
            }
            active = prepared;
            while (await requestStream.MoveNext(linked.Token))
            {
                await DispatchAsync(nodeId, active, requestStream.Current, linked.Token);
            }
        }
        finally
        {
            if (active is not null)
            {
                streams.Detach(nodeId, streamEpoch);
            }
            closed.Cancel();
            logger.LogInformation("node {NodeId} stream {Epoch} closed", nodeId, streamEpoch);
        }
    }

    /// Separated from the gRPC plumbing so tests can drive it without a
    /// stream. Returns the message the next switch arm should process.
    private Task DispatchAsync(string nodeId, ActiveStream active,
        AgentMessage message, CancellationToken ct) => message.PayloadCase switch
    {
        AgentMessage.PayloadOneofCase.Heartbeat =>
            OnHeartbeatAsync(nodeId, message.Heartbeat, ct),
        AgentMessage.PayloadOneofCase.CommandAck =>
            OnCommandAckAsync(nodeId, active, message.CommandAck, ct),
        _ => Task.CompletedTask // register mid-stream: ignore, per contract
    };

    /// <summary>
    /// Registers/updates the node row, feeds the in-memory eligibility
    /// registry and enqueues the initial SyncState so a fresh stream
    /// always converges to full desired state.
    /// </summary>
    public async Task OnRegisterAsync(string nodeId, NodeRegister register,
        CancellationToken ct, string? streamEpoch = null)
    {
        var wireGuard = register.Wireguard;
        var pools = configuration is null ? null : NodeAddressPools.Read(configuration);
        IPNetwork? configuredPool = null;
        if (pools is { Count: > 0 })
        {
            if (!pools.TryGetValue(nodeId, out var pool) ||
                (wireGuard is not null && !NodeAddressPools.MatchesInterface(pool, wireGuard.TunnelCidr)))
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition,
                    "node must register the interface address and prefix for its configured IPv4 pool"));
            }
            configuredPool = pool;
        }
        if (wireGuard is not null &&
            (!SessionProvisioning.IsWireGuardPublicKey(wireGuard.PublicKey) ||
             !IPEndPoint.TryParse(wireGuard.Endpoint, out var endpoint) ||
             endpoint.AddressFamily != AddressFamily.InterNetwork || endpoint.Port == 0 ||
             endpoint.Address.Equals(IPAddress.Any) || endpoint.Address.GetAddressBytes()[0] >= 224))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "invalid WireGuard registration"));
        }
        var now = DateTimeOffset.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Serialize registration with session creation on the same node-row
        // lock used by SessionService. The lock is held until commit, so a
        // concurrent create cannot slip between the backend-generation check,
        // old-generation command invalidation, and reset snapshot enqueue.
        var nodeRow = await db.Nodes
            .FromSql($"SELECT * FROM nodes WHERE node_id = {nodeId} FOR UPDATE")
            .FirstOrDefaultAsync(ct);
        if (nodeRow is not null && configuredPool is { } addressPool)
        {
            var leases = await db.IpLeases.AsNoTracking().Where(lease => lease.NodeId == nodeId)
                .Select(lease => lease.Address).ToListAsync(ct);
            if (leases.Any(lease => !addressPool.Contains(lease)))
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition,
                    "drain the node's existing leases before changing its IPv4 pool"));
            }
        }
        if (streamEpoch is not null && !streams.IsLatestPrepared(nodeId, streamEpoch))
        {
            throw new RpcException(new Status(StatusCode.Aborted,
                "stream superseded by a newer registration"));
        }

        var exists = nodeRow is not null;
        if (!exists)
        {
            var count = await db.Nodes.CountAsync(ct);
            if (count >= MaxNodes)
            {
                throw new RpcException(new Status(StatusCode.ResourceExhausted,
                    "node registry is at capacity"));
            }
        }

        var previousBackendInstanceId = nodeRow?.BackendInstanceId;
        if (nodeRow is not null &&
            (nodeRow.WireGuardPublicKey != wireGuard?.PublicKey || nodeRow.WireGuardEndpoint != wireGuard?.Endpoint))
        {
            var changedTransport = (nodeRow.WireGuardPublicKey is null) != (wireGuard is null);
            if (previousBackendInstanceId == register.BackendInstanceId ||
                (changedTransport && await db.Sessions.AnyAsync(s => s.NodeId == nodeId &&
                    (s.Status == SessionStatus.Pending || s.Status == SessionStatus.Active ||
                     s.Status == SessionStatus.Revoking), ct)))
            {
                throw new RpcException(new Status(StatusCode.FailedPrecondition,
                    "WireGuard configuration changes require a new backend and transport changes require no live sessions"));
            }
        }
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO nodes (node_id, backend_instance_id, registered_at, last_seen_at, engine_healthy, desired_revision,
                               wireguard_public_key, wireguard_endpoint)
            VALUES ({nodeId}, {register.BackendInstanceId}, {now}, {now}, {true}, 0,
                    {wireGuard?.PublicKey}, {wireGuard?.Endpoint})
            ON CONFLICT (node_id) DO UPDATE SET
                backend_instance_id = EXCLUDED.backend_instance_id,
                last_seen_at = EXCLUDED.last_seen_at,
                engine_healthy = EXCLUDED.engine_healthy,
                wireguard_public_key = EXCLUDED.wireguard_public_key,
                wireguard_endpoint = EXCLUDED.wireguard_endpoint
            """, ct);

        var backendRestarted = previousBackendInstanceId is not null &&
            !string.Equals(previousBackendInstanceId, register.BackendInstanceId, StringComparison.Ordinal);
        var restartedSessions = backendRestarted
            ? await db.Sessions
                .Where(s => s.NodeId == nodeId &&
                    (s.Status == SessionStatus.Pending || s.Status == SessionStatus.Active ||
                     s.Status == SessionStatus.Revoking))
                .ToListAsync(ct)
            : [];
        var restartedSessionIds = restartedSessions.Select(s => s.SessionId).ToArray();

        if (backendRestarted)
        {
            var rekeyableSessions = restartedSessions
                .Where(s => s.Status is SessionStatus.Pending or SessionStatus.Active)
                .ToArray();
            var usedIndexes = wireGuard is not null || rekeyableSessions.Length == 0
                ? new HashSet<uint>()
                : await SessionProvisioning.LoadUsedWireIndexesAsync(db, ct);
            var usedLabSessionIds = rekeyableSessions.Length == 0
                ? new HashSet<int>()
                : await SessionProvisioning.LoadUsedLabSessionIdsAsync(db, nodeId, ct);
            long nextKeyEpoch = 0;
            if (rekeyableSessions.Length > 0)
            {
                nextKeyEpoch = await db.Sessions
                    .Where(s => s.NodeId == nodeId)
                    .Select(s => (long?)s.KeyEpoch)
                    .MaxAsync(ct) ?? 0;
            }

            foreach (var session in rekeyableSessions)
            {
                if (session.ExpiresAt <= now)
                {
                    session.Status = SessionStatus.Revoking;
                    session.UpdatedAt = now;
                    continue;
                }

                session.LabSessionId =
                    SessionProvisioning.AllocateLabSessionId(usedLabSessionIds);
                nextKeyEpoch = checked(nextKeyEpoch + 1);
                session.KeyEpoch = nextKeyEpoch;
                if (session.Transport != SessionProvisioning.WireGuardTransport)
                {
                    (session.SenderIndex, session.PeerIndex) = SessionProvisioning.AllocateWireIndexes(usedIndexes);
                    (session.EgressKey, session.IngressKey) = SessionProvisioning.CreateDirectionalKeys();
                }
                session.Status = SessionStatus.Pending;
                session.FailureReason = null;
                session.UpdatedAt = now;
            }

            // Every pre-registration attempt belongs to the dead data-plane
            // generation. The node lock above prevents a concurrent session
            // creation from entering this set, so no fresh-session command is
            // discarded with it.
            await db.Outbox
                .Where(o => o.NodeId == nodeId && (o.Status == "sent" || o.Status == "pending"))
                .ExecuteUpdateAsync(o => o.SetProperty(r => r.Status, "failed")
                    .SetProperty(r => r.NextRetryAt, (DateTimeOffset?)null), ct);
        }
        else
        {
            // Same generation: sent rows from a dead stream are at-least-once
            // attempts and may be retried. This also requeues a pending reset
            // snapshot, but does not duplicate it.
            await db.Outbox
                .Where(o => o.NodeId == nodeId && o.Status == "sent" &&
                    (streamEpoch == null || o.StreamEpoch != streamEpoch))
                .ExecuteUpdateAsync(o => o.SetProperty(r => r.Status, "pending")
                    .SetProperty(r => r.NextRetryAt, now), ct);
        }

        var resetPending = await BackendResetState.HasPendingBackendResetAsync(db, nodeId, ct);
        if (backendRestarted || !resetPending)
        {
            var resetSessionIds = backendRestarted ? restartedSessionIds : null;
            await EnqueueSyncStateCoreAsync(nodeId, ct, resetSessionIds, resetSessionIds);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        nodeRegistry.Record(new Models.Heartbeat(nodeId, true));
    }

    public async Task OnHeartbeatAsync(string nodeId, NodeHeartbeat heartbeat,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var row = await db.Nodes.FirstOrDefaultAsync(n => n.NodeId == nodeId, ct);
        if (row is not null)
        {
            row.LastSeenAt = now;
            row.EngineHealthy = heartbeat.EngineHealthy;
            await db.SaveChangesAsync(ct);
        }
        nodeRegistry.Record(new Models.Heartbeat(nodeId, heartbeat.EngineHealthy,
            heartbeat.Metrics.ToDictionary(kv => kv.Key, kv => kv.Value)));
    }

    /// <summary>
    /// Outbox state machine for one ACK. ACKs are fenced to the stream
    /// and backend instance that the command was dispatched on — anything
    /// else is stale and ignored.
    /// </summary>
    public async Task OnCommandAckAsync(string nodeId, ActiveStream active,
        CommandAck ack, CancellationToken ct)
    {
        if (!string.Equals(ack.StreamEpoch, active.StreamEpoch, StringComparison.Ordinal) ||
            !string.Equals(ack.BackendInstanceId, active.BackendInstanceId, StringComparison.Ordinal))
        {
            logger.LogWarning("fenced ack for {CommandId} from node {NodeId}: stale stream/backend",
                ack.CommandId, nodeId);
            return;
        }
        if (!Guid.TryParse(ack.CommandId, out var commandId))
        {
            return;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Keep the node-before-outbox lock order used by registration and
        // session creation, so ACK side effects cannot race a backend reset.
        await db.Database.ExecuteSqlAsync(
            $"SELECT node_id FROM nodes WHERE node_id = {nodeId} FOR UPDATE", ct);
        // Lock the dispatch attempt before evaluating an ACK. This context
        // spans the stream, so read the database instead of tracked values.
        var rows = await db.Outbox.FromSql($"""
            SELECT * FROM outbox WHERE command_id = {commandId} AND node_id = {nodeId}
            FOR UPDATE
            """).AsNoTracking().ToListAsync(ct);
        var row = rows.SingleOrDefault();
        if (row is not { Status: "sent" } || active.Closed.IsCancellationRequested ||
            row.StreamEpoch != ack.StreamEpoch || row.BackendInstanceId != ack.BackendInstanceId)
        {
            return;
        }
        // Confirmation is revision-specific as well as command/stream/backend
        // specific. An APPLIED acknowledgement for an older or newer desired
        // revision must not release a lease or activate a session for this row.
        if (ack.Outcome == AckOutcome.Applied && ack.AppliedRevision != (ulong)row.Revision)
        {
            logger.LogWarning(
                "ignoring applied ack for {CommandId} from node {NodeId}: revision {AckRevision} != {CommandRevision}",
                ack.CommandId, nodeId, ack.AppliedRevision, row.Revision);
            return;
        }
        var tracked = db.Outbox.Local.FirstOrDefault(o => o.CommandId == commandId);
        if (tracked is not null)
        {
            db.Entry(tracked).State = EntityState.Detached;
        }
        db.Outbox.Attach(row);

        var now = DateTimeOffset.UtcNow;
        var fence = false;
        var resync = false;
        switch (ack.Outcome)
        {
            case AckOutcome.Applied:
                row.Status = "acked";
                row.AckedAt = now;
                await ApplySideEffectsAsync(row, ct);
                break;
            case AckOutcome.Rejected when ack.ErrorCode
                is AckErrorCode.AckErrorFencedStream or AckErrorCode.AckErrorFencedBackend:
                row.Status = "failed";
                ControlMetrics.CommandFailed();
                // Stop feeding this stream and push a full resync: the
                // agent proved it is not the instance we dispatched to.
                fence = resync = true;
                break;
            case AckOutcome.Rejected or AckOutcome.Error when row.Attempts > 1 &&
                ack.ErrorCode == AckErrorCode.AckErrorDeadlineExceeded:
                // The wire ACK does not identify the attempt. A deadline
                // rejection may refer to an older send on this stream.
                return;
            case AckOutcome.Rejected when ack.ErrorCode == AckErrorCode.AckErrorDeadlineExceeded &&
                BackendResetState.IsPendingResetPayload(row.Payload):
            case AckOutcome.Error when ack.ErrorCode == AckErrorCode.AckErrorDeadlineExceeded &&
                BackendResetState.IsPendingResetPayload(row.Payload):
                // A first-attempt deadline rejection proves this attempt was
                // not applied. A backend reset must not become terminal before
                // confirmation: retrying it keeps the node blocked instead of
                // reopening provisioning with old leases still intact.
                row.Status = "pending";
                row.NextRetryAt = now.AddMilliseconds(250);
                break;
            case AckOutcome.Rejected:
            case AckOutcome.Error when ack.ErrorCode
                is AckErrorCode.AckErrorDeadlineExceeded
                or AckErrorCode.AckErrorRevisionRegression
                or AckErrorCode.AckErrorInvalidPayload:
                row.Status = "failed";
                row.NextRetryAt = null;
                ControlMetrics.CommandFailed();
                if (ack.ErrorCode == AckErrorCode.AckErrorRevisionRegression)
                {
                    // A regressed command can never be retried in place —
                    // the desired state must converge through a snapshot
                    // instead, which re-delivers anything still pending.
                    resync = true;
                }
                break;
            default: // ERROR with a retryable cause → back to pending
                if (row.Attempts > 1)
                {
                    // Let the worker retry at the current deadline, rather
                    // than discarding a newer attempt on a delayed error.
                    return;
                }
                row.Status = "pending";
                row.NextRetryAt = now.AddMilliseconds(250);
                break;
        }
        if (resync)
        {
            await EnqueueSyncStateCoreAsync(nodeId, ct);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (fence)
        {
            active.Closed.Cancel();
        }
    }

    /// Confirmed-revoke side effect: the lease is only released once the
    /// backend ACKs the RevokePeer (spec §6 — the reservation outlives the
    /// node's availability).
    private async Task ApplySideEffectsAsync(OutboxRow row, CancellationToken ct)
    {
        switch (row.CommandType)
        {
            case "RevokePeer":
                var payload = JsonDocument.Parse(row.Payload).RootElement;
                if (payload.TryGetProperty("session_id", out var sid) &&
                    Guid.TryParse(sid.GetString(), out var sessionId))
                {
                    await db.Database.ExecuteSqlAsync(
                        $"DELETE FROM ip_leases WHERE session_id = {sessionId}", ct);
                    var session = await db.Sessions.FirstOrDefaultAsync(
                        s => s.SessionId == sessionId, ct);
                    if (session is not null)
                    {
                        var entry = db.Entry(session);
                        await entry.ReloadAsync(ct);
                        if (entry.State != EntityState.Detached)
                        {
                            session.Status = SessionStatus.Revoked;
                            session.UpdatedAt = DateTimeOffset.UtcNow;
                        }
                    }
                }
                break;
            case "ProvisionPeer":
                var prov = JsonDocument.Parse(row.Payload).RootElement;
                if (prov.TryGetProperty("peer", out var peer) &&
                    peer.TryGetProperty("session_id", out var psid) &&
                    Guid.TryParse(psid.GetString(), out var provSessionId))
                {
                    var session = await db.Sessions.FirstOrDefaultAsync(
                        s => s.SessionId == provSessionId, ct);
                    if (session is not null)
                    {
                        var entry = db.Entry(session);
                        await entry.ReloadAsync(ct);
                        if (entry.State != EntityState.Detached &&
                            session.Status == SessionStatus.Pending)
                        {
                            session.Status = SessionStatus.Active;
                            session.UpdatedAt = DateTimeOffset.UtcNow;
                        }
                    }
                }
                break;
            case "SyncState":
                var sync = JsonDocument.Parse(row.Payload).RootElement;
                if (!sync.TryGetProperty("backend_reset_session_ids", out var resetIds) ||
                    resetIds.ValueKind != JsonValueKind.Array)
                {
                    break;
                }
                var resetNode = await db.Nodes.FirstAsync(
                    n => n.NodeId == row.NodeId, ct);
                await db.Entry(resetNode).ReloadAsync(ct);
                foreach (var element in resetIds.EnumerateArray())
                {
                    if (!Guid.TryParse(element.GetString(), out var resetSessionId))
                    {
                        continue;
                    }
                    var resetSession = await db.Sessions.FirstOrDefaultAsync(
                        s => s.SessionId == resetSessionId, ct);
                    if (resetSession is null)
                    {
                        continue;
                    }
                    var resetSessionEntry = db.Entry(resetSession);
                    await resetSessionEntry.ReloadAsync(ct);
                    if (resetSessionEntry.State == EntityState.Detached)
                    {
                        continue;
                    }

                    var now = DateTimeOffset.UtcNow;
                    if (resetSession.Status == SessionStatus.Revoking ||
                        resetSession.ExpiresAt <= now)
                    {
                        await db.Database.ExecuteSqlAsync(
                            $"DELETE FROM ip_leases WHERE session_id = {resetSessionId}", ct);
                        resetSession.Status = SessionStatus.Revoked;
                        resetSession.UpdatedAt = now;
                    }
                    else if (resetSession.Status is SessionStatus.Pending or SessionStatus.Active)
                    {
                        resetSession.Status = SessionStatus.Pending;
                        resetSession.UpdatedAt = now;
                        resetNode.DesiredRevision = checked(resetNode.DesiredRevision + 1);
                        db.Outbox.Add(new OutboxRow
                        {
                            CommandId = Guid.NewGuid(),
                            NodeId = resetSession.NodeId,
                            CommandType = "ProvisionPeer",
                            Revision = resetNode.DesiredRevision,
                            CreatedAt = now,
                            Payload = SessionProvisioning.SerializeProvisionPayload(resetSession)
                        });
                    }
                }
                break;
        }
    }

    /// Full desired state for a node: every live session becomes a Peer,
    /// serialized deterministically into a PeerList and framed with
    /// count/length/sha256 (proto contract, spec §5 snapshot validation).
    public async Task EnqueueSyncStateAsync(string nodeId, CancellationToken ct,
        IReadOnlyCollection<Guid>? excludeSessionIds = null,
        IReadOnlyCollection<Guid>? backendResetSessionIds = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await EnqueueSyncStateCoreAsync(nodeId, ct, excludeSessionIds, backendResetSessionIds);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task EnqueueSyncStateCoreAsync(string nodeId, CancellationToken ct,
        IReadOnlyCollection<Guid>? excludeSessionIds = null,
        IReadOnlyCollection<Guid>? backendResetSessionIds = null)
    {
        // Serialize against provisioning: session creation locks this same
        // row FOR UPDATE, so the peer set and the bumped revision always
        // describe one consistent point in time.
        await db.Database.ExecuteSqlAsync(
            $"SELECT node_id FROM nodes WHERE node_id = {nodeId} FOR UPDATE", ct);

        // Revoking sessions are intentionally absent: the RevokePeer command
        // already enqueued is what removes them — including them here would
        // reinstall a peer that was just torn down (SEC review).
        var excluded = excludeSessionIds is null
            ? new HashSet<Guid>()
            : new HashSet<Guid>(excludeSessionIds);
        var peers = await db.Sessions
            .Where(s => s.NodeId == nodeId &&
                        (s.Status == SessionStatus.Pending ||
                         s.Status == SessionStatus.Active))
            .OrderBy(s => s.LabSessionId)
            .ToListAsync(ct);
        peers = peers.Where(s => !excluded.Contains(s.SessionId)).ToList();

        var list = new PeerList();
        foreach (var s in peers)
        {
            list.Peers.Add(new Peer
            {
                SessionId = s.SessionId.ToString(),
                LabSessionId = (uint)s.LabSessionId,
                VirtualIp = s.VirtualIp?.ToString() ?? "",
                ExpiresAt = Google.Protobuf.WellKnownTypes.Timestamp
                    .FromDateTimeOffset(s.ExpiresAt),
                KeyRef = s.PeerPublicKey ?? "",
                KeyEpoch = (ulong)s.KeyEpoch
            });
        }
        var peerBytes = list.ToByteArray();
        var snapshot = new PeerSnapshot
        {
            DeclaredPeerCount = (uint)list.Peers.Count,
            SerializedLength = (uint)peerBytes.Length,
            Sha256Digest = ByteString.CopyFrom(SHA256.HashData(peerBytes)),
            PeerList = ByteString.CopyFrom(peerBytes)
        };

        var node = await db.Nodes.FirstAsync(n => n.NodeId == nodeId, ct);
        // The row is locked but the tracked entity may be stale — refresh
        // so the revision stays monotonic per node.
        await db.Entry(node).ReloadAsync(ct);
        node.DesiredRevision += 1;
        var now = DateTimeOffset.UtcNow;
        db.Outbox.Add(new OutboxRow
        {
            CommandId = Guid.NewGuid(),
            NodeId = nodeId,
            CommandType = "SyncState",
            Revision = node.DesiredRevision,
            CreatedAt = now,
            Payload = JsonSerializer.Serialize(new
            {
                revision = snapshot.Revision = (ulong)node.DesiredRevision,
                declared_peer_count = snapshot.DeclaredPeerCount,
                serialized_length = snapshot.SerializedLength,
                sha256_digest = Convert.ToBase64String(snapshot.Sha256Digest.ToByteArray()),
                peer_list = Convert.ToBase64String(peerBytes),
                force = false,
                backend_reset_session_ids = backendResetSessionIds?
                    .Select(id => id.ToString()).ToArray()
            })
        });
    }
}
