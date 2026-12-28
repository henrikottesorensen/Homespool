using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Homespool.Host.Test;

/// <summary>
/// The commands Entity Framework runs against one database file while this is alive, whichever context
/// runs them.
/// </summary>
/// <remarks>
/// <para>
/// <b>Start it before the context it is to hear runs anything.</b> A context that found nobody
/// listening does not look again for a second, and its commands in between go unheard.
/// </para>
/// <para>
/// Listens to Entity Framework's diagnostics rather than adding an interceptor, because the contexts a
/// test cares about are often built inside a rig that offers no way to add one. Every context in the
/// process is heard, tests running at the same time included, so a command counts only if its
/// connection is on the file asked for.
/// </para>
/// </remarks>
internal sealed class SeenCommands : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private readonly string _databasePath;
    private readonly ConcurrentQueue<SeenCommand> _seen = new();
    private readonly ConcurrentQueue<IDisposable> _subscriptions = new();
    private IDisposable? _allListeners;

    private SeenCommands(string databasePath)
    {
        _databasePath = databasePath;
    }

    /// <summary>What has been run so far, oldest first.</summary>
    public IReadOnlyList<SeenCommand> All => [.. _seen];

    /// <summary>Starts listening. Dispose it to stop.</summary>
    public static SeenCommands On(string databasePath)
    {
        SeenCommands commands = new(databasePath);
        commands._allListeners = DiagnosticListener.AllListeners.Subscribe(commands);

        return commands;
    }

    public void OnNext(DiagnosticListener value)
    {
        if (value.Name == DbLoggerCategory.Name)
        {
            _subscriptions.Enqueue(value.Subscribe(this));
        }
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (value.Value is CommandEventData data &&
            value.Key == RelationalEventId.CommandExecuting.Name &&
            IsOnTheFile(data.Command.Connection))
        {
            _seen.Enqueue(new SeenCommand(data.Command.CommandText,
                                          data.Command.Parameters
                                              .Cast<DbParameter>()
                                              .ToDictionary(parameter => parameter.ParameterName,
                                                            parameter => parameter.Value)));
        }
    }

    // From the connection string: an open connection's own DataSource is the path SQLite resolved,
    // which is another spelling wherever the temporary directory is behind a link.
    private bool IsOnTheFile(DbConnection? connection)
    {
        return connection is SqliteConnection &&
               new SqliteConnectionStringBuilder(connection.ConnectionString).DataSource == _databasePath;
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void Dispose()
    {
        // First, and without a lock of our own. Listeners are announced under the lock this takes, so
        // once it returns none is being announced to us and none will be, and the queue is complete. A
        // lock held here and in OnNext would be taken in the opposite order there, and could deadlock.
        _allListeners?.Dispose();

        while (_subscriptions.TryDequeue(out IDisposable? subscription))
        {
            subscription.Dispose();
        }
    }
}
