using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Homespool.Host.Test;

/// <summary>
/// Runs another request's write at an exact point in the one under test: as its transaction opens, or
/// as it reads an account. Each runs once, and only from when it is set, so a test arranges with the
/// same context and then sets the race.
/// </summary>
/// <remarks>
/// The rival has to write through a context of its own, over the same file. One sharing the context
/// under test would update the very entities whose staleness is the point.
/// </remarks>
internal sealed class RivalWrite : IDbTransactionInterceptor, IDbCommandInterceptor
{
    /// <summary>
    /// Runs before the transaction takes the write lock - the last moment another writer can commit
    /// ahead of it.
    /// </summary>
    public Func<Task>? BeforeTransaction { get; set; }

    /// <summary>Runs before the first query for an account.</summary>
    public Func<Task>? BeforeAccountRead { get; set; }

    public async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
                                                                                       TransactionStartingEventData eventData,
                                                                                       InterceptionResult<DbTransaction> result,
                                                                                       CancellationToken cancellationToken = default)
    {
        if (BeforeTransaction is Func<Task> rival)
        {
            BeforeTransaction = null;
            await rival();
        }

        return result;
    }

    public async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
                                                                                  CommandEventData eventData,
                                                                                  InterceptionResult<DbDataReader> result,
                                                                                  CancellationToken cancellationToken = default)
    {
        if (BeforeAccountRead is Func<Task> rival && command.CommandText.Contains("FROM \"AspNetUsers\"", StringComparison.Ordinal))
        {
            BeforeAccountRead = null;
            await rival();
        }

        return result;
    }
}
