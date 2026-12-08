using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using VpnControl.Data;
using VpnControl.Interfaces.Configuration;
using VpnControl.Models;
using VpnControl.Security;
using VpnControl.Services;

namespace VpnControl.Endpoints.V1.Admin;

public sealed class OperationsEndpoint : IEndpointAsync
{
    private const string DashboardEnabled = "VpnControl:OperationsDashboardEnabled";

    public Task RegisterAsync(WebApplication app)
    {
        if (!app.Configuration.GetValue<bool>(DashboardEnabled))
        {
            return Task.CompletedTask;
        }
        var webRoot = app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot");
        var directory = Path.Combine(webRoot, "operations");
        var authentication = DashboardAuthentication.Read(app.Configuration);
        var issuerOrigin = authentication is null ? "" : " " +
            new Uri(authentication.TokenEndpoint).GetLeftPart(UriPartial.Authority);
        app.MapGet("/operations", (HttpContext http) => Asset(http, directory, "index.html", "text/html", issuerOrigin));
        app.MapGet("/operations/config", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { authentication });
        });
        app.MapGet("/operations/dashboard.css", (HttpContext http) => Asset(http, directory, "dashboard.css", "text/css"));
        app.MapGet("/operations/dashboard.js", (HttpContext http) => Asset(http, directory, "dashboard.js", "text/javascript"));
        app.MapGet("/v1/admin/sessions", ListSessionsAsync);
        app.MapGet("/v1/admin/capabilities", CapabilitiesAsync);
        return Task.CompletedTask;
    }

    private static IResult Asset(HttpContext http, string directory, string file, string type, string issuerOrigin = "")
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'" + issuerOrigin +
            "; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
        return Results.File(Path.Combine(directory, file), type + "; charset=utf-8");
    }

    private static async Task<IResult> CapabilitiesAsync(HttpContext http, IConfiguration config)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (config[AdminAuth.Prefix + "Mode"] != "Oidc" ||
            !http.Request.Headers.ContainsKey(HeaderNames.Authorization))
        {
            return Results.Unauthorized();
        }

        var read = await AdminAuth.ResolveAsync(http, config, AdminCapability.Read) is not null;
        var revoke = await AdminAuth.ResolveAsync(http, config, AdminCapability.Revoke,
            oidcMutationAudited: true) is not null;
        var approveSnapshot = await AdminAuth.ResolveAsync(http, config, AdminCapability.ApproveSnapshot,
            oidcMutationAudited: true) is not null;
        if (!read && !revoke && !approveSnapshot)
        {
            await AdminAudit.DeniedAsync(http, "dashboard_access", null, "authorization");
            return Results.Unauthorized();
        }
        return Results.Ok(new { read, revoke, approveSnapshot });
    }

    private static async Task<IResult> ListSessionsAsync(
        HttpContext http, IConfiguration configuration, ControlDbContext db, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await AdminAuth.ResolveAsync(http, configuration, AdminCapability.Read) is null)
        {
            await AdminAudit.DeniedAsync(http, "session_inventory", null, "authorization");
            return Results.Unauthorized();
        }
        var rows = await db.Sessions.AsNoTracking()
            .Where(session => session.Status == SessionStatus.Pending || session.Status == SessionStatus.Active ||
                session.Status == SessionStatus.Revoking)
            .OrderByDescending(session => session.CreatedAt)
            .ThenBy(session => session.SessionId)
            .Select(session => new
            {
                session.SessionId, session.NodeId, session.Status, session.VirtualIp, session.Transport, session.ExpiresAt
            })
            .Take(101)
            .ToListAsync(ct);
        return Results.Ok(new
        {
            truncated = rows.Count > 100,
            sessions = rows.Take(100).Select(row => new
            {
                row.SessionId, row.NodeId, status = row.Status.ToString().ToLowerInvariant(),
                virtualIp = row.VirtualIp?.ToString(), row.Transport, row.ExpiresAt
            })
        });
    }
}
