using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Grpc.Core;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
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
        new PostgreSqlBuilder("postgres:16-alpine")
            .WithCreateParameterModifier(parameters =>
            {
                if (parameters.HostConfig?.PortBindings is { } ports)
                {
                    foreach (var binding in ports.Values.SelectMany(bindings => bindings))
                        binding.HostIP = "127.0.0.1";
                }
            }).Build();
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
                    ["VpnControl:AdminAuthentication:Mode"] = "Legacy",
                    ["VpnControl:AdminAuthentication:LegacyUntilUtc"] = "2099-01-01T00:00:00Z",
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

    private sealed class OidcFixture(string issuer, RsaSecurityKey key) : HttpMessageHandler
    {
        public bool Discovered { get; private set; }
        public bool FetchedSigningKey { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            HttpResponseMessage response;
            if (request.RequestUri?.AbsoluteUri == issuer + "/.well-known/openid-configuration")
            {
                Discovered = true;
                response = new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { issuer, jwks_uri = issuer + "/keys" })
                };
            }
            else if (request.RequestUri?.AbsoluteUri == issuer + "/keys")
            {
                FetchedSigningKey = true;
                var publicKey = key.Rsa.ExportParameters(false);
                response = new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        keys = new[]
                        {
                            new
                            {
                                kty = "RSA", kid = key.KeyId, use = "sig", alg = "RS256",
                                n = Base64UrlEncoder.Encode(publicKey.Modulus),
                                e = Base64UrlEncoder.Encode(publicKey.Exponent)
                            }
                        }
                    })
                };
            }
            else
            {
                response = new(HttpStatusCode.NotFound);
            }
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task AdministrativeOidcReadsRequireVerifiedScopeSubjectAndReaderRole()
    {
        const string issuer = "https://issuer.example.test";
        const string audience = "hikablue-api";
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "admin-test-key" };
        var oidc = new OidcFixture(issuer, key);
        using var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["VpnControl:UserAuthentication:Enabled"] = "true",
                    ["VpnControl:UserAuthentication:Authority"] = issuer,
                    ["VpnControl:UserAuthentication:Audience"] = audience,
                    ["VpnControl:UserAuthentication:RequiredScope"] = "vpn.sessions",
                    ["VpnControl:NodePools:edge-1"] = "10.77.10.0/24",
                    ["VpnControl:AdminAuthentication:Mode"] = "Oidc",
                    ["VpnControl:AdminAuthentication:Scope"] = "vpn.admin",
                    ["VpnControl:AdminAuthentication:RoleClaim"] = "roles",
                    ["VpnControl:OperationsDashboardEnabled"] = "true",
                    ["VpnControl:DashboardAuthentication:ClientId"] = "test-dashboard",
                    ["VpnControl:DashboardAuthentication:RedirectUri"] = "https://dashboard.example.test/operations",
                    ["VpnControl:DashboardAuthentication:AuthorizationEndpoint"] = issuer + "/authorize",
                    ["VpnControl:DashboardAuthentication:TokenEndpoint"] = issuer + "/token"
                }));
            builder.ConfigureServices(services => services.Configure<JwtBearerOptions>(
                "SessionAccessToken", options => options.BackchannelHttpHandler = oidc));
        });
        using var client = factory.CreateClient();

        string Token(string? role = "vpn-operations-reader", string? scope = "vpn.admin",
            string tokenIssuer = issuer, string tokenAudience = audience, bool expired = false,
            bool ambiguousSubject = false, bool duplicateRole = false)
        {
            var claims = new List<Claim> { new("sub", "operator") };
            if (ambiguousSubject)
            {
                claims.Add(new Claim("sub", "second-subject"));
            }
            if (role is not null)
            {
                claims.Add(new Claim("roles", role));
                if (duplicateRole)
                {
                    claims.Add(new Claim("roles", role));
                }
            }
            if (scope is not null)
            {
                claims.Add(new Claim("scope", scope));
            }
            return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
                tokenIssuer, tokenAudience, claims, DateTime.UtcNow.AddMinutes(-5),
                expired ? DateTime.UtcNow.AddSeconds(-3) : DateTime.UtcNow.AddMinutes(5),
                new SigningCredentials(key, SecurityAlgorithms.RsaSha256)));
        }

        async Task<HttpStatusCode> Request(HttpMethod method, string path, string? token, object? body = null)
        {
            using var request = Req(method, path, admin: true, body: body);
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }

        using var dashboard = await client.GetAsync("/operations");
        Assert.Contains("connect-src 'self' " + issuer, dashboard.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("no-store", dashboard.Headers.CacheControl?.ToString());
        using var config = await client.GetFromJsonAsync<JsonDocument>("/operations/config");
        Assert.Equal("test-dashboard", config!.RootElement.GetProperty("authentication")
            .GetProperty("clientId").GetString());

        using var capabilityRequest = Req(HttpMethod.Get, "/v1/admin/capabilities");
        capabilityRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token("vpn-session-operator"));
        using var capabilityResponse = await client.SendAsync(capabilityRequest);
        using var capabilities = JsonDocument.Parse(await capabilityResponse.Content.ReadAsStringAsync());
        Assert.False(capabilities.RootElement.GetProperty("read").GetBoolean());
        Assert.True(capabilities.RootElement.GetProperty("revoke").GetBoolean());
        Assert.False(capabilities.RootElement.GetProperty("approveSnapshot").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized,
            await Request(HttpMethod.Get, "/v1/admin/capabilities", Token("ordinary-user")));
        using var invalid = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration(config =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["VpnControl:DashboardAuthentication:TokenEndpoint"] = "https://unrelated.example.test/token"
            })));
        Assert.Throws<InvalidOperationException>(() => invalid.CreateClient());

        Assert.Equal(HttpStatusCode.OK, await Request(HttpMethod.Get, "/v1/nodes", Token()));
        foreach (var rejected in new[] {
            null, "invalid", Token(role: null), Token("ordinary-user"),
            Token("vpn-session-operator"), Token("vpn-snapshot-approver"),
            Token(scope: null), Token(scope: "vpn.sessions"), Token(ambiguousSubject: true),
            Token(tokenIssuer: "https://other.example.test"), Token(tokenAudience: "other-api"),
            Token(expired: true), Token(duplicateRole: true)
        })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await Request(HttpMethod.Get, "/v1/nodes", rejected));
        }
        var nonexistentSession = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Unauthorized, await Request(
            HttpMethod.Delete, $"/v1/sessions/{nonexistentSession}", Token()));
        Assert.Equal(HttpStatusCode.NotFound, await Request(
            HttpMethod.Delete, $"/v1/sessions/{nonexistentSession}", Token("vpn-session-operator")));
        var authorize = $"/v1/nodes/edge-1/snapshots/{Guid.NewGuid()}/authorize";
        Assert.Equal(HttpStatusCode.Unauthorized,
            await Request(HttpMethod.Post, authorize, Token("vpn-session-operator"), new { }));
        Assert.Equal(HttpStatusCode.BadRequest,
            await Request(HttpMethod.Post, authorize, Token("vpn-snapshot-approver"), new { }));
        using var auditScope = factory.Services.CreateScope();
        var db = auditScope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var denied = await db.AdminAudit.AsNoTracking()
            .Where(row => row.TargetId == nonexistentSession).ToListAsync();
        Assert.Contains(denied, row => row.Subject == "operator" && row.Role == "unassigned");
        Assert.Contains(denied, row => row.Subject == "operator" && row.Role == "vpn-session-operator");
    }

    [Fact]
    public async Task AuthenticatedSessionsUseTheTokenSubjectAndSeparateNodePools()
    {
        const string issuer = "https://issuer.example.test";
        const string audience = "hikablue-api";
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test-signing-key" };
        var oidc = new OidcFixture(issuer, key);
        using var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["VpnControl:UserAuthentication:Enabled"] = "true",
                    ["VpnControl:UserAuthentication:Authority"] = issuer,
                    ["VpnControl:UserAuthentication:Audience"] = audience,
                    ["VpnControl:UserAuthentication:RequiredScope"] = "vpn.sessions",
                    ["VpnControl:NodePools:edge-1"] = "10.77.10.0/24",
                    ["VpnControl:NodePools:edge-2"] = "10.77.20.0/24"
                }));
            builder.ConfigureServices(services => services.Configure<JwtBearerOptions>(
                "SessionAccessToken", options => options.BackchannelHttpHandler = oidc));
        });
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var serviceProvider = scope.ServiceProvider;
        var channel = ActivatorUtilities.CreateInstance<NodeChannelService>(serviceProvider);
        var streams = serviceProvider.GetRequiredService<NodeStreamRegistry>();
        using var firstClosed = new CancellationTokenSource();
        using var secondClosed = new CancellationTokenSource();

        NodeRegister Registration(string node, string cidr, byte fill) => new()
        {
            NodeId = node,
            BackendInstanceId = "backend-" + node,
            Wireguard = new WireGuardEndpoint
            {
                Endpoint = "192.0.2.10:51820",
                PublicKey = Convert.ToBase64String(Enumerable.Repeat(fill, 32).ToArray()),
                TunnelCidr = cidr
            }
        };

        await Assert.ThrowsAsync<RpcException>(() =>
            channel.OnRegisterAsync("edge-1", Registration("edge-1", "10.77.20.1/24", 1), default));
        await channel.OnRegisterAsync("edge-1", Registration("edge-1", "10.77.10.1/24", 1), default);
        await channel.OnRegisterAsync("edge-2", Registration("edge-2", "10.77.20.1/24", 2), default);
        streams.Attach("edge-1", "backend-edge-1", new SnapshotWriter(), firstClosed);
        streams.Attach("edge-2", "backend-edge-2", new SnapshotWriter(), secondClosed);

        string Token(string subject, string scopeValue = "vpn.sessions", string tokenAudience = audience) =>
            new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
                issuer, tokenAudience, [new Claim("sub", subject), new Claim("scope", scopeValue)],
                DateTime.UtcNow.AddMinutes(-2), DateTime.UtcNow.AddMinutes(10),
                new SigningCredentials(key, SecurityAlgorithms.RsaSha256)));

        HttpRequestMessage Create(string nodeId, string? bearer)
        {
            var request = Req(HttpMethod.Post, "/v1/sessions", subject: "forged-header", body: new
            {
                nodeId,
                transport = "wireguard",
                peerPublicKey = Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray())
            }, idempotencyKey: Guid.NewGuid().ToString());
            if (bearer is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            }
            return request;
        }

        foreach (var rejected in new[] { null, Token("alice", "unrelated"), Token("alice", tokenAudience: "wrong-api") })
        {
            using var denied = await client.SendAsync(Create("edge-1", rejected));
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }
        using var first = await client.SendAsync(Create("edge-1", Token("alice")));
        using var second = await client.SendAsync(Create("edge-2", Token("bob")));
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        Assert.True(oidc.Discovered);
        Assert.True(oidc.FetchedSigningKey);
        var db = serviceProvider.GetRequiredService<ControlDbContext>();
        var sessions = await db.Sessions.OrderBy(s => s.NodeId).ToArrayAsync();
        Assert.Equal(["alice", "bob"], sessions.Select(s => s.OwnerSubject).ToArray());
        Assert.StartsWith("10.77.10.", sessions[0].VirtualIp!.ToString());
        Assert.StartsWith("10.77.20.", sessions[1].VirtualIp!.ToString());

        using var body = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var sessionToken = body.RootElement.GetProperty("data").GetProperty("sessionToken").GetString();
        using var spoofedRead = Req(HttpMethod.Get, $"/v1/sessions/{sessions[0].SessionId}",
            subject: "alice", sessionToken: sessionToken);
        spoofedRead.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token("bob"));
        using var hidden = await client.SendAsync(spoofedRead);
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using var ownerRead = Req(HttpMethod.Get, $"/v1/sessions/{sessions[0].SessionId}",
            subject: "ignored", sessionToken: sessionToken);
        ownerRead.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token("alice"));
        using var visible = await client.SendAsync(ownerRead);
        Assert.Equal(HttpStatusCode.OK, visible.StatusCode);
    }

    [Fact]
    public async Task AutomationSessionsRequireShortLivedIdentityAndAnExplicitNodeGrant()
    {
        const string issuer = "https://issuer.example.test";
        const string audience = "hikablue-api";
        const string automationScope = "vpn.sessions.automation";
        const string subject = "norand-review-service";
        const string otherSubject = "norand-other-service";
        const string idempotencyKey = "review-approval";
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "automation-signing-key" };
        var oidc = new OidcFixture(issuer, key);
        using var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["VpnControl:UserAuthentication:Enabled"] = "true",
                ["VpnControl:UserAuthentication:Authority"] = issuer,
                ["VpnControl:UserAuthentication:Audience"] = audience,
                ["VpnControl:UserAuthentication:RequiredScope"] = "vpn.sessions",
                ["VpnControl:AdminAuthentication:Mode"] = "Oidc",
                ["VpnControl:AdminAuthentication:Scope"] = "vpn.admin",
                ["VpnControl:AdminAuthentication:RoleClaim"] = "roles",
                ["VpnControl:SessionAutomation:Grants:review:Subject"] = subject,
                ["VpnControl:SessionAutomation:Grants:review:NodeId"] = "review-edge",
                ["VpnControl:SessionAutomation:Grants:review:MaxTtlSeconds"] = "120",
                ["VpnControl:SessionAutomation:Grants:other:Subject"] = otherSubject,
                ["VpnControl:SessionAutomation:Grants:other:NodeId"] = "other-edge",
                ["VpnControl:SessionAutomation:Grants:other:MaxTtlSeconds"] = "60",
                ["VpnControl:NodePools:review-edge"] = "10.77.30.0/24"
            }));
            builder.ConfigureServices(services => services.Configure<JwtBearerOptions>(
                "SessionAccessToken", options => options.BackchannelHttpHandler = oidc));
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var scope = factory.Services.CreateScope();
        var channel = ActivatorUtilities.CreateInstance<NodeChannelService>(scope.ServiceProvider);
        using var closed = new CancellationTokenSource();
        await channel.OnRegisterAsync("review-edge", new NodeRegister
        {
            NodeId = "review-edge", BackendInstanceId = "review-backend",
            Wireguard = new WireGuardEndpoint
            {
                Endpoint = "192.0.2.20:51820", TunnelCidr = "10.77.30.1/24",
                PublicKey = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray())
            }
        }, default);
        scope.ServiceProvider.GetRequiredService<NodeStreamRegistry>()
            .Attach("review-edge", "review-backend", new SnapshotWriter(), closed);

        string Token(string owner = subject, string requestedScope = automationScope, int lifetimeSeconds = 180,
            int ageSeconds = 2, string tokenAudience = audience, string? role = null)
        {
            var issuedAt = DateTimeOffset.UtcNow.AddSeconds(-ageSeconds);
            List<Claim> claims = [new("sub", owner), new("scope", requestedScope),
                new("iat", issuedAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), ClaimValueTypes.Integer64)];
            if (role is not null)
                claims.Add(new Claim("roles", role));
            return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(issuer, tokenAudience, claims,
                issuedAt.UtcDateTime, issuedAt.AddSeconds(lifetimeSeconds).UtcDateTime,
                new SigningCredentials(key, SecurityAlgorithms.RsaSha256)));
        }

        async Task<HttpResponseMessage> CallAsync(HttpMethod method, string path, string bearer, object? body = null,
            string? requestKey = null, string? sessionToken = null)
        {
            using var request = Req(method, path, subject: subject, body: body, idempotencyKey: requestKey, sessionToken: sessionToken);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            return await client.SendAsync(request);
        }

        static object Request(string? nodeId = "review-edge", int? ttlSeconds = 60, string transport = "wireguard") => new
        {
            nodeId, ttlSeconds, transport, peerPublicKey = Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray())
        };

        foreach (var invalid in new[] { Token(owner: "unregistered"), Token(requestedScope: "vpn.sessions"),
                     Token(requestedScope: "vpn.sessions.automation vpn.sessions"), Token(lifetimeSeconds: 601),
                     Token(lifetimeSeconds: 20, ageSeconds: 25), Token(tokenAudience: "other-api") })
        {
            using var denied = await CallAsync(HttpMethod.Post, "/v1/sessions", invalid, Request(), idempotencyKey);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }

        var serviceToken = Token();
        using var insecureClient = factory.CreateClient();
        using var insecureRequest = Req(HttpMethod.Post, "/v1/sessions", body: Request(), idempotencyKey: idempotencyKey);
        insecureRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", serviceToken);
        using var insecureResponse = await insecureClient.SendAsync(insecureRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, insecureResponse.StatusCode);
        using var blockedAdmin = await CallAsync(HttpMethod.Get, "/v1/nodes",
            Token(requestedScope: "vpn.admin", role: "vpn-operations-reader"));
        Assert.Equal(HttpStatusCode.Unauthorized, blockedAdmin.StatusCode);
        foreach (var body in new[] { Request(nodeId: "other-edge"), Request(nodeId: null),
                     Request(ttlSeconds: 121), Request(ttlSeconds: null), Request(transport: "lab") })
        {
            using var denied = await CallAsync(HttpMethod.Post, "/v1/sessions", serviceToken, body, idempotencyKey);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        using var missingKey = await CallAsync(HttpMethod.Post, "/v1/sessions", serviceToken, Request());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missingKey.StatusCode);

        using var created = await CallAsync(HttpMethod.Post, "/v1/sessions", serviceToken, Request(), idempotencyKey);
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        using var receipt = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var data = receipt.RootElement.GetProperty("data");
        var sessionId = data.GetProperty("sessionId").GetGuid();
        var sessionToken = data.GetProperty("sessionToken").GetString();
        var path = $"/v1/sessions/{sessionId}";
        using var replay = await CallAsync(HttpMethod.Post, "/v1/sessions", serviceToken, Request(), idempotencyKey);
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        using var replayReceipt = JsonDocument.Parse(await replay.Content.ReadAsStringAsync());
        Assert.Equal(sessionId, replayReceipt.RootElement.GetProperty("data").GetProperty("sessionId").GetGuid());
        var database = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var session = await database.Sessions.SingleAsync();
        Assert.StartsWith("automation:", session.OwnerSubject);
        Assert.Equal("review-edge", session.NodeId);

        using var foreignRead = await CallAsync(HttpMethod.Get, path, Token(owner: otherSubject), sessionToken: sessionToken);
        Assert.Equal(HttpStatusCode.NotFound, foreignRead.StatusCode);
        using var foreignRevoke = await CallAsync(HttpMethod.Delete, path, Token(owner: otherSubject), sessionToken: sessionToken);
        Assert.Equal(HttpStatusCode.NotFound, foreignRevoke.StatusCode);
        using var ownerRead = await CallAsync(HttpMethod.Get, path, Token(), sessionToken: sessionToken);
        Assert.Equal(HttpStatusCode.OK, ownerRead.StatusCode);
        using var ownerRevoke = await CallAsync(HttpMethod.Delete, path, Token(), sessionToken: sessionToken);
        Assert.Equal(HttpStatusCode.Accepted, ownerRevoke.StatusCode);
    }

    [Fact]
    public async Task OperationsDashboardIsOptInAndSessionInventoryRequiresAdmin()
    {
        using var disabled = await _client.GetAsync("/operations");
        Assert.Equal(HttpStatusCode.NotFound, disabled.StatusCode);
        using var disabledInventory = await _client.SendAsync(Req(HttpMethod.Get, "/v1/admin/sessions", admin: true));
        Assert.Equal(HttpStatusCode.NotFound, disabledInventory.StatusCode);

        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration(config =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["VpnControl:OperationsDashboardEnabled"] = "true"
            })));
        using var client = factory.CreateClient();
        foreach (var path in new[] { "/operations", "/operations/dashboard.css", "/operations/dashboard.js" })
        {
            using var asset = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
            Assert.True(asset.Headers.CacheControl?.NoStore);
            Assert.Contains("frame-ancestors 'none'", asset.Headers.GetValues("Content-Security-Policy").Single());
            Assert.NotEmpty(await asset.Content.ReadAsStringAsync());
        }

        using var created = await _client.SendAsync(Req(HttpMethod.Post, "/v1/sessions", body: new { }));
        using var creation = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var session = creation.RootElement.GetProperty("data");
        using var unauthenticated = await client.GetAsync("/v1/admin/sessions");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        using var authorized = await client.SendAsync(Req(HttpMethod.Get, "/v1/admin/sessions", admin: true));
        Assert.Equal(HttpStatusCode.OK, authorized.StatusCode);
        Assert.True(authorized.Headers.CacheControl?.NoStore);
        var json = await authorized.Content.ReadAsStringAsync();
        using var inventory = JsonDocument.Parse(json);
        Assert.False(inventory.RootElement.GetProperty("truncated").GetBoolean());
        var row = Assert.Single(inventory.RootElement.GetProperty("sessions").EnumerateArray());
        Assert.Equal(session.GetProperty("sessionId").GetGuid(), row.GetProperty("sessionId").GetGuid());
        Assert.Equal("pending", row.GetProperty("status").GetString());
        Assert.Equal("edge-1", row.GetProperty("nodeId").GetString());
        Assert.Equal(new[] { "expiresAt", "nodeId", "sessionId", "status", "transport", "virtualIp" },
            row.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        using var revoke = await client.SendAsync(Req(HttpMethod.Delete, session.GetProperty("statusUrl").GetString()!, admin: true));
        Assert.Equal(HttpStatusCode.Accepted, revoke.StatusCode);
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
        Assert.Equal("operator_confirmation", audit.GetProperty("Reason").GetString());
        Assert.DoesNotContain(authorization.reason, row.Payload);
        var persisted = await db.AdminAudit.SingleAsync(entry => entry.TargetId == row.CommandId &&
            entry.Outcome == "committed");
        Assert.Equal("lab-admin", persisted.Subject);
        Assert.Equal(backend, persisted.BackendId);
        Assert.Equal(2L, persisted.SnapshotRevision);
        Assert.Equal(authorization.sha256, persisted.SnapshotDigest);
        Assert.NotEqual(Guid.Empty, persisted.CorrelationId);
        Assert.Equal(2, await db.AdminAudit.CountAsync(entry => entry.TargetId == row.CommandId &&
            entry.Outcome == "denied"));
        Assert.True(OutboxDispatcherWorker.BuildCommand(row, stream, DateTimeOffset.UtcNow)!.SyncState.Force);
        Assert.False(OutboxDispatcherWorker.BuildCommand(row, stream with { BackendInstanceId = "instance-2" },
            DateTimeOffset.UtcNow)!.SyncState.Force);
        using var duplicate = await _client.SendAsync(Req(HttpMethod.Post, path + "/authorize", admin: true, body: authorization));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
    }

    [Fact]
    public async Task AuditWriteFailureRollsBackRevocationAndRetryCommitsExactlyOnce()
    {
        using var created = await _client.SendAsync(Req(HttpMethod.Post, "/v1/sessions", body: new { }));
        using var payload = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = payload.RootElement.GetProperty("data").GetProperty("sessionId").GetGuid();
        var path = $"/v1/sessions/{id}";
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION fail_audit_fixture() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'fixture rejected insert'; END;
            $$;
            CREATE TRIGGER fail_audit_fixture BEFORE INSERT ON admin_audit
            FOR EACH STATEMENT EXECUTE FUNCTION fail_audit_fixture();
            """);

        using var failed = await _client.SendAsync(Req(HttpMethod.Delete, path, admin: true));
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(SessionStatus.Pending, (await db.Sessions.AsNoTracking().SingleAsync()).Status);
        Assert.False(await db.Outbox.AnyAsync(row => row.CommandType == "RevokePeer"));
        Assert.False(await db.AdminAudit.AnyAsync());

        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_audit_fixture ON admin_audit");
        var retries = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(_ => _client.SendAsync(Req(HttpMethod.Delete, path, admin: true))));
        Assert.All(retries, response =>
        {
            using (response)
            {
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            }
        });
        Assert.Equal(SessionStatus.Revoking, (await db.Sessions.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(1, await db.Outbox.CountAsync(row => row.CommandType == "RevokePeer"));
        var audit = await db.AdminAudit.SingleAsync();
        Assert.Equal(id, audit.TargetId);
        Assert.Equal("session_revoke", audit.Operation);
        Assert.Equal("committed", audit.Outcome);
        var blocked = await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.ExecuteSqlRawAsync("DELETE FROM admin_audit"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, blocked.SqlState);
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
    public async Task ScrapeRequiresSeparateCredentialAndDistinguishesMissingTelemetryFromZero()
    {
        var monitoringToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["VpnControl:Metrics:Enabled"] = "true",
                    ["VpnControl:Metrics:Token"] = monitoringToken
                })));
        using var client = factory.CreateClient();
        var nodes = factory.Services.GetRequiredService<NodeRegistry>();
        nodes.Record(new Heartbeat("private-node", true, new Dictionary<string, long>
        {
            ["rx_bytes"] = 0, ["tx_bytes"] = 8, ["credential-looking-label"] = 100
        }));

        async Task<HttpResponseMessage> Scrape(string token)
        {
            using var request = Req(HttpMethod.Get, "/metrics", admin: true);
            request.Headers.Add("X-Hikablue-Metrics-Token", token);
            return await client.SendAsync(request);
        }
        using var disabled = await _client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.NotFound, disabled.StatusCode);
        using var denied = await Scrape(AdminToken);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var health = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using var healthy = await Scrape(monitoringToken);
        Assert.Equal(HttpStatusCode.OK, healthy.StatusCode);
        Assert.Equal("no-store", healthy.Headers.CacheControl?.ToString());
        var text = await healthy.Content.ReadAsStringAsync();
        Assert.Contains("hikablue_database_up 1", text);
        Assert.Contains("hikablue_tunnel_rx_bytes 0", text);
        Assert.Contains("hikablue_tunnel_tx_bytes 8", text);
        Assert.Contains("hikablue_sessions{status=\"pending\"} 0", text);
        Assert.Contains("hikablue_http_responses_total{class=\"2xx\"} 1", text);
        Assert.Contains("hikablue_http_request_duration_seconds_count 1", text);
        Assert.DoesNotContain("private-node", text);
        Assert.DoesNotContain("credential-looking-label", text);
        Assert.DoesNotContain("hikablue_tunnel_peers", text);

        nodes.Record(new Heartbeat("private-node", false, null));
        await _pg.StopAsync();
        using var unavailable = await Scrape(monitoringToken);
        var unavailableText = await unavailable.Content.ReadAsStringAsync();
        Assert.Contains("hikablue_database_up 0", unavailableText);
        Assert.Contains("hikablue_nodes_healthy 0", unavailableText);
        Assert.DoesNotContain("hikablue_sessions{", unavailableText);
        Assert.DoesNotContain("hikablue_tunnel_rx_bytes", unavailableText);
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
