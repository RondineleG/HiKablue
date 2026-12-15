using System.Security.Cryptography;
using System.Text;

namespace VpnControl.Security;

/// <summary>
/// When the legacy HTTP heartbeat route is enabled, startup requires a
/// shared token and each POST must supply it in X-Heartbeat-Token.
/// Disabling this route leaves NodeChannel certificate authentication intact.
/// </summary>
public static class HeartbeatAuth
{
    public const string EnabledKey = "VpnControl:LegacyHeartbeatEnabled";
    public static bool Enabled(IConfiguration configuration) => configuration.GetValue(EnabledKey, true);

    public const string ConfigKey = "VpnControl:HeartbeatToken";
    public const string HeaderName = "X-Heartbeat-Token";

    /// <summary>
    /// Returns the configured token or refuses startup: the endpoint must
    /// never answer unauthenticated, so a missing secret fails closed.
    /// </summary>
    public static string RequireToken(IConfiguration configuration)
    {
        var token = configuration[ConfigKey];
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException(
                $"{ConfigKey} must be set — the heartbeat endpoint refuses to run unauthenticated");
        }
        return token;
    }

    /// <summary>
    /// Constant-time comparison so the token can't be probed by timing.
    /// </summary>
    public static bool Matches(string? provided, string expected)
    {
        if (string.IsNullOrEmpty(provided))
        {
            return false;
        }
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        return providedBytes.Length == expectedBytes.Length
            && CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }
}
