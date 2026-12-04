namespace VpnControl.Security;

public static class AdminAuth
{
    public const string ConfigKey = "VpnControl:AdminToken";
    public const string HeaderName = "X-Admin-Token";

    public static bool IsAuthorized(HttpRequest request, IConfiguration configuration)
    {
        var expected = configuration[ConfigKey];
        return !string.IsNullOrWhiteSpace(expected) &&
               request.Headers.TryGetValue(HeaderName, out var provided) &&
               provided.Count == 1 &&
               HeartbeatAuth.Matches(provided[0], expected);
    }
}
