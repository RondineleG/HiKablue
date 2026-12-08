using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using VpnControl.Data;
using VpnControl.Interfaces.Configuration;
using VpnControl.Security;
using VpnControl.Services;

namespace VpnControl.Endpoints.V1.Nodes;

public sealed class SnapshotOverrideEndpoint : IEndpointAsync
{
    private const string Route = "/v1/nodes/{nodeId}/snapshots/{commandId:guid}";

    public Task RegisterAsync(WebApplication app)
    {
        app.MapGet(Route, InspectAsync).WithName("InspectNodeSnapshotV1");
        app.MapPost(Route + "/authorize", AuthorizeAsync).WithName("AuthorizeNodeSnapshotV1");
        return Task.CompletedTask;
    }

    private static async Task<IResult> InspectAsync(HttpContext http, string nodeId, Guid commandId,
        ControlDbContext db, IConfiguration configuration, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await AdminAuth.ResolveAsync(http, configuration, AdminCapability.Read) is null)
        {
            await AdminAudit.DeniedAsync(http, "snapshot_read", commandId, "authorization");
            return Results.Unauthorized();
        }

        var row = await db.Outbox.AsNoTracking().SingleOrDefaultAsync(
            item => item.NodeId == nodeId && item.CommandId == commandId && item.CommandType == "SyncState", ct);
        if (row is null)
        {
            return Results.NotFound();
        }

        using var payload = JsonDocument.Parse(row.Payload);
        var snapshot = ValidateSnapshot(payload.RootElement, row.Revision);
        if (snapshot is null)
        {
            return Results.Conflict();
        }
        return Results.Ok(new
        {
            row.NodeId, row.CommandId, row.BackendInstanceId, row.Revision, row.Status,
            Sha256 = Convert.ToHexString(snapshot.Digest),
            Peers = snapshot.Peers.Peers.Select(peer => new
            {
                peer.SessionId, peer.LabSessionId, peer.VirtualIp, peer.KeyEpoch
            }),
            Authorized = payload.RootElement.TryGetProperty(SnapshotAuthorization.PropertyName, out _)
        });
    }

    private static async Task<IResult> AuthorizeAsync(HttpContext http, string nodeId, Guid commandId,
        SnapshotOverrideRequest request, ControlDbContext db, NodeStreamRegistry streams,
        IConfiguration configuration, ILogger<SnapshotOverrideEndpoint> logger, CancellationToken ct)
    {
        var actor = await AdminAuth.ResolveAsync(http, configuration, AdminCapability.ApproveSnapshot,
            oidcMutationAudited: true);
        if (actor is null)
        {
            await AdminAudit.DeniedAsync(http, "snapshot_approve", commandId, "authorization");
            return Results.Unauthorized();
        }

        var audit = new AdminAuditContext(actor, AdminAudit.CorrelationId());
        IResult result;
        try
        {
            result = await ApproveBoundAsync(nodeId, commandId, request, db, streams, audit, logger, ct);
        }
        catch (DbUpdateException)
        {
            logger.LogWarning("Could not commit snapshot approval and its administrative audit event");
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        if (result is IStatusCodeHttpResult { StatusCode: not StatusCodes.Status202Accepted })
        {
            await AdminAudit.DeniedAsync(http, "snapshot_approve", commandId, "binding_rejected", actor);
        }
        return result;
    }

    private static async Task<IResult> ApproveBoundAsync(string nodeId, Guid commandId,
        SnapshotOverrideRequest request, ControlDbContext db, NodeStreamRegistry streams, AdminAuditContext audit,
        ILogger<SnapshotOverrideEndpoint> logger, CancellationToken ct)
    {
        var reason = request.Reason?.Trim();
        if (string.IsNullOrWhiteSpace(request.BackendInstanceId) || request.Revision <= 0 ||
            request.Sha256 is not { Length: 64 } || !request.Sha256.All(Uri.IsHexDigit) ||
            string.IsNullOrEmpty(reason) || reason.Length > 256 || reason.Any(char.IsControl))
        {
            return Results.BadRequest();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT node_id FROM nodes WHERE node_id = {nodeId} FOR UPDATE", ct);
        var rows = await db.Outbox.FromSql($"""
            SELECT * FROM outbox WHERE command_id = {commandId} AND node_id = {nodeId}
            AND command_type = 'SyncState' FOR UPDATE
            """).ToListAsync(ct);
        var row = rows.SingleOrDefault();
        if (row is null)
        {
            return Results.NotFound();
        }

        if (row.Status is not ("pending" or "sent") || row.Revision != request.Revision ||
            !string.Equals(row.BackendInstanceId, request.BackendInstanceId, StringComparison.Ordinal) ||
            !streams.TryGet(nodeId, out var stream) || stream.Closed.IsCancellationRequested ||
            !string.Equals(stream.BackendInstanceId, row.BackendInstanceId, StringComparison.Ordinal))
        {
            return Results.Conflict();
        }

        using var payload = JsonDocument.Parse(row.Payload);
        var snapshot = ValidateSnapshot(payload.RootElement, row.Revision);
        var digest = Convert.FromHexString(request.Sha256);
        if (snapshot is null || !snapshot.Digest.AsSpan().SequenceEqual(digest) ||
            payload.RootElement.TryGetProperty(SnapshotAuthorization.PropertyName, out _))
        {
            return Results.Conflict();
        }

        var editedPayload = JsonNode.Parse(row.Payload)!.AsObject();
        var binding = new SnapshotAuthorization(nodeId, request.BackendInstanceId, row.Revision,
            Convert.ToHexString(digest), audit.Actor.Subject, "operator_confirmation", DateTimeOffset.UtcNow, audit.Actor.Issuer);
        editedPayload[SnapshotAuthorization.PropertyName] = JsonSerializer.SerializeToNode(binding);
        AdminAudit.Add(db, audit, "snapshot_approve", commandId, "committed", "confirmed_binding", binding);
        row.Payload = editedPayload.ToJsonString();
        if (row.Status == "pending")
        {
            row.NextRetryAt = null;
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        logger.LogInformation(
            "Authorized snapshot override for node {NodeId} backend {BackendInstanceId} revision {Revision} command {CommandId}",
            nodeId, row.BackendInstanceId, row.Revision, commandId);
        return Results.Accepted();
    }

    private sealed record VerifiedSnapshot(byte[] Digest, Proto.PeerList Peers);

    private static VerifiedSnapshot? ValidateSnapshot(JsonElement payload, long revision)
    {
        try
        {
            var bytes = payload.GetProperty("peer_list").GetBytesFromBase64();
            var digest = payload.GetProperty("sha256_digest").GetBytesFromBase64();
            if (payload.GetProperty("revision").GetInt64() != revision ||
                payload.GetProperty("serialized_length").GetInt64() != bytes.Length ||
                !SHA256.HashData(bytes).AsSpan().SequenceEqual(digest))
            {
                return null;
            }
            var peers = Proto.PeerList.Parser.ParseFrom(bytes);
            return peers.Peers.Count == payload.GetProperty("declared_peer_count").GetInt64()
                ? new(digest, peers) : null;
        }
        catch (Exception error) when (error is InvalidProtocolBufferException or FormatException
            or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    public sealed record SnapshotOverrideRequest(string? BackendInstanceId, long Revision, string? Sha256, string? Reason);
}
