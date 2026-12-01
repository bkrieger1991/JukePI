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
        var dbOptions = configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>()
            ?? new DatabaseOptions();

        var provider = dbOptions.ResolveProvider();
        if (dbOptions.SqliteBusyTimeoutMs < 0)
        {
            throw new InvalidOperationException(
                $"Invalid Database:SqliteBusyTimeoutMs '{dbOptions.SqliteBusyTimeoutMs}'. Must be >= 0.");
        }

        var configuredConnectionString = configuration.GetConnectionString("Default");

        if (provider == DatabaseProvider.Sqlite)
        {
            var connectionString = string.IsNullOrWhiteSpace(configuredConnectionString)
                ? DatabaseOptions.DefaultSqliteConnectionString
                : configuredConnectionString;

            EnsureSqliteDirectoryExists(connectionString);

            var pragmaInterceptor = new SqlitePragmaConnectionInterceptor(dbOptions.SqliteBusyTimeoutMs);
            services.AddSingleton(pragmaInterceptor);

            services.AddDbContextFactory<SqliteAppDbContext>(options =>
                options.UseSqlite(connectionString).AddInterceptors(pragmaInterceptor));

            services.AddSingleton<IDbContextFactory<AppDbContext>>(sp =>
                new SqliteDbContextFactoryAdapter(
                    sp.GetRequiredService<IDbContextFactory<SqliteAppDbContext>>()));
        }
        else
        {
            var connectionString = string.IsNullOrWhiteSpace(configuredConnectionString)
                ? DefaultPostgresConnectionString
                : configuredConnectionString;

            services.AddDbContextFactory<AppDbContext>(options =>
                options.UseNpgsql(connectionString));
        }

        services.AddScoped(sp =>
            sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());

        return services;
    }

    public static async Task ApplyDatabaseMigrationsAsync(
        this IServiceProvider services,
        IConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        var dbOptions = configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>()
            ?? new DatabaseOptions();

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
}
