using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using VpnControl.Endpoints.Base;
using VpnControl.Entities;
using VpnControl.Interfaces.Configuration;
using VpnControl.Models;
using VpnControl.Security;
using VpnControl.Services;
using VpnControl.UseCases.Sessions;

namespace VpnControl.Endpoints.V1.Sessions;

/// /v1/sessions — create (POST, Idempotency-Key), read (GET/{id}), revoke
/// (DELETE/{id}). Lab identity: X-Subject names the owner; the one-time
/// X-Session-Token capability returned by POST authorizes owner access.
/// Administrative access is scoped to the requested operation.
/// Every response carries Cache-Control: no-store (session material).
public sealed class SessionsEndpoint : BaseEndPoint<Node>, IEndpointAsync
{
    private const int V1 = 1;
    private const string SessionTokenHeader = "X-Session-Token";
    private const string IdempotencyHeader = "Idempotency-Key";
    private static readonly string Route = GetVersionedRoute(V1, "sessions");
    private static readonly string RouteById = GetVersionedRoute(V1, "sessions/{id:guid}");

    public Task RegisterAsync(WebApplication app)
    {
        app.MapPost(Route, CreateAsync)
            .WithName("CreateSessionV1")
            .WithSummary("Create a VPN session")
            .Produces(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status422UnprocessableEntity)
            .Produces(StatusCodes.Status429TooManyRequests)
            .Produces(StatusCodes.Status503ServiceUnavailable);
        app.MapGet(RouteById, GetAsync)
            .WithName("GetSessionV1")
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status503ServiceUnavailable);
        app.MapDelete(RouteById, DeleteAsync)
            .WithName("RevokeSessionV1")
            .Produces(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound);
        return Task.CompletedTask;
    }

    private static async Task<IResult> CreateAsync(
        HttpContext http,
        [FromBody] CreateSessionRequest? body,
        [FromServices] ICreateSessionUseCase useCase,
        [FromServices] IConfiguration configuration,
        [FromServices] ILoggerFactory loggerFactory)
    {
        http.Response.Headers.CacheControl = "no-store";
        var caller = await SessionIdentity.ResolveAsync(http, configuration);
        if (caller is null)
        {
            return Unauthorized();
        }
        var request = body ?? new CreateSessionRequest();
        var idempotencyHeader = http.Request.Headers[IdempotencyHeader];
        var key = idempotencyHeader.ToString();
        if (caller.Automation is { } grant)
        {
            if (!grant.Allows(request))
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Session outside the service grant");
            if (idempotencyHeader.Count != 1 || string.IsNullOrWhiteSpace(key) || key.Length > 256)
                return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "Idempotency-Key is required");
            key = SessionAutomationGrant.GetIdempotencyKey(caller.Subject, key);
        }
        var command = new CreateSessionCommand(request, caller.Subject, key.Length > 0 ? key : null);
        return await HandleUseCaseAsync(useCase, command,
            result => Results.Accepted(uri: result.Data?.StatusUrl,
                value: CreateApiResponse(result, StatusCodes.Status202Accepted, includeData: true)),
            "Session creation failed",
            loggerFactory.CreateLogger<SessionsEndpoint>(), http.RequestAborted);
    }

    private static async Task<IResult> GetAsync(
        HttpContext http,
        [FromRoute] Guid id,
        [FromServices] IGetSessionUseCase useCase,
        [FromServices] IConfiguration configuration,
        [FromServices] ILoggerFactory loggerFactory)
    {
        http.Response.Headers.CacheControl = "no-store";
        var sessionToken = http.Request.Headers[SessionTokenHeader].ToString();
        var admin = await AdminAuth.ResolveAsync(http, configuration, AdminCapability.Read) is not null;
        var caller = admin ? null : await SessionIdentity.ResolveAsync(http, configuration);
        if (!admin && (caller is null || string.IsNullOrWhiteSpace(sessionToken)))
        {
            return Unauthorized();
        }
        return await HandleUseCase(useCase, new GetSessionQuery(id, caller?.Subject ?? "", admin, sessionToken),
            loggerFactory.CreateLogger<SessionsEndpoint>(), http.RequestAborted);
    }

    private static async Task<IResult> DeleteAsync(
        HttpContext http,
        [FromRoute] Guid id,
        [FromServices] IRevokeSessionUseCase useCase,
        [FromServices] IConfiguration configuration,
        [FromServices] ILoggerFactory loggerFactory)
    {
        http.Response.Headers.CacheControl = "no-store";
        var sessionToken = http.Request.Headers[SessionTokenHeader].ToString();
        var actor = await AdminAuth.ResolveAsync(http, configuration, AdminCapability.Revoke, oidcMutationAudited: true);
        var admin = actor is not null;
        var caller = admin ? null : await SessionIdentity.ResolveAsync(http, configuration);
        if (!admin && (caller is null || string.IsNullOrWhiteSpace(sessionToken)))
        {
            await AdminAudit.DeniedAsync(http, "session_revoke", id, "authorization");
            return Unauthorized();
        }
        var audit = actor is null ? null : new AdminAuditContext(actor, AdminAudit.CorrelationId());
        var result = await HandleUseCaseAsync(useCase, new GetSessionQuery(id, caller?.Subject ?? "", admin, sessionToken, audit),
            result => Results.Accepted(uri: result.Data?.StatusUrl,
                value: CreateApiResponse(result, StatusCodes.Status202Accepted, includeData: true)),
            "Session revocation failed",
            loggerFactory.CreateLogger<SessionsEndpoint>(), http.RequestAborted);
        if (actor is not null && result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status404NotFound })
        {
            await AdminAudit.DeniedAsync(http, "session_revoke", id, "target_not_found", actor);
        }
        return result;
    }

    private static IResult Unauthorized() => Results.Json(new ApiResponse<object>
    {
        Success = false,
        StatusCode = StatusCodes.Status401Unauthorized,
        Message = "Unauthorized",
        Timestamp = DateTimeOffset.UtcNow,
        CorrelationId = Activity.Current?.Id
    }, statusCode: StatusCodes.Status401Unauthorized);
}
