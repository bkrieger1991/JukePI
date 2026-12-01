using JukePI.WebApp.Options;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace JukePI.WebApp.Data;

public static class DatabaseServiceCollectionExtensions
{
    private const string DefaultPostgresConnectionString =
        "Host=localhost;Port=5432;Database=jukepi;Username=jukepi;Password=changeme";

    public static IServiceCollection AddJukePiDatabase(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // Validate initial configuration eagerly so invalid provider values fail fast on startup.
        ValidateOptions(ReadOptions(configuration));

        services.AddSingleton(sp =>
        {
            var opts = ReadOptions(sp.GetRequiredService<IConfiguration>());
            ValidateOptions(opts);
            return new SqlitePragmaConnectionInterceptor(opts.SqliteBusyTimeoutMs);
        });

        services.AddDbContextFactory<SqliteAppDbContext>((sp, options) =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var connectionString = ResolveSqliteConnectionString(cfg);
            EnsureSqliteDirectoryExists(connectionString);
            var interceptor = sp.GetRequiredService<SqlitePragmaConnectionInterceptor>();
            options.UseSqlite(connectionString).AddInterceptors(interceptor);
        });

        services.AddSingleton<IDbContextFactory<AppDbContext>>(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var opts = ReadOptions(cfg);
            var provider = ValidateOptions(opts);

            if (provider == DatabaseProvider.Sqlite)
            {
                return new SqliteDbContextFactoryAdapter(
                    sp.GetRequiredService<IDbContextFactory<SqliteAppDbContext>>());
            }

            return new PostgresDbContextFactory(ResolvePostgresConnectionString(cfg));
        });

        services.AddScoped(sp =>
            sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());

        return services;
    }

    public static async Task ApplyDatabaseMigrationsAsync(
        this IServiceProvider services,
        IConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        var dbOptions = ReadOptions(configuration);
        ValidateOptions(dbOptions);

        if (!dbOptions.AutoMigrate)
        {
            return;
        }

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        if (db is SqliteAppDbContext || db.Database.IsNpgsql())
        {
            await db.Database.MigrateAsync(cancellationToken);
        }
    }

    private static DatabaseOptions ReadOptions(IConfiguration configuration)
        => configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>() ?? new DatabaseOptions();

    private static DatabaseProvider ValidateOptions(DatabaseOptions options)
    {
        if (options.SqliteBusyTimeoutMs < 0)
        {
            throw new InvalidOperationException(
                $"Invalid Database:SqliteBusyTimeoutMs '{options.SqliteBusyTimeoutMs}'. Must be >= 0.");
        }

        return options.ResolveProvider();
    }

    private static string ResolveSqliteConnectionString(IConfiguration configuration)
    {
        var configured = configuration.GetConnectionString("Default");
        return string.IsNullOrWhiteSpace(configured)
            ? DatabaseOptions.DefaultSqliteConnectionString
            : configured;
    }

    private static string ResolvePostgresConnectionString(IConfiguration configuration)
    {
        var configured = configuration.GetConnectionString("Default");
        return string.IsNullOrWhiteSpace(configured)
            ? DefaultPostgresConnectionString
            : configured;
    }

    internal static void EnsureSqliteDirectoryExists(string connectionString)
    {
        SqliteConnectionStringBuilder builder;
        try
        {
            builder = new SqliteConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            // Defer invalid connection string errors until connection open so test factories
            // that replace AppDbContext in ConfigureServices are not blocked during startup.
            return;
        }

        if (builder.Mode == SqliteOpenMode.Memory)
        {
            return;
        }

        var dataSource = (builder.DataSource ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(dataSource) ||
            string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var fullPath = Path.GetFullPath(dataSource);
        var parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }
    }

    private sealed class SqliteDbContextFactoryAdapter(IDbContextFactory<SqliteAppDbContext> inner)
        : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => inner.CreateDbContext();

        public async Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => await inner.CreateDbContextAsync(cancellationToken);
    }

    private sealed class PostgresDbContextFactory : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options;

        public PostgresDbContextFactory(string connectionString)
        {
            _options = new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(connectionString)
                .Options;
        }

        public AppDbContext CreateDbContext() => new(_options);
    }
}
