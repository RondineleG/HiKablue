using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.IdentityModel.Tokens;

namespace VpnControl.Security;

internal enum AdminCapability { Read, Revoke, ApproveSnapshot }

public sealed record AdminActor(string Issuer, string Subject, string Role);

internal static class AdminAuth
{
    internal const string Prefix = "VpnControl:AdminAuthentication:";
    internal const string HeaderName = "X-Admin-Token";
    private const string ConfigKey = "VpnControl:AdminToken";

    internal static void Validate(IConfiguration config)
    {
        switch (config[Prefix + "Mode"] ?? "Disabled")
        {
            case "Disabled":
                return;
            case "Legacy" when !string.IsNullOrWhiteSpace(config[ConfigKey]) && Cutoff(config) is not null:
                return;
            case "Oidc" when IsClaimValue(config[Prefix + "Scope"], 128) &&
                             IsClaimValue(config[Prefix + "RoleClaim"], 128) &&
                             config[Prefix + "RoleClaim"] is not ("sub" or "iss" or "scope" or "scp"):
                return;
            default:
                throw new InvalidOperationException("Invalid administrative authentication configuration.");
        }
    }

    internal static async Task<AdminActor?> ResolveAsync(HttpContext http, IConfiguration config,
        AdminCapability capability, bool oidcMutationAudited = false)
    {
        var mode = config[Prefix + "Mode"];
        if (mode == "Legacy")
        {
            var expected = config[ConfigKey];
            return Cutoff(config) > DateTimeOffset.UtcNow &&
                   !http.Request.Headers.ContainsKey("Authorization") &&
                   !string.IsNullOrWhiteSpace(expected) &&
                   http.Request.Headers.TryGetValue(HeaderName, out var provided) &&
                   provided.Count == 1 && HeartbeatAuth.Matches(provided[0], expected)
                ? new AdminActor("legacy", "lab-admin", "legacy") : null;
        }
        if (mode != "Oidc" || !SessionIdentity.Enabled(config) ||
            (capability != AdminCapability.Read && !oidcMutationAudited))
        {
            return null;
        }

        var principal = await VerifiedPrincipalAsync(http);
        if (principal is null || Identity(principal) is not { } actor)
        {
            return null;
        }
        var scopes = SingleString(principal.Claims.Where(claim => claim.Type is "scope" or "scp"), 1024,
            allowSpaces: true);
        var role = capability switch
        {
            AdminCapability.Read => "vpn-operations-reader",
            AdminCapability.Revoke => "vpn-session-operator",
            AdminCapability.ApproveSnapshot => "vpn-snapshot-approver",
            _ => throw new ArgumentOutOfRangeException(nameof(capability))
        };
        var roleClaim = config[Prefix + "RoleClaim"]!;
        var roles = principal.FindAll(roleClaim).ToArray();
        return scopes?.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                   .Contains(config[Prefix + "Scope"], StringComparer.Ordinal) == true &&
               roles.All(claim => claim.ValueType == ClaimValueTypes.String && IsClaimValue(claim.Value, 128)) &&
               roles.Select(claim => claim.Value).Distinct(StringComparer.Ordinal).Count() == roles.Length &&
               roles.Any(claim => string.Equals(claim.Value, role, StringComparison.Ordinal))
            ? actor with { Role = role } : null;
    }

    internal static async Task<AdminActor?> VerifiedIdentityAsync(HttpContext http, IConfiguration config)
    {
        if (config[Prefix + "Mode"] != "Oidc" || !SessionIdentity.Enabled(config))
        {
            return null;
        }
        return await VerifiedPrincipalAsync(http) is { } principal ? Identity(principal) : null;
    }

    private static async Task<ClaimsPrincipal?> VerifiedPrincipalAsync(HttpContext http)
    {
        var authentication = await http.AuthenticateAsync(SessionIdentity.Scheme);
        return authentication.Succeeded && authentication.Properties?.ExpiresUtc > DateTimeOffset.UtcNow &&
               HasUniqueTokenClaims(http.Request)
            ? authentication.Principal : null;
    }

    private static AdminActor? Identity(ClaimsPrincipal principal)
    {
        var subject = SingleString(principal.FindAll("sub"), 256);
        var issuer = SingleString(principal.FindAll("iss"), 512);
        return subject is not null && issuer is not null ? new AdminActor(issuer, subject, "unassigned") : null;
    }

    private static bool HasUniqueTokenClaims(HttpRequest request)
    {
        // Inspect the verified JWT's payload because the token parser can coalesce claim names.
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

    private static DateTimeOffset? Cutoff(IConfiguration config) =>
        DateTimeOffset.TryParseExact(config[Prefix + "LegacyUntilUtc"], "yyyy-MM-ddTHH:mm:ss'Z'",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var cutoff) ? cutoff : null;

    private static string? SingleString(IEnumerable<Claim> claims, int maxLength, bool allowSpaces = false) =>
        claims.Take(2).ToArray() is [{ ValueType: ClaimValueTypes.String, Value: var value }] &&
        IsClaimValue(value, maxLength, allowSpaces) ? value : null;

    private static bool IsClaimValue(string? value, int maxLength, bool allowSpaces = false) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength &&
        !value.Any(ch => char.IsWhiteSpace(ch) && !(allowSpaces && ch == ' ') || char.IsControl(ch));
}
