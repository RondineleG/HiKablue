using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Text.Json;

namespace VpnControl.Security;

internal static class SessionIdentity
{
    internal const string Scheme = "SessionAccessToken";
    private const string Prefix = "VpnControl:UserAuthentication:";

    internal sealed record Caller(string Subject, SessionAutomationGrant? Automation = null);

    internal static bool Enabled(IConfiguration configuration) =>
        configuration.GetValue<bool>(Prefix + "Enabled");

    internal static void Add(IServiceCollection services)
    {
        services.AddAuthentication().AddJwtBearer(Scheme, _ => { });
        services.AddOptions<JwtBearerOptions>(Scheme).Configure<IConfiguration>((options, config) =>
        {
            if (!Enabled(config))
            {
                return;
            }
            options.Authority = config[Prefix + "Authority"];
            options.Audience = config[Prefix + "Audience"];
            options.RequireHttpsMetadata = true;
            options.MapInboundClaims = false;
            options.IncludeErrorDetails = false;
            options.SaveToken = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                ValidateIssuerSigningKey = true,
                ClockSkew = TimeSpan.FromMinutes(1)
            };
        });
    }

    internal static void Validate(IConfiguration configuration)
    {
        var grants = SessionAutomationGrant.Read(configuration);
        if (!Enabled(configuration))
        {
            if (grants.Count > 0)
                throw new InvalidOperationException("VPN session automation requires signed access tokens.");
            return;
        }
        if (!Uri.TryCreate(configuration[Prefix + "Authority"], UriKind.Absolute, out var authority) ||
            authority.Scheme != Uri.UriSchemeHttps || authority.UserInfo.Length != 0 ||
            authority.Query.Length != 0 || authority.Fragment.Length != 0 ||
            string.IsNullOrWhiteSpace(configuration[Prefix + "Audience"]) ||
            string.IsNullOrWhiteSpace(configuration[Prefix + "RequiredScope"]) ||
            configuration[Prefix + "RequiredScope"] == SessionAutomationGrant.Scope ||
            configuration[Prefix + "RequiredScope"]!.Any(char.IsWhiteSpace))
        {
            throw new InvalidOperationException(
                "User authentication requires an HTTPS authority, an audience and one access-token scope.");
        }
    }

    internal static async Task<Caller?> ResolveAsync(HttpContext http, IConfiguration configuration)
    {
        if (!Enabled(configuration))
        {
            var subject = http.Request.Headers["X-Subject"].ToString();
            return string.IsNullOrWhiteSpace(subject) || SessionAutomationGrant.IsAutomationOwner(subject)
                ? null : new Caller(subject);
        }

        var authentication = await http.AuthenticateAsync(Scheme);
        if (!authentication.Succeeded || authentication.Principal is not { } principal)
        {
            return null;
        }
        if (principal.FindAll("sub").Take(2).ToArray() is not [{ Value: var value }]
            || string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.Any(char.IsControl)
            || SessionAutomationGrant.IsAutomationOwner(value))
        {
            return null;
        }
        var scopeClaims = principal.Claims.Where(claim => claim.Type is "scope" or "scp").ToArray();
        var grant = SessionAutomationGrant.Read(configuration).GetValueOrDefault(value);
        if (grant is not null || scopeClaims.Any(claim => SessionAutomationGrant.IsAutomationScope(claim.Value)))
        {
            var now = DateTimeOffset.UtcNow;
            return http.Request.IsHttps && grant is not null && scopeClaims is [{ Value: SessionAutomationGrant.Scope }]
                && principal.FindAll("iss").Take(2).ToArray() is [{ Value: { Length: > 0 and <= 512 } issuer }]
                && authentication.Properties?.ExpiresUtc is { } expiresAt
                && SessionAutomationGrant.HasBoundedLifetime(principal, expiresAt, now)
                && HasUniqueTokenClaims(http.Request) ? new Caller(grant.GetOwner(issuer), grant) : null;
        }
        return scopeClaims.SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Contains(configuration[Prefix + "RequiredScope"], StringComparer.Ordinal) ? new Caller(value) : null;
    }

    internal static bool HasUniqueTokenClaims(HttpRequest request)
    {
        // A JWT parser can coalesce repeated properties before building a claims principal.
        var authorization = request.Headers.Authorization;
        if (authorization.Count != 1 || authorization[0] is not { } header ||
            !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            header["Bearer ".Length..].Trim().Split('.') is not [_, var payload, _])
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(payload));
            var names = new HashSet<string>(StringComparer.Ordinal);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.EnumerateObject().All(claim => names.Add(claim.Name));
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return false;
        }
    }
}
