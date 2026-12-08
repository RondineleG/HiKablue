using Microsoft.AspNetCore.Mvc;
using VpnControl.Endpoints.Base;
using VpnControl.Entities;
using VpnControl.Interfaces.Configuration;
using VpnControl.Models;
using VpnControl.Security;
using VpnControl.Services;
using VpnControl.UseCases.Nodes;

namespace VpnControl.Endpoints.V1.Nodes;

/// GET /v1/nodes — the administrative node list from the in-memory registry.
public sealed class GetNodesEndpoint : BaseEndPoint<Node>, IEndpointAsync
{
    private const int V1 = 1;
    private static readonly string Route = GetVersionedRoute(V1, "nodes");

    public Task RegisterAsync(WebApplication app)
    {
        ConfigureEndpoint(app.MapGet(Route, HandleAsync))
            .WithName("GetNodesV1")
            .WithSummary("List nodes")
            .WithDescription("Lists nodes in the heartbeat registry. Requires administrative read access.")
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status200OK);

        return Task.CompletedTask;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext http,
        [FromServices] IGetNodesUseCase useCase,
        [FromServices] IConfiguration configuration,
        [FromServices] ILoggerFactory loggerFactory)
    {
        if (await AdminAuth.ResolveAsync(http, configuration, AdminCapability.Read) is null)
        {
            await AdminAudit.DeniedAsync(http, "node_inventory", null, "authorization");
            return Results.Unauthorized();
        }
        return await HandleUseCase(useCase, new GetNodesRequest(),
            loggerFactory.CreateLogger<GetNodesEndpoint>(), http.RequestAborted);
    }
}
