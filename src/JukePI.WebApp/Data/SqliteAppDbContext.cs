using Microsoft.EntityFrameworkCore;

namespace JukePI.WebApp.Data;

/// <summary>
/// SQLite-specific DbContext variant carrying its own EF Core migration history and model snapshot.
/// </summary>
public sealed class SqliteAppDbContext(DbContextOptions<SqliteAppDbContext> options) : AppDbContext(options)
{
}
