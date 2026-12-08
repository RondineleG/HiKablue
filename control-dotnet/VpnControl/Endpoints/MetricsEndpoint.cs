using System.Text;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using VpnControl.Data;
using VpnControl.Interfaces.Configuration;
using VpnControl.Security;
using VpnControl.Services;

namespace VpnControl.Endpoints;

public sealed class MetricsEndpoint : IEndpointAsync
{
    private static readonly string[] TunnelFields = ["rx_bytes", "tx_bytes", "peers"];
    private static readonly SessionStatus[] LiveStatuses =
        [SessionStatus.Pending, SessionStatus.Active, SessionStatus.Revoking];
    private static readonly TimeSpan Freshness = TimeSpan.FromSeconds(30);

    public Task RegisterAsync(WebApplication app)
    {
        if (!app.Configuration.GetValue<bool>("VpnControl:Metrics:Enabled"))
        {
            return Task.CompletedTask;
        }

        var tokenFile = app.Configuration["VpnControl:Metrics:TokenFile"];
        var secret = string.IsNullOrEmpty(tokenFile) ? app.Configuration["VpnControl:Metrics:Token"]
            : File.ReadAllText(tokenFile).TrimEnd('\r', '\n');
        if (string.IsNullOrWhiteSpace(secret) || Encoding.UTF8.GetByteCount(secret) < 32 ||
            secret.Any(char.IsWhiteSpace))
        {
            throw new InvalidOperationException("Metrics requires a dedicated bearer credential of at least 32 bytes.");
        }

        var telemetry = new HttpMetrics();
        app.Use(telemetry.ObserveAsync);
        app.MapGet("/metrics", (HttpContext context, NodeRegistry registry, ControlDbContext db) =>
            ScrapeAsync(context, registry, db, secret, telemetry));
        return Task.CompletedTask;
    }

    private static async Task<IResult> ScrapeAsync(HttpContext context, NodeRegistry registry, ControlDbContext db,
        string secret, HttpMetrics telemetry)
    {
        context.Response.Headers.CacheControl = "no-store";
        var header = context.Request.Headers["X-Hikablue-Metrics-Token"];
        if (header.Count != 1 || !HeartbeatAuth.Matches(header[0], secret))
        {
            return Results.Unauthorized();
        }

        var body = new StringBuilder();
        telemetry.AppendTo(body);
        var metrics = ControlMetrics.Snapshot();
        Sample(body, "hikablue_outbox_dispatched_total", "counter", metrics.DispatchedCommands);
        Sample(body, "hikablue_outbox_failures_total", "counter", metrics.FailedCommands);
        Sample(body, "hikablue_leases_reaped_total", "counter", metrics.ReapedLeases);

        var cutoff = DateTimeOffset.UtcNow - Freshness;
        var known = registry.List();
        var recent = known.Where(node => node.LastSeen >= cutoff).ToArray();
        var healthy = recent.Where(node => node.EngineHealthy).ToArray();
        Sample(body, "hikablue_nodes_recent", "gauge", recent.Length);
        Sample(body, "hikablue_nodes_healthy", "gauge", healthy.Length);
        Sample(body, "hikablue_nodes_stale", "gauge", known.Count - recent.Length);
        foreach (var key in TunnelFields)
        {
            var reported = healthy.Where(node => node.Metrics?.GetValueOrDefault(key, -1) >= 0).ToArray();
            if (reported.Length > 0)
            {
                Sample(body, "hikablue_tunnel_" + key, "gauge", reported.Sum(node => (decimal)node.Metrics![key]));
            }
        }

        await AppendDatabaseAsync(body, db, context.RequestAborted);
        return Results.Text(body.ToString(), "text/plain; version=0.0.4; charset=utf-8");
    }

    private static async Task AppendDatabaseAsync(StringBuilder body, ControlDbContext db, CancellationToken request)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(request);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        Dictionary<SessionStatus, long> sessions;
        long pending;
        try
        {
            sessions = await db.Sessions.Where(row => LiveStatuses.Contains(row.Status))
                .GroupBy(row => row.Status)
                .Select(group => new { Status = group.Key, Count = group.LongCount() })
                .ToDictionaryAsync(item => item.Status, item => item.Count, timeout.Token);
            pending = await db.Outbox.LongCountAsync(row => row.Status == "pending" || row.Status == "sent",
                timeout.Token);
        }
        catch (Exception error) when (error is NpgsqlException or InvalidOperationException { InnerException: NpgsqlException } ||
                                     error is OperationCanceledException && !request.IsCancellationRequested)
        {
            Sample(body, "hikablue_database_up", "gauge", 0);
            return;
        }

        Sample(body, "hikablue_database_up", "gauge", 1);
        Sample(body, "hikablue_outbox_waiting", "gauge", pending);
        body.AppendLine("# TYPE hikablue_sessions gauge");
        foreach (var status in LiveStatuses)
        {
            body.AppendLine(FormattableString.Invariant(
                $"hikablue_sessions{{status=\"{status.ToString().ToLowerInvariant()}\"}} {sessions.GetValueOrDefault(status)}"));
        }
    }

    private static void Sample(StringBuilder body, string name, string type, decimal value)
    {
        body.AppendLine($"# TYPE {name} {type}");
        body.AppendLine(FormattableString.Invariant($"{name} {value}"));
    }
}
