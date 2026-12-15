namespace VpnControl.Security;

internal sealed record DashboardAuthentication(string ClientId, string Scope, string RedirectUri,
    string AuthorizationEndpoint, string TokenEndpoint, string? LogoutEndpoint)
{
    internal const string Prefix = "VpnControl:DashboardAuthentication:";

    internal static DashboardAuthentication? Read(IConfiguration configuration)
    {
        if (configuration[AdminAuth.Prefix + "Mode"] != "Oidc")
        {
            return null;
        }
        var authority = HttpsUri(configuration["VpnControl:UserAuthentication:Authority"]);
        var redirect = HttpsUri(configuration[Prefix + "RedirectUri"]);
        var authorization = HttpsUri(configuration[Prefix + "AuthorizationEndpoint"]);
        var token = HttpsUri(configuration[Prefix + "TokenEndpoint"]);
        var logoutValue = configuration[Prefix + "LogoutEndpoint"];
        var logout = HttpsUri(logoutValue);
        var client = configuration[Prefix + "ClientId"];
        if (!SessionIdentity.Enabled(configuration) || authority is null ||
            redirect?.AbsolutePath != "/operations" || !SameOrigin(authority, authorization) ||
            !SameOrigin(authority, token) || (logoutValue is not null && !SameOrigin(authority, logout)) ||
            string.IsNullOrWhiteSpace(client) || client.Length > 256 || client.Any(char.IsControl))
        {
            throw new InvalidOperationException("Configure the dashboard public client and HTTPS issuer endpoints.");
        }
        return new DashboardAuthentication(client, configuration[AdminAuth.Prefix + "Scope"]!,
            redirect.AbsoluteUri, authorization!.AbsoluteUri, token!.AbsoluteUri, logout?.AbsoluteUri);
    }

    private static Uri? HttpsUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
        uri.Fragment.Length == 0 && uri.Query.Length == 0 && uri.UserInfo.Length == 0 ? uri : null;

    private static bool SameOrigin(Uri issuer, Uri? endpoint) =>
        endpoint is not null && issuer.GetLeftPart(UriPartial.Authority) == endpoint.GetLeftPart(UriPartial.Authority);
}
