using System.Globalization;
using AutoSourcarr.Core.Settings;
using Microsoft.Data.Sqlite;

namespace AutoSourcarr.Core.Persistence;

/// <summary>Existing two-file SQLite storage with explicit transaction ownership.</summary>
public sealed class SqliteDatabase : IDisposable
{
    private readonly ReaderWriterLockSlim _admission = new(LockRecursionPolicy.SupportsRecursion);
    private readonly ThreadLocal<Dictionary<DatabaseFile, DatabaseSession>> _sessions = new(() => []);
    private readonly ThreadLocal<SynchronousReturnBoundary?> _returns = new();
    // 0.6.0: one writer per database file inside this process. A writer waits here for its turn before BEGIN IMMEDIATE
    // instead of failing with "database is locked" when another write lasts longer than the busy timeout; the busy
    // timeout stays the guard against other processes. Sessions are bound to one thread, so the holder is that thread.
    private readonly SemaphoreSlim _catalogWriter = new(1, 1), _originsWriter = new(1, 1);
    private readonly AutoSourcarrSettings _settings;
    private DatabasePaths _paths;
    private bool _disposed;

    public SqliteDatabase(AutoSourcarrSettings settings)
    {
        _settings = settings;
        _paths = DatabasePaths.Resolve(settings);
    }

    /// <summary>0.6.0: with paths the start already resolved (after it recovered an interrupted database swap).</summary>
    public SqliteDatabase(AutoSourcarrSettings settings, DatabasePaths paths)
    {
        _settings = settings;
        _paths = paths;
    }

    public DatabasePaths Paths => _paths;

