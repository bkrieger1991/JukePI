using JukePI.WebApp.Data;
using JukePI.WebApp.Data.Entities;
using JukePI.WebApp.Options;
using JukePI.WebApp.Realtime;
using JukePI.WebApp.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace JukePI.WebApp.Test;

/// <summary>
/// PostgreSQL provider integration tests executed in CI (or locally when JUKEPI_TEST_POSTGRES_CONNECTION is set).
/// </summary>
[Trait("Category", "Postgres")]
public sealed class PostgresProviderTests
{
    private const string ConnectionEnvVar = "JUKEPI_TEST_POSTGRES_CONNECTION";

    [Fact]
    public async Task PostgresMigrations_Constraints_Concurrency_AndClaim_Succeed()
    {
        var baseConnectionString = Environment.GetEnvironmentVariable(ConnectionEnvVar);
        if (string.IsNullOrWhiteSpace(baseConnectionString))
        {
            // No external PostgreSQL instance configured locally; CI runs this suite against a postgres service container.
            return;
        }

        var testDbName = $"jukepi_test_{Guid.NewGuid():N}";
        var adminBuilder = new NpgsqlConnectionStringBuilder(baseConnectionString);
        var testBuilder = new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            Database = testDbName
        };

        await using (var adminConn = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            await adminConn.OpenAsync();
            await using var createCmd = adminConn.CreateCommand();
            createCmd.CommandText = $"CREATE DATABASE \"{testDbName}\";";
            await createCmd.ExecuteNonQueryAsync();
        }

        try
        {
            var services = new ServiceCollection();
            services.AddDbContextFactory<AppDbContext>(options =>
                options.UseNpgsql(testBuilder.ConnectionString));
            await using var sp = services.BuildServiceProvider();
            var factory = sp.GetRequiredService<IDbContextFactory<AppDbContext>>();

            await using (var db = await factory.CreateDbContextAsync())
            {
                await db.Database.MigrateAsync();

                var household = new Household { Name = "Postgres Familie", StorageQuotaBytes = 1000 };
                var user = new User { AuthSubject = "pg|owner", Email = "pg@test.de", DisplayName = "PG Owner" };
                var device = new Device { Household = household, Name = "PG Box", TokenHash = "pg-dev-hash" };
                var album1 = new Album { Household = household, FolderSlug = "pg-a1", Title = "PG 1" };
                var album2 = new Album { Household = household, FolderSlug = "pg-a2", Title = "PG 2" };
                var album3 = new Album { Household = household, FolderSlug = "pg-a3", Title = "PG 3" };
                var album4 = new Album { Household = household, FolderSlug = "pg-a4", Title = "PG 4" };

                db.AddRange(household, user, device, album1, album2, album3, album4);
                db.HouseholdMembers.Add(new HouseholdMember { Household = household, User = user, Role = HouseholdRole.Owner });
                db.DeviceAlbums.AddRange(
                    new DeviceAlbum { Device = device, Album = album1, TagId = string.Empty },
                    new DeviceAlbum { Device = device, Album = album2, TagId = string.Empty },
                    new DeviceAlbum { Device = device, Album = album3, TagId = "1234567890" });
                await db.SaveChangesAsync();

                // Duplicate non-empty TagId on same device must fail.
                db.DeviceAlbums.Add(new DeviceAlbum { DeviceId = device.Id, AlbumId = album4.Id, TagId = "1234567890" });
                await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
                db.ChangeTracker.Clear();

                // Atomic quota concurrency check.
                var quotaService = new QuotaService(factory, NullLogger<QuotaService>.Instance);
                var quotaResults = await Task.WhenAll(Enumerable.Range(0, 6).Select(i =>
                    quotaService.ReserveForUploadSessionAsync(new UploadSession
                    {
                        HouseholdId = household.Id,
                        TotalExpectedBytes = 300,
                        TempPath = $"/tmp/pg-{i}",
                        Status = UploadSessionStatus.Open,
                        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
                    })));
                Assert.Equal(3, quotaResults.Count(r => r.Succeeded));

                // Atomic provisioning claim check.
                var provisioning = new ProvisioningService(
                    factory,
                    Microsoft.Extensions.Options.Options.Create(new SetupOptions()),
                    Microsoft.Extensions.Options.Options.Create(new CloudOptions { PublicBaseUrl = "https://jukepi.example.com" }),
                    new DeviceEventBus(NullLogger<DeviceEventBus>.Instance),
                    NullLogger<ProvisioningService>.Instance);

                var token = await provisioning.CreateTokenAsync(household.Id, user.Id, "PG Kinderzimmer", true, true);
                Assert.True(token.Succeeded);

                var claims = await Task.WhenAll(Enumerable.Range(0, 5)
                    .Select(i => provisioning.ClaimTokenAsync(token.RawToken!, $"pg-hw-{i}", "3.3.1")));
                Assert.Equal(1, claims.Count(c => c.Succeeded));
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var adminConn = new NpgsqlConnection(adminBuilder.ConnectionString);
            await adminConn.OpenAsync();
            await using var dropCmd = adminConn.CreateCommand();
            dropCmd.CommandText = $"DROP DATABASE IF EXISTS \"{testDbName}\" WITH (FORCE);";
            await dropCmd.ExecuteNonQueryAsync();
        }
    }
}
