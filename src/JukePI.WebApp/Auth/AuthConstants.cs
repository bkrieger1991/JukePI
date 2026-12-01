namespace JukePI.WebApp.Auth;

public static class AuthProviders
{
    public const string Local = "local";
    public const string Oidc = "oidc";
}

public static class AuthClaimTypes
{
    public const string Provider = "auth_provider";
    public const string IsAdmin = "jukepi_admin";
}
