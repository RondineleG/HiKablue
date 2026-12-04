using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace VpnControl.Security;

internal static class SessionIdentity
{
    internal const string Scheme = "SessionAccessToken";
    private const string Prefix = "VpnControl:UserAuthentication:";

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
        if (!Enabled(configuration))
        {
            return;
        }
        if (!Uri.TryCreate(configuration[Prefix + "Authority"], UriKind.Absolute, out var authority) ||
            authority.Scheme != Uri.UriSchemeHttps || authority.UserInfo.Length != 0 ||
            authority.Query.Length != 0 || authority.Fragment.Length != 0 ||
            string.IsNullOrWhiteSpace(configuration[Prefix + "Audience"]) ||
            string.IsNullOrWhiteSpace(configuration[Prefix + "RequiredScope"]) ||
            configuration[Prefix + "RequiredScope"]!.Any(char.IsWhiteSpace))
        {
            throw new InvalidOperationException(
                "User authentication requires an HTTPS authority, an audience and one access-token scope.");
        }
    }

    internal static async Task<string?> ResolveAsync(HttpContext http, IConfiguration configuration)
    {
        if (!Enabled(configuration))
        {
            var subject = http.Request.Headers["X-Subject"].ToString();
            return string.IsNullOrWhiteSpace(subject) ? null : subject;
        }

        var authentication = await http.AuthenticateAsync(Scheme);
        if (!authentication.Succeeded || authentication.Principal is not { } principal)
        {
            return null;
        }
        var requiredScope = configuration[Prefix + "RequiredScope"];
        if (!principal.Claims.Where(claim => claim.Type is "scope" or "scp")
                .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Contains(requiredScope, StringComparer.Ordinal))
        {
            return null;
        }
        var subjects = principal.FindAll("sub").Take(2).ToArray();
        return subjects is [{ Value: var value }] && !string.IsNullOrWhiteSpace(value) &&
            value.Length <= 256 && !value.Any(char.IsControl) ? value : null;
    }
}
