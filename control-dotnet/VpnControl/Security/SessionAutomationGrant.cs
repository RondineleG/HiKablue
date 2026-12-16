using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using VpnControl.Models;

namespace VpnControl.Security;

internal sealed record SessionAutomationGrant(string Subject, string NodeId, int MaxTtlSeconds)
{
    internal const string Scope = "vpn.sessions.automation";
    private const string ConfigurationPath = "VpnControl:SessionAutomation:Grants";
    private const string OwnerPrefix = "automation:";
    private const int MaxTokenLifetimeSeconds = 600;
    private const int MaxSessionLifetimeSeconds = 900;

    internal string GetOwner(string issuer) => OwnerPrefix + Hash(issuer, Subject, NodeId);

    internal bool Allows(CreateSessionRequest request) =>
        string.Equals(request.NodeId, NodeId, StringComparison.Ordinal) && request.Transport == "wireguard"
        && request.TtlSeconds is > 0 && request.TtlSeconds <= MaxTtlSeconds;

    internal static string GetIdempotencyKey(string owner, string key) => OwnerPrefix + Hash(owner, key);

    internal static IReadOnlyDictionary<string, SessionAutomationGrant> Read(IConfiguration configuration)
    {
        var grants = new Dictionary<string, SessionAutomationGrant>(StringComparer.Ordinal);
        foreach (var section in configuration.GetSection(ConfigurationPath).GetChildren())
        {
            var subject = section["Subject"];
            var nodeId = section["NodeId"];
            var maxTtlSeconds = section.GetValue<int?>("MaxTtlSeconds");
            if (!IsIdentifier(subject, 128) || IsAutomationOwner(subject!) || !IsIdentifier(nodeId, 128)
                || maxTtlSeconds is not (> 0 and <= MaxSessionLifetimeSeconds)
                || !grants.TryAdd(subject!, new SessionAutomationGrant(subject!, nodeId!, maxTtlSeconds.Value)))
            {
                throw new InvalidOperationException($"Invalid VPN session automation grant '{section.Key}'.");
            }
        }
        return grants;
    }

    internal static bool HasBoundedLifetime(ClaimsPrincipal principal, DateTimeOffset expiresAt, DateTimeOffset now)
    {
        if (principal.FindAll("iat").Take(2).ToArray() is not [{ Value: var value }]
            || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var issuedAt))
        {
            return false;
        }
        var expires = expiresAt.ToUnixTimeSeconds();
        return issuedAt > 0 && issuedAt <= now.ToUnixTimeSeconds() && expiresAt > now
            && expires > issuedAt && expires - issuedAt <= MaxTokenLifetimeSeconds;
    }

    internal static bool IsAutomationScope(string scope) => scope.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Contains(Scope, StringComparer.Ordinal);

    internal static bool IsAutomationOwner(string subject) => subject.Length == OwnerPrefix.Length + 64
        && subject.StartsWith(OwnerPrefix, StringComparison.Ordinal)
        && subject[OwnerPrefix.Length..].All(char.IsAsciiHexDigitLower);

    private static bool IsIdentifier(string? value, int maxLength) => value is { Length: > 0 } && value.Length <= maxLength
        && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));

    private static string Hash(params string[] values) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));
}
