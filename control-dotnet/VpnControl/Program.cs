using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.EntityFrameworkCore;
using VpnControl.Data;
using VpnControl.Extensions;
using VpnControl.Security;
using VpnControl.Services;
using VpnControl.Workers;

// Retire the legacy HTTP intake independently of the loopback boundary.
var builder = WebApplication.CreateBuilder(args);
SystemdCredentialConfiguration.AddCredentials(
    builder.Configuration, Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY"));

LoopbackGuard.EnforceLoopbackOnly(builder.Configuration);
builder.WebHost.UseUrls(LoopbackGuard.ListenUrls(builder.Configuration));

builder.Services.AddOpenApi();
builder.Services.AddVpnControl();
SessionIdentity.Add(builder.Services);

// Milestone 3 gRPC loop: mTLS client certs carry the node's SPIFFE SAN;
// certificates are optional at the TLS layer (the REST surface stays
// reachable without one) and the NodeChannel enforces identity itself.
// When VpnControl:LabCaPath points at the lab CA, client certificates
// chain against it instead of the system roots.
builder.Services.AddGrpc();
builder.Services.AddSingleton<NodeStreamRegistry>();
builder.Services.AddHostedService<OutboxDispatcherWorker>();
builder.Services.AddHostedService<LeaseReaperWorker>();

var labCaPath = builder.Configuration["VpnControl:LabCaPath"];
if (!string.IsNullOrEmpty(labCaPath) && File.Exists(labCaPath))
{
    var labCa = X509CertificateLoader.LoadCertificateFromFile(labCaPath);
    builder.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h =>
    {
        h.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
        h.ClientCertificateValidation = (cert, _, _) =>
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.ExtraStore.Add(labCa);
            chain.ChainPolicy.CustomTrustStore.Add(labCa);
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(cert);
        };
    }));
}

// Milestone 3 store. The connection string is read lazily from the fully
// composed configuration (test hosts inject it via ConfigureAppConfiguration,
// which only runs at Build) — and the M1 heartbeat slice still starts when
// none is configured: the context fails on first use instead of at boot.
builder.Services.AddDbContext<ControlDbContext>((provider, options) =>
    options.UseNpgsql(provider.GetRequiredService<IConfiguration>()["VpnControl:ConnectionString"]
        ?? "Host=invalid.invalid;Database=vpn_control"));

var app = builder.Build();
SessionIdentity.Validate(app.Configuration);
AdminAuth.Validate(app.Configuration);
_ = NodeAddressPools.Read(app.Configuration);
_ = SessionService.ReadSessionQuota(app.Configuration);

if (!string.IsNullOrEmpty(app.Configuration["VpnControl:ConnectionString"]) &&
    app.Configuration.GetValue("VpnControl:ApplyMigrations", true))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<ControlDbContext>().Database.MigrateAsync();
}

if (HeartbeatAuth.Enabled(app.Configuration))
{
    HeartbeatAuth.RequireToken(app.Configuration);
}

await app.MapRegisteredEndpointsAsync();
app.MapGrpcService<NodeChannelService>();
// OpenAPI doc stays loopback-only with the rest of the service.
app.MapOpenApi();
app.Run();

// Lets WebApplicationFactory-style tests reference the implicit Program.
public partial class Program { }
