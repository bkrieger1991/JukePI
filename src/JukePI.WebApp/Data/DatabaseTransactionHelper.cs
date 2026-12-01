using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace JukePI.WebApp.Data;

/// <summary>
/// Starts database write transactions using BEGIN IMMEDIATE on SQLite so write locks are acquired upfront.
/// </summary>
public static class DatabaseTransactionHelper
{
    public static async Task<WriteTransactionScope> BeginWriteTransactionAsync(
        AppDbContext db,
        CancellationToken cancellationToken = default)
    {
        if (db.Database.IsSqlite() && db.Database.GetDbConnection() is SqliteConnection sqliteConnection)
        {
            if (sqliteConnection.State != ConnectionState.Open)
            {
                await db.Database.OpenConnectionAsync(cancellationToken);
            }

            // deferred: false issues BEGIN IMMEDIATE, preventing mid-transaction SQLITE_BUSY upgrades.
            var rawTx = sqliteConnection.BeginTransaction(deferred: false);
            try
            {
                var efTx = await db.Database.UseTransactionAsync(rawTx, cancellationToken)
                    ?? throw new InvalidOperationException("Failed to attach SQLite immediate transaction to DbContext.");
                return new WriteTransactionScope(efTx, rawTx);
            }
            catch
            {
                await rawTx.DisposeAsync();
                throw;
            }
        }

        var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        return new WriteTransactionScope(transaction, rawTransaction: null);
    }
}

public sealed class WriteTransactionScope : IAsyncDisposable
{
    private readonly IDbContextTransaction _efTransaction;
    private readonly DbTransaction? _rawTransaction;

    internal WriteTransactionScope(IDbContextTransaction efTransaction, DbTransaction? rawTransaction)
    {
        _efTransaction = efTransaction;
        _rawTransaction = rawTransaction;
    }

    public Task CommitAsync(CancellationToken cancellationToken = default)
        => _efTransaction.CommitAsync(cancellationToken);

    public Task RollbackAsync(CancellationToken cancellationToken = default)
        => _efTransaction.RollbackAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _efTransaction.DisposeAsync();
        if (_rawTransaction is not null)
        {
            await _rawTransaction.DisposeAsync();
        }
    }
}
