using System.Data.Common;
using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Options;
using JukePI.WebApp.Realtime;
using JukePI.WebApp.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace JukePI.WebApp.Test;

public sealed class DatabaseProviderAndConcurrencyTests
{
    [Theory]
    [InlineData(null, DatabaseProvider.Sqlite)]
    [InlineData("", DatabaseProvider.Sqlite)]
    [InlineData("   ", DatabaseProvider.Sqlite)]
    [InlineData("Sqlite", DatabaseProvider.Sqlite)]
    [InlineData("sqlite", DatabaseProvider.Sqlite)]
    [InlineData("Postgres", DatabaseProvider.Postgres)]
    [InlineData("PostgreSQL", DatabaseProvider.Postgres)]
    [InlineData("npgsql", DatabaseProvider.Postgres)]
    public void DatabaseOptions_ResolveProvider_ParsesValidProviders(string? raw, DatabaseProvider expected)
    {
        var options = new DatabaseOptions { Provider = raw ?? string.Empty };
        Assert.Equal(expected, options.ResolveProvider());
    }

    [Fact]
    public void DatabaseOptions_ResolveProvider_ThrowsForUnknownProvider()
    {
        var options = new DatabaseOptions { Provider = "MySql" };
        Assert.Throws<InvalidOperationException>(() => options.ResolveProvider());
    }

