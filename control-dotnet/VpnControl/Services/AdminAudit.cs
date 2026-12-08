using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using VpnControl.Data;
using VpnControl.Security;

namespace VpnControl.Services;

public sealed record AdminAuditContext(AdminActor Actor, Guid CorrelationId);

internal static class AdminAudit
{
    internal static Guid CorrelationId() =>
        Activity.Current is { } activity && activity.TraceId != default
            ? Guid.ParseExact(activity.TraceId.ToHexString(), "N")
            : Guid.NewGuid();

    internal static void Add(ControlDbContext db, AdminAuditContext audit, string operation,
        Guid target, string outcome, string reason, SnapshotAuthorization? snapshot = null)
    {
        db.AdminAudit.Add(new AdminAuditRow
        {
            Id = Guid.NewGuid(), OccurredAt = DateTimeOffset.UtcNow, CorrelationId = audit.CorrelationId,
            Issuer = audit.Actor.Issuer, Subject = audit.Actor.Subject, Role = audit.Actor.Role,
            Operation = operation, TargetId = target, Outcome = outcome, Reason = reason,
            NodeId = snapshot?.NodeId, BackendId = snapshot?.BackendInstanceId,
            SnapshotRevision = snapshot?.Revision, SnapshotDigest = snapshot?.Sha256
        });
    }

    internal static async Task DeniedAsync(HttpContext http, string operation, Guid? target,
        string reason, AdminActor? actor = null)
    {
        var services = http.RequestServices;
        var config = services.GetRequiredService<IConfiguration>();
        if (string.IsNullOrEmpty(config["VpnControl:ConnectionString"]))
        {
            return;
        }
        actor ??= await AdminAuth.VerifiedIdentityAsync(http, config);
        var db = services.GetRequiredService<ControlDbContext>();
        var row = new AdminAuditRow
        {
            Id = Guid.NewGuid(), OccurredAt = DateTimeOffset.UtcNow, CorrelationId = CorrelationId(),
            Issuer = actor?.Issuer, Subject = actor?.Subject, Role = actor?.Role,
            Operation = operation, TargetId = target, Outcome = "denied", Reason = reason
        };
        db.AdminAudit.Add(row);
        try
        {
            await db.SaveChangesAsync(http.RequestAborted);
        }
        catch (Exception exception) when (exception is DbUpdateException or NpgsqlException)
        {
            db.Entry(row).State = EntityState.Detached;
            services.GetRequiredService<ILoggerFactory>().CreateLogger("AdminAudit")
                .LogWarning("Could not persist a denied administrative request");
        }
    }
}
