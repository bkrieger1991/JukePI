namespace JukePI.WebApp.Options;

public sealed class CloudOptions
{
    public const string SectionName = "Cloud";

    public string PublicBaseUrl { get; set; } = "https://jukepi.example.com";
}

public enum DatabaseProvider
{
    Sqlite,
    Postgres
}

public sealed class DatabaseOptions
{
    public const string SectionName = "Database";
    public const string DefaultSqliteConnectionString = "Data Source=/data/jukepi.db";

    public string Provider { get; set; } = "Sqlite";
    public bool AutoMigrate { get; set; } = true;
    public int SqliteBusyTimeoutMs { get; set; } = 5000;

    /// <summary>
    /// Validates and resolves the configured database provider (defaults to SQLite).
    /// </summary>
    public DatabaseProvider ResolveProvider()
    {
        if (string.IsNullOrWhiteSpace(Provider))
        {
            return DatabaseProvider.Sqlite;
        }

        return Provider.Trim().ToLowerInvariant() switch
        {
            "sqlite" => DatabaseProvider.Sqlite,
            "postgres" or "postgresql" or "npgsql" => DatabaseProvider.Postgres,
            _ => throw new InvalidOperationException(
                $"Unsupported Database:Provider '{Provider}'. Expected 'Sqlite' or 'Postgres'.")
        };
    }
}

public enum AuthMode
{
    Local,
    Oidc
}

public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public string Mode { get; set; } = "Local";
    public LocalAuthOptions Local { get; set; } = new();
    public OidcAuthOptions Oidc { get; set; } = new();

    public AuthMode ResolveMode()
    {
        if (string.IsNullOrWhiteSpace(Mode))
        {
            return AuthMode.Local;
        }

        return Mode.Trim().ToLowerInvariant() switch
        {
            "local" => AuthMode.Local,
            "oidc" or "keycloak" => AuthMode.Oidc,
            _ => throw new InvalidOperationException(
                $"Unsupported Auth:Mode '{Mode}'. Expected 'Local' or 'Oidc'.")
        };
    }

    public OidcAuthOptions ResolveOidcOptions(KeycloakOptions? legacyKeycloak, ILogger? logger = null)
    {
        if (Oidc.IsConfigured)
        {
            return Oidc;
        }

        if (legacyKeycloak is not null && legacyKeycloak.IsConfigured)
        {
            logger?.LogWarning(
                "Configuration section 'Keycloak' is deprecated; please migrate to 'Auth:Oidc'. Using legacy Keycloak settings.");

            return new OidcAuthOptions
            {
                Authority = legacyKeycloak.Authority,
                ClientId = legacyKeycloak.ClientId,
                ClientSecret = legacyKeycloak.ClientSecret,
                RequireHttpsMetadata = legacyKeycloak.RequireHttpsMetadata,
                MetadataAddress = legacyKeycloak.MetadataAddress
            };
        }

        return Oidc;
    }
}

public sealed class LocalAuthOptions
{
    public bool AllowRegistration { get; set; }
    public int MinPasswordLength { get; set; } = 8;
    public int MaxFailedLoginAttempts { get; set; } = 5;
    public int LockoutMinutes { get; set; } = 15;
    public string EmergencyResetEmail { get; set; } = string.Empty;
    public string EmergencyResetPassword { get; set; } = string.Empty;
}

public sealed class OidcAuthOptions
{
    public string Authority { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Scopes { get; set; } = "openid profile email";
    public bool RequireHttpsMetadata { get; set; } = true;
    public string MetadataAddress { get; set; } = string.Empty;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Authority) &&
        !string.IsNullOrWhiteSpace(ClientId);

    public IReadOnlyList<string> GetScopeList()
    {
        if (string.IsNullOrWhiteSpace(Scopes))
        {
            return ["openid", "profile", "email"];
        }

        return Scopes
            .Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }
}

public sealed class KeycloakOptions
{
    public const string SectionName = "Keycloak";

    public string Authority { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public bool RequireHttpsMetadata { get; set; } = true;
    public string MetadataAddress { get; set; } = string.Empty;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Authority) &&
        !string.IsNullOrWhiteSpace(ClientId);
}

public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    public const long DefaultQuota5GiB = 5L * 1024 * 1024 * 1024; // 5_368_709_120 bytes

    public string RootPath { get; set; } = "/data/storage";
    public string DataProtectionKeysPath { get; set; } = "/data/dpkeys";
    public long DefaultQuotaBytes { get; set; } = DefaultQuota5GiB;
    public long MaxSingleFileBytes { get; set; } = 157_286_400; // 150 MiB
    public long MaxUploadSessionBytes { get; set; } = 2_147_483_648; // 2 GiB
    public long UploadChunkMaxBytes { get; set; } = 16_777_216; // 16 MiB
    public int EphemeralBlobTtlMinutes { get; set; } = 5;
}

public sealed class MediaOptions
{
    public const string SectionName = "Media";

    public string FfmpegPath { get; set; } = "ffmpeg";
    public string FfprobePath { get; set; } = "ffprobe";
}

public sealed class SetupOptions
{
    public const string SectionName = "Setup";

    /// <summary>Directory containing jukepi-pi-bundle.tar.gz, .sha256, and bundle-manifest.json.</summary>
    public string BundleDirectory { get; set; } = string.Empty;

    /// <summary>Lifetime of a generated one-time Pi provisioning token in minutes (default: 60).</summary>
    public int TokenTtlMinutes { get; set; } = 60;

    /// <summary>Maximum number of concurrent active (unconsumed, unrevoked, unexpired) tokens per household.</summary>
    public int MaxActiveTokensPerHousehold { get; set; } = 5;
}
