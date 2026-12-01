using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace JukePI.WebApp.Data;

public sealed class SqliteAppDbContextFactory : IDesignTimeDbContextFactory<SqliteAppDbContext>
{
    public SqliteAppDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        if (string.IsNullOrWhiteSpace(connectionString) ||
            !connectionString.Contains("Data Source=", StringComparison.OrdinalIgnoreCase))
        {
            connectionString = "Data Source=jukepi-design.db";
        }

        var optionsBuilder = new DbContextOptionsBuilder<SqliteAppDbContext>();
        optionsBuilder.UseSqlite(connectionString);

        return new SqliteAppDbContext(optionsBuilder.Options);
    }
}
