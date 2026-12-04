using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Grpc.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using VpnControl.Data;
using VpnControl.Models;
using VpnControl.Proto;
using VpnControl.Services;
using VpnControl.Workers;
using Xunit;

namespace VpnControl.Tests;

/// HTTP contract for /v1/sessions + health: 202 + Cache-Control no-store,
/// 401 without subject, 404 for a non-owner, health probes against a real
/// PostgreSQL (Testcontainers).
public sealed class SessionHttpTests : IAsyncLifetime
{
    private const string AdminToken = "admin-token";
    private readonly PostgreSqlContainer _pg =
        new PostgreSqlBuilder("postgres:16-alpine").Build();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _pg.StartAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration(configuration =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["VpnControl:HeartbeatToken"] = "tok",
                    ["VpnControl:AdminToken"] = AdminToken,
                    ["VpnControl:IpPoolCidr"] = "10.77.0.0/24",
                    ["VpnControl:SessionTokenSecret"] = "0123456789abcdef0123456789abcdef",
                    ["VpnControl:ConnectionString"] = _pg.GetConnectionString()
                })));
        _client = _factory.CreateClient();
        // Register a healthy node in the app's singleton registry.
        _factory.Services.GetRequiredService<NodeRegistry>()
            .Record(new Heartbeat("edge-1", true, null));
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        await _pg.DisposeAsync();
    }

    private HttpRequestMessage Req(HttpMethod method, string url, string? subject = "alice",
        object? body = null, string? idempotencyKey = null, bool admin = false,
        string? sessionToken = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (subject is not null)
        {
            request.Headers.Add("X-Subject", subject);
        }
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }
        if (admin)
        {
            request.Headers.Add("X-Admin-Token", AdminToken);
        }
        if (sessionToken is not null)
        {
            request.Headers.Add("X-Session-Token", sessionToken);
        }
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        return request;
    }

    private sealed class SnapshotWriter : IServerStreamWriter<ControlCommand>
    {
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(ControlCommand message) => Task.CompletedTask;
    }

    [Fact]
    public async Task SnapshotOverrideRequiresAdminAndBindsThePersistedAuthorization()
    {
        const string nodeId = "edge-override";
        const string backend = "instance-1";
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        db.Nodes.Add(new NodeRow { NodeId = nodeId, BackendInstanceId = backend, DesiredRevision = 2 });
        var digest = SHA256.HashData([]);
        var row = new OutboxRow
        {
            CommandId = Guid.NewGuid(), NodeId = nodeId, BackendInstanceId = backend,
            CommandType = "SyncState", Revision = 2, NextRetryAt = DateTimeOffset.UtcNow.AddMinutes(3),
            Payload = JsonSerializer.Serialize(new
            {
                revision = 2, declared_peer_count = 0, serialized_length = 0,
                sha256_digest = digest, peer_list = ""
            })
        };
        db.Outbox.Add(row);
        await db.SaveChangesAsync();
        using var closed = new CancellationTokenSource();
        var streams = _factory.Services.GetRequiredService<NodeStreamRegistry>();
        var stream = streams.Attach(nodeId, backend, new SnapshotWriter(), closed);
        var path = $"/v1/nodes/{nodeId}/snapshots/{row.CommandId}";
        var authorization = new
        {
            backendInstanceId = backend, revision = 2L, sha256 = Convert.ToHexString(digest),
            reason = "remove drift after verifying the desired peer list"
        };

        using var unauthenticated = await _client.SendAsync(Req(HttpMethod.Post, path + "/authorize", body: authorization));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        using var inspect = await _client.SendAsync(Req(HttpMethod.Get, path, admin: true));
        Assert.Equal(HttpStatusCode.OK, inspect.StatusCode);
        using var identity = JsonDocument.Parse(await inspect.Content.ReadAsStringAsync());
        Assert.Equal(authorization.sha256, identity.RootElement.GetProperty("sha256").GetString());
        using var mismatch = await _client.SendAsync(Req(HttpMethod.Post, path + "/authorize", admin: true,
            body: authorization with { revision = 1 }));
        Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);

        using var accepted = await _client.SendAsync(Req(HttpMethod.Post, path + "/authorize", admin: true, body: authorization));
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        await db.Entry(row).ReloadAsync();
        using var payload = JsonDocument.Parse(row.Payload);
        var audit = payload.RootElement.GetProperty("force_authorization");
        Assert.Equal("lab-admin", audit.GetProperty("AuthorizedBy").GetString());
        Assert.Equal(authorization.reason, audit.GetProperty("Reason").GetString());
        Assert.True(OutboxDispatcherWorker.BuildCommand(row, stream, DateTimeOffset.UtcNow)!.SyncState.Force);
        Assert.False(OutboxDispatcherWorker.BuildCommand(row, stream with { BackendInstanceId = "instance-2" },
            DateTimeOffset.UtcNow)!.SyncState.Force);
        using var duplicate = await _client.SendAsync(Req(HttpMethod.Post, path + "/authorize", admin: true, body: authorization));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
    }

    [Fact]
    public async Task PostSessionReturns202WithNoStoreAndStatusUrl()
    {
        var response = await _client.SendAsync(
            Req(HttpMethod.Post, "/v1/sessions", body: new { }));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("pending", data.GetProperty("status").GetString());
        Assert.Equal("edge-1", data.GetProperty("nodeId").GetString());
        Assert.Matches("^/v1/sessions/", data.GetProperty("statusUrl").GetString()!);
        Assert.Equal(64, data.GetProperty("sessionToken").GetString()!.Length);
    }

    [Fact]
    public async Task PostSessionWithoutSubjectReturns401()
    {
        var response = await _client.SendAsync(
            Req(HttpMethod.Post, "/v1/sessions", subject: null, body: new { }));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GetSessionByNonOwnerReturns404ButAdminReadsIt()
    {
        var created = await _client.SendAsync(
            Req(HttpMethod.Post, "/v1/sessions", body: new { }));
        var data = JsonDocument.Parse(await created.Content.ReadAsStringAsync())
            .RootElement.GetProperty("data");
        var statusUrl = data.GetProperty("statusUrl").GetString()!;
        var sessionToken = data.GetProperty("sessionToken").GetString()!;

        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.SendAsync(Req(HttpMethod.Get, statusUrl, subject: "mallory",
                sessionToken: sessionToken))).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await _client.SendAsync(Req(HttpMethod.Get, statusUrl, subject: null, admin: true))).StatusCode);
    }

    [Fact]
    public async Task DeleteSessionReturns202AndKeepsReadable()
    {
        var created = await _client.SendAsync(
            Req(HttpMethod.Post, "/v1/sessions", body: new { }));
        var data = JsonDocument.Parse(await created.Content.ReadAsStringAsync())
            .RootElement.GetProperty("data");
        var statusUrl = data.GetProperty("statusUrl").GetString()!;
        var sessionToken = data.GetProperty("sessionToken").GetString()!;

        var deleted = await _client.SendAsync(Req(HttpMethod.Delete, statusUrl,
            sessionToken: sessionToken));
        Assert.Equal(HttpStatusCode.Accepted, deleted.StatusCode);
        Assert.Equal("revoking",
            JsonDocument.Parse(await deleted.Content.ReadAsStringAsync())
                .RootElement.GetProperty("data").GetProperty("status").GetString());
    }

    [Fact]
    public async Task HealthEndpointsReportLiveAndReady()
    {
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/health/live")).StatusCode);
        var ready = await _client.GetAsync("/health/ready");
        Assert.True(ready.StatusCode == HttpStatusCode.OK,
            $"ready returned {ready.StatusCode}: {await ready.Content.ReadAsStringAsync()}");
    }

    [Fact]
    public async Task GetAndDeleteWithoutSubjectReturn401()
    {
        var created = await _client.SendAsync(
            Req(HttpMethod.Post, "/v1/sessions", body: new { }));
        var statusUrl = JsonDocument.Parse(await created.Content.ReadAsStringAsync())
            .RootElement.GetProperty("data").GetProperty("statusUrl").GetString()!;
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.SendAsync(Req(HttpMethod.Get, statusUrl, subject: null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.SendAsync(Req(HttpMethod.Get, statusUrl))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await _client.SendAsync(Req(HttpMethod.Delete, statusUrl, subject: null))).StatusCode);
    }

    [Fact]
    public async Task ReadyReturns503WhenDatabaseIsDown()
    {
        await _pg.StopAsync();
        var ready = await _client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
    }
}
