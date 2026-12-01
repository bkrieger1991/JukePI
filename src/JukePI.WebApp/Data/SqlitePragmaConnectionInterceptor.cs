using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace JukePI.WebApp.Data;

/// <summary>
/// Configures SQLite connection pragmas (foreign keys, busy timeout, and WAL mode for file-backed DBs).
/// </summary>
public sealed class SqlitePragmaConnectionInterceptor : DbConnectionInterceptor
{
    private readonly int _busyTimeoutMs;

    public SqlitePragmaConnectionInterceptor(int busyTimeoutMs = 5000)
    {
        if (busyTimeoutMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(busyTimeoutMs), "SqliteBusyTimeoutMs cannot be negative.");
        }

        _busyTimeoutMs = busyTimeoutMs;
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        if (connection is not SqliteConnection sqliteConnection)
        {
            return;
        }

        using var command = sqliteConnection.CreateCommand();
        command.CommandText = BuildPragmaSql(sqliteConnection);
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (connection is not SqliteConnection sqliteConnection)
        {
            return;
        }

        await using var command = sqliteConnection.CreateCommand();
        command.CommandText = BuildPragmaSql(sqliteConnection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private string BuildPragmaSql(SqliteConnection connection)
    {
        var sql = $"PRAGMA foreign_keys = ON; PRAGMA busy_timeout = {_busyTimeoutMs};";
        if (IsFileBackedConnection(connection))
        {
            sql += " PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;";
        }

        return sql;
    }

    private static bool IsFileBackedConnection(SqliteConnection connection)
    {
        var builder = new SqliteConnectionStringBuilder(connection.ConnectionString);
        if (builder.Mode == SqliteOpenMode.Memory)
        {
            return false;
        }

        var dataSource = (builder.DataSource ?? string.Empty).Trim();
        return !string.IsNullOrEmpty(dataSource) &&
               !string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase);
    }
}