    /// <summary>Tests only this physical thread's session ownership. A nested
    /// savepoint is not an outer commit and cannot acknowledge a durable cursor.</summary>
    public bool HasCurrentThreadSession(DatabaseFile file)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _sessions.IsValueCreated && _sessions.Value!.ContainsKey(file);
    }

    /// <summary>Verifies an actual current session of this database and file;
    /// a gate or another instance's session alone cannot supply that authority.</summary>
    public bool IsCurrentThreadSession(DatabaseFile file, DatabaseSession session)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _sessions.IsValueCreated && _sessions.Value!.TryGetValue(file, out var current)
            && ReferenceEquals(current, session);
    }

    public T Read<T>(DatabaseFile file, Func<DatabaseSession, T> operation) => Run(file, operation, write: false);
    public T Write<T>(DatabaseFile file, Func<DatabaseSession, T> operation) => Run(file, operation, write: true);
    /// <summary>0.6.0: as <see cref="Write{T}(DatabaseFile, Func{DatabaseSession, T})"/>; the wait for the file's writer turn ends when the token is cancelled.</summary>
    public T Write<T>(DatabaseFile file, Func<DatabaseSession, T> operation, CancellationToken cancellationToken) => Run(file, operation, write: true, cancellationToken);

    /// <summary>0.6.0: the longest a writer waits for its turn. After it the write goes on without the turn and the busy
    /// timeout decides, as before 0.6.0: a lock-order mistake (two threads each holding what the other needs) then ends
    /// in an error instead of hanging for ever.</summary>
    public TimeSpan WriterWait { get; init; } = TimeSpan.FromMinutes(10);

    public T Quiescent<T>(Func<DatabasePaths, T> operation, TimeSpan? timeout = null)
    {
        DatabaseSession.CheckSynchronousResult<T>();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_admission.TryEnterWriteLock(timeout ?? TimeSpan.FromSeconds(30)))
            throw new TimeoutException("Database work has not drained; storage remains unchanged.");
        var previous = _returns.Value;
        var boundary = previous ?? new SynchronousReturnBoundary();
        _returns.Value = boundary;
        T result = default!; Exception? failure = null;
        try
        {
            DatabaseSession.ThrowFailure(boundary.Failure);
            ClearPools();
            result = operation(_paths);
            boundary.Observe(result);
        }
        catch (Exception error) { failure = error; }
        finally
        {
            DatabaseSession.AttemptCleanup(ref failure, _admission.ExitWriteLock);
            boundary.RememberFailure(failure);
            failure = boundary.Failure ?? failure;
            DatabaseSession.AttemptCleanup(ref failure, () => _returns.Value = previous);
        }
        DatabaseSession.ThrowFailure(failure);
        return result;
    }

    internal SqliteConnection Open(DatabaseFile file, bool initialize = false)
    {
        var path = file == DatabaseFile.Catalog ? _paths.Catalog : _paths.Origins;
        var timeout = Math.Max(1, (int)Math.Ceiling(Math.Max(250, _settings.SqliteBusyTimeoutMs) / 1000.0));
        var connection = new SqliteConnection(ConnectionString(path, initialize));
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandTimeout = timeout;
            command.CommandText = string.Create(CultureInfo.InvariantCulture, $"""
                PRAGMA foreign_keys=ON;
                PRAGMA busy_timeout={Math.Max(250, _settings.SqliteBusyTimeoutMs)};
                PRAGMA synchronous=NORMAL;
                PRAGMA temp_store=MEMORY;
                PRAGMA cache_size={-Math.Max(4, _settings.SqliteCacheMb) * 1024L};
                PRAGMA mmap_size=268435456;
                """);
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal void SwitchPaths(DatabasePaths paths)
    {
        if (!_admission.IsWriteLockHeld)
            throw new InvalidOperationException("Database relocation requires a drained storage lease.");
        _paths = paths;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        Quiescent(_ => { _disposed = true; return 0; });
        _sessions.Dispose();
        _returns.Dispose();
        _catalogWriter.Dispose(); _originsWriter.Dispose();
        _admission.Dispose();
    }

    private T Run<T>(DatabaseFile file, Func<DatabaseSession, T> operation, bool write, CancellationToken cancellationToken = default)
    {
        DatabaseSession.CheckSynchronousResult<T>();
        ObjectDisposedException.ThrowIf(_disposed, this);
        _admission.EnterReadLock();
        var previous = _returns.Value;
        var boundary = previous ?? new SynchronousReturnBoundary();
        _returns.Value = boundary;
        T result = default!; Exception? failure = null;
        SqliteConnection? connection = null; DatabaseSession? session = null;
        var registered = false; SemaphoreSlim? writer = null;
        try
        {
            DatabaseSession.ThrowFailure(boundary.Failure);
            if (_sessions.Value!.TryGetValue(file, out var nested))
            {
                // 0.6.0: a write nested in a write is a savepoint of the transaction that already has the turn. A write
                // nested in a read takes the turn once; its transaction lasts until that read ends, so the read's own
                // frame gives the turn back (never this nested one).
                if (write && !nested.CanWrite && !nested.WriterAsked)
                {
                    nested.WriterAsked = true;
                    nested.Writer = EnterWriter(file, cancellationToken);
                }
                result = write && !nested.CanWrite ? nested.WithWrites(operation) : nested.Savepoint(operation);
            }
            else
            {
                if (write) writer = EnterWriter(file, cancellationToken);
                connection = Open(file);
                session = new DatabaseSession(connection, write, Math.Max(1,
                    (int)Math.Ceiling(Math.Max(250, _settings.SqliteBusyTimeoutMs) / 1000.0)), boundary);
                _sessions.Value.Add(file, session); registered = true;
                result = operation(session);
                session.CheckReturnedResult(result);
            }
        }
        catch (Exception error) { failure = error; }
        finally
        {
            if (session is not null)
            {
                DatabaseSession.AttemptCleanup(ref failure, () => session.Finish(success: failure is null));
                writer ??= session.Writer;
                if (registered) DatabaseSession.AttemptCleanup(ref failure, () => _sessions.Value!.Remove(file));
            }
            if (connection is not null) DatabaseSession.AttemptCleanup(ref failure, connection.Dispose);
            if (writer is not null) DatabaseSession.AttemptCleanup(ref failure, () => writer.Release());
            DatabaseSession.AttemptCleanup(ref failure, _admission.ExitReadLock);
            boundary.RememberFailure(failure);
            failure = boundary.Failure ?? failure;
            DatabaseSession.AttemptCleanup(ref failure, () => _returns.Value = previous);
        }
        // This is a synchronous resource boundary, not an awaitable work owner.
        // The scheduler/caller joins a captured completion only after this unwind.
        DatabaseSession.ThrowFailure(failure);
        return result;
    }

    /// <summary>Returns the semaphore when the turn was taken, null when the wait ran out (the busy timeout then decides).</summary>
    private SemaphoreSlim? EnterWriter(DatabaseFile file, CancellationToken cancellationToken)
    {
        var writer = file == DatabaseFile.Catalog ? _catalogWriter : _originsWriter;
        return writer.Wait(WriterWait, cancellationToken) ? writer : null;
    }

    private void ClearPools()
    {
        foreach (var path in new[] { _paths.Catalog, _paths.Origins })
        {
            foreach (var initialize in new[] { false, true })
            {
                using var connection = new SqliteConnection(ConnectionString(path, initialize));
                SqliteConnection.ClearPool(connection);
            }
        }
    }

    private string ConnectionString(string path, bool initialize) => new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = initialize ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
        ForeignKeys = true,
        DefaultTimeout = Math.Max(1, (int)Math.Ceiling(Math.Max(250, _settings.SqliteBusyTimeoutMs) / 1000.0)),
        Pooling = true
    }.ToString();
}