    [Fact]
    public async Task SqliteStartup_CreatesParentDirectory_AppliesMigrations_ConfiguresPragmas_AndSupportsDateTimeOffsetQueries()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"jb-sqlite-boot-{Guid.NewGuid():N}");
        var dbPath = Path.Combine(tempRoot, "nested", "jukepi.db");
        var connectionString = $"Data Source={dbPath}";

        try
        {
            await using var factory = new SqliteBootFactory(tempRoot, connectionString);
            using var client = factory.CreateClient();
            var health = await client.GetAsync("/health");
            health.EnsureSuccessStatusCode();

            Assert.True(File.Exists(dbPath));

            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.IsType<SqliteAppDbContext>(db);

            // Verify connection pragmas are applied automatically.
            await db.Database.OpenConnectionAsync();
            var conn = db.Database.GetDbConnection();
            Assert.Equal(1L, await ExecuteScalarLongAsync(conn, "PRAGMA foreign_keys;"));
            Assert.Equal("wal", (await ExecuteScalarStringAsync(conn, "PRAGMA journal_mode;"))?.ToLowerInvariant());
            Assert.Equal(5000L, await ExecuteScalarLongAsync(conn, "PRAGMA busy_timeout;"));

            // Verify DateTimeOffset ORDER BY and range filtering work natively in SQLite.
            var t1 = DateTimeOffset.UtcNow.AddMinutes(-20);
            var t2 = DateTimeOffset.UtcNow.AddMinutes(-10);
            var t3 = DateTimeOffset.UtcNow;

            var household = new Household { Name = "ZeitTest" };
            db.Households.Add(household);
            db.Albums.AddRange(
                new Album { Household = household, FolderSlug = "old", Title = "Old", CreatedAt = t1, UpdatedAt = t1 },
                new Album { Household = household, FolderSlug = "new", Title = "New", CreatedAt = t3, UpdatedAt = t3 },
                new Album { Household = household, FolderSlug = "mid", Title = "Mid", CreatedAt = t2, UpdatedAt = t2 });
            await db.SaveChangesAsync();

            var orderedSlugs = await db.Albums
                .AsNoTracking()
                .Where(a => a.HouseholdId == household.Id && a.CreatedAt > t1)
                .OrderByDescending(a => a.CreatedAt)
                .Select(a => a.FolderSlug)
                .ToListAsync();

            Assert.Equal(["new", "mid"], orderedSlugs);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task FileBackedSqlite_ParallelQuotaReservations_NeverExceedQuotaAndNeverHitBusyErrors()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"jb-sqlite-quota-{Guid.NewGuid():N}");
        var dbPath = Path.Combine(tempRoot, "quota.db");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var factory = await CreateMigratedSqliteFactoryAsync($"Data Source={dbPath}");
            var householdId = Guid.CreateVersion7();

            await using (var db = await factory.CreateDbContextAsync())
            {
                db.Households.Add(new Household
                {
                    Id = householdId,
                    Name = "Parallel Quota",
                    StorageQuotaBytes = 1000
                });
                await db.SaveChangesAsync();
            }

            var quotaService = new QuotaService(factory, NullLogger<QuotaService>.Instance);

            var tasks = Enumerable.Range(0, 10)
                .Select(i => quotaService.ReserveForUploadSessionAsync(new UploadSession
                {
                    HouseholdId = householdId,
                    TotalExpectedBytes = 300,
                    TempPath = $"/tmp/up-{i}",
                    Status = UploadSessionStatus.Open,
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
                }))
                .ToArray();

            var results = await Task.WhenAll(tasks);

            Assert.Equal(3, results.Count(r => r.Succeeded));
            Assert.Equal(7, results.Count(r => !r.Succeeded));

            var finalSnapshot = await quotaService.GetUsageAsync(householdId);
            Assert.Equal(900, finalSnapshot.ReservedBytes);
            Assert.Equal(100, finalSnapshot.AvailableBytes);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(tempRoot);
        }
    }

    [Fact]
    public async Task FileBackedSqlite_ParallelProvisioningClaims_AllowExactlyOneWinner()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"jb-sqlite-claim-{Guid.NewGuid():N}");
        var dbPath = Path.Combine(tempRoot, "claim.db");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var factory = await CreateMigratedSqliteFactoryAsync($"Data Source={dbPath}");
            var householdId = Guid.CreateVersion7();
            var userId = Guid.CreateVersion7();

            await using (var db = await factory.CreateDbContextAsync())
            {
                var user = new User { Id = userId, AuthSubject = "sub-1", Email = "u@test.de", DisplayName = "Parent" };
                var household = new Household { Id = householdId, Name = "Claim Family" };
                db.Users.Add(user);
                db.Households.Add(household);
                db.HouseholdMembers.Add(new HouseholdMember { HouseholdId = householdId, UserId = userId, Role = HouseholdRole.Owner });
                await db.SaveChangesAsync();
            }

            var provisioning = new ProvisioningService(
                factory,
                Microsoft.Extensions.Options.Options.Create(new SetupOptions()),
                Microsoft.Extensions.Options.Options.Create(new CloudOptions { PublicBaseUrl = "https://jukepi.example.com" }),
                new DeviceEventBus(NullLogger<DeviceEventBus>.Instance),
                NullLogger<ProvisioningService>.Instance);

            var created = await provisioning.CreateTokenAsync(householdId, userId, "Kinderzimmer", true, true);
            Assert.True(created.Succeeded);
            Assert.NotNull(created.RawToken);

            var claimTasks = Enumerable.Range(0, 8)
                .Select(i => provisioning.ClaimTokenAsync(created.RawToken!, $"hw-{i}", "3.3.1"))
                .ToArray();

            var results = await Task.WhenAll(claimTasks);

            Assert.Equal(1, results.Count(r => r.Succeeded));
            Assert.Equal(7, results.Count(r => !r.Succeeded && r.ErrorCode == "invalid_or_expired_token"));

            await using var verifyDb = await factory.CreateDbContextAsync();
            Assert.Equal(1, await verifyDb.Devices.CountAsync(d => d.HouseholdId == householdId));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(tempRoot);
        }
    }

    private static async Task<IDbContextFactory<AppDbContext>> CreateMigratedSqliteFactoryAsync(string connectionString)
    {
        var services = new ServiceCollection();
        var interceptor = new SqlitePragmaConnectionInterceptor(5000);
        services.AddDbContextFactory<SqliteAppDbContext>(options =>
            options.UseSqlite(connectionString).AddInterceptors(interceptor));
        services.AddSingleton<IDbContextFactory<AppDbContext>>(sp =>
            new SqliteAdapterFactory(sp.GetRequiredService<IDbContextFactory<SqliteAppDbContext>>()));

        var sp = services.BuildServiceProvider();
        await using (var db = await sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
        }

        return sp.GetRequiredService<IDbContextFactory<AppDbContext>>();
    }

    private static async Task<long> ExecuteScalarLongAsync(DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task<string?> ExecuteScalarStringAsync(DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Ignore transient cleanup locks on test teardown.
        }
    }

    private sealed class SqliteAdapterFactory(IDbContextFactory<SqliteAppDbContext> inner)
        : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => inner.CreateDbContext();

        public async Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => await inner.CreateDbContextAsync(cancellationToken);
    }

    private sealed class SqliteBootFactory(string tempRoot, string connectionString)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:Provider"] = "Sqlite",
                    ["Database:AutoMigrate"] = "true",
                    ["Database:SqliteBusyTimeoutMs"] = "5000",
                    ["ConnectionStrings:Default"] = connectionString,
                    ["Auth:Mode"] = "Local",
                    ["Auth:Oidc:Authority"] = "",
                    ["Auth:Oidc:ClientId"] = "",
                    ["Auth:Oidc:ClientSecret"] = "",
                    ["Storage:RootPath"] = Path.Combine(tempRoot, "storage"),
                    ["Storage:DataProtectionKeysPath"] = Path.Combine(tempRoot, "dpkeys")
                });
            });
        }
    }
}
