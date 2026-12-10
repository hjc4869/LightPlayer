#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace LightStudio.MediaLibraryCore.Database;

public sealed class NativeSqliteConnection : IAsyncSqliteConnection
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> DatabaseGates = new(
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly SemaphoreSlim databaseGate;
    private readonly string connectionString;
    private readonly Action<SqliteConnection>? initialize;
    private SqliteConnection? connection;
    private Transaction? transaction;
    private Reader? reader;
    private bool ownsDatabaseGate;
    private bool disposed;

    public NativeSqliteConnection(string connectionString, Action<SqliteConnection>? initialize = null)
    {
        var options = new SqliteConnectionStringBuilder(connectionString);
        databaseGate = options.DataSource is "" or ":memory:"
            ? new SemaphoreSlim(1, 1)
            : DatabaseGates.GetOrAdd(Path.GetFullPath(options.DataSource), static _ => new SemaphoreSlim(1, 1));
        this.connectionString = options.ToString();
        this.initialize = initialize;
    }

    public AsyncSqliteCommand CreateCommand() => new Command(this);
    public long Generation => 0;

    public ValueTask<IAsyncSqliteTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) =>
        RunAsync<IAsyncSqliteTransaction>(() =>
        {
            EnsureNoReader();
            if (transaction is not null)
                throw new InvalidOperationException("A transaction is already active.");
            transaction = new Transaction(this, Connection.BeginTransaction());
            return transaction;
        }, cancellationToken);

    public async ValueTask ExportAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(Path.GetTempPath(), "lightplayer-sqlite-" + Guid.NewGuid().ToString("N"));
        try
        {
            await RunAsync(() =>
            {
                EnsureNoReader();
                if (transaction is not null)
                    throw new InvalidOperationException("Cannot export an uncommitted transaction.");
                using var backup = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = path,
                    Pooling = false,
                }.ToString());
                backup.Open();
                Connection.BackupDatabase(backup);
                return true;
            }, cancellationToken).ConfigureAwait(false);
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await input.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private SqliteConnection Connection
    {
        get
        {
            if (connection is not null)
                return connection;
            var opened = new SqliteConnection(connectionString);
            try
            {
                opened.Open();
                initialize?.Invoke(opened);
                connection = opened;
                return opened;
            }
            catch
            {
                opened.Dispose();
                throw;
            }
        }
    }

    private async ValueTask<TResult> RunAsync<TResult>(Func<TResult> action, CancellationToken cancellationToken,
        bool closing = false)
    {
        await operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (disposed)
            {
                if (closing)
                    return default!;
                throw new ObjectDisposedException(nameof(NativeSqliteConnection));
            }
            if (!ownsDatabaseGate && !closing)
            {
                await databaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                ownsDatabaseGate = true;
            }
            try
            {
                try
                {
                    return await Task.Run(action, cancellationToken).ConfigureAwait(false);
                }
                catch (SqliteException exception) when (exception.SqliteErrorCode == 9 && cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException("SQLite execution was interrupted.", exception, cancellationToken);
                }
            }
            finally
            {
                if (ownsDatabaseGate && transaction is null && reader is null)
                {
                    ownsDatabaseGate = false;
                    databaseGate.Release();
                }
            }
        }
        finally
        {
            operations.Release();
        }
    }

    private void EnsureNoReader()
    {
        if (reader is not null)
            throw new InvalidOperationException("Finish or dispose the active SQLite reader before executing another command.");
    }

    public async ValueTask DisposeAsync()
    {
        await RunAsync(() =>
        {
            try
            {
                reader?.Close();
                transaction?.Native.Dispose();
            }
            finally
            {
                transaction = null;
                connection?.Dispose();
                connection = null;
                disposed = true;
            }
            return true;
        }, CancellationToken.None, closing: true).ConfigureAwait(false);
    }

    private sealed class Command(NativeSqliteConnection owner) : AsyncSqliteCommand
    {
        private SqliteCommand CreateNative()
        {
            owner.EnsureNoReader();
            if (Transaction != owner.transaction)
                throw new InvalidOperationException("The command does not belong to the active SQLite transaction.");
            var command = owner.Connection.CreateCommand();
            command.CommandText = CommandText;
            command.Transaction = owner.transaction?.Native;
            foreach (var parameter in Parameters)
                command.Parameters.AddWithValue(parameter.Key, parameter.Value ?? DBNull.Value);
            return command;
        }

        public override ValueTask<int> ExecuteNonQueryAsync(CancellationToken cancellationToken = default) =>
            owner.RunAsync(() =>
            {
                using var command = CreateNative();
                using var registration = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(owner.Connection.Handle));
                cancellationToken.ThrowIfCancellationRequested();
                return command.ExecuteNonQuery();
            }, cancellationToken);

        public override ValueTask<object?> ExecuteScalarAsync(CancellationToken cancellationToken = default) =>
            owner.RunAsync(() =>
            {
                using var command = CreateNative();
                using var registration = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(owner.Connection.Handle));
                cancellationToken.ThrowIfCancellationRequested();
                return command.ExecuteScalar();
            }, cancellationToken);

        public override ValueTask<IAsyncSqliteReader> ExecuteReaderAsync(CancellationToken cancellationToken = default) =>
            owner.RunAsync<IAsyncSqliteReader>(() =>
            {
                var command = CreateNative();
                try
                {
                    using var registration = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(owner.Connection.Handle));
                    cancellationToken.ThrowIfCancellationRequested();
                    owner.reader = new Reader(owner, command, command.ExecuteReader());
                    return owner.reader;
                }
                catch
                {
                    command.Dispose();
                    throw;
                }
            }, cancellationToken);
    }

    private sealed class Transaction(NativeSqliteConnection owner, SqliteTransaction native) : IAsyncSqliteTransaction
    {
        internal SqliteTransaction Native { get; } = native;

        public async ValueTask CommitAsync(CancellationToken cancellationToken = default)
        {
            await owner.RunAsync(() =>
            {
                if (owner.transaction != this)
                    throw new InvalidOperationException("The transaction is no longer active.");
                owner.EnsureNoReader();
                Native.Commit();
                Native.Dispose();
                owner.transaction = null;
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (owner.transaction != this)
                return;
            await owner.RunAsync(() =>
            {
                if (owner.transaction == this)
                {
                    owner.reader?.Close();
                    try { Native.Dispose(); }
                    finally { owner.transaction = null; }
                }
                return true;
            }, CancellationToken.None, closing: true).ConfigureAwait(false);
        }
    }

    private sealed class Reader(NativeSqliteConnection owner, SqliteCommand command, SqliteDataReader native) : IAsyncSqliteReader
    {
        private readonly Queue<Cell[]> rows = new();
        private readonly Stack<Cell[]> spareRows = new();
        private Cell[] current = [];
        private bool closed;

        public async ValueTask<bool> ReadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rows.Count == 0 && !closed)
            {
                await owner.RunAsync(() =>
                {
                    if (closed)
                        return false;
                    using var registration = cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(owner.Connection.Handle));
                    try
                    {
                        var bytes = 0L;
                        while (rows.Count < 128 && bytes < 1024 * 1024)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (!native.Read())
                            {
                                Close();
                                break;
                            }
                            var values = spareRows.TryPop(out var spare) ? spare : new Cell[native.FieldCount];
                            for (var ordinal = 0; ordinal < values.Length; ordinal++)
                            {
                                values[ordinal] = Cell.Read(native, ordinal);
                                bytes += values[ordinal].Size;
                            }
                            rows.Enqueue(values);
                        }
                    }
                    catch
                    {
                        Close();
                        throw;
                    }
                    return true;
                }, cancellationToken).ConfigureAwait(false);
            }
            if (!rows.TryDequeue(out var row))
                return false;
            if (current.Length > 0)
                spareRows.Push(current);
            current = row;
            return true;
        }

        public bool IsDBNull(int ordinal) => current[ordinal].IsDBNull;
        public string GetString(int ordinal) => (string)current[ordinal].Value;
        public int GetInt32(int ordinal) => current[ordinal].ToInt32();
        public long GetInt64(int ordinal) => current[ordinal].ToInt64();
        public double GetDouble(int ordinal) => current[ordinal].ToDouble();
        public float GetFloat(int ordinal) => current[ordinal].ToSingle();

        internal void Close()
        {
            if (closed)
                return;
            closed = true;
            try { native.Dispose(); }
            finally
            {
                command.Dispose();
                owner.reader = null;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (closed)
            {
                rows.Clear();
                spareRows.Clear();
                current = [];
                return;
            }
            await owner.RunAsync(() =>
            {
                Close();
                rows.Clear();
                spareRows.Clear();
                current = [];
                return true;
            }, CancellationToken.None, closing: true).ConfigureAwait(false);
        }
    }

    /// <summary>One buffered column value, with integers and reals stored unboxed.</summary>
    private readonly struct Cell(object tag, long bits)
    {
        private static readonly object IntegerTag = new();
        private static readonly object RealTag = new();

        private bool IsInteger => ReferenceEquals(tag, IntegerTag);
        private bool IsReal => ReferenceEquals(tag, RealTag);
        private double Real => BitConverter.Int64BitsToDouble(bits);

        /// <summary>The value as <see cref="SqliteDataReader.GetValue"/> returns it.</summary>
        public object Value => IsInteger ? bits : IsReal ? Real : tag;
        public long Size => tag is string text ? text.Length * 2L : tag is byte[] blob ? blob.Length : 8;
        public bool IsDBNull => tag is DBNull;

        public int ToInt32() => IsInteger ? Convert.ToInt32(bits)
            : IsReal ? Convert.ToInt32(Real) : Convert.ToInt32(tag, CultureInfo.InvariantCulture);
        public long ToInt64() => IsInteger ? bits
            : IsReal ? Convert.ToInt64(Real) : Convert.ToInt64(tag, CultureInfo.InvariantCulture);
        public double ToDouble() => IsInteger ? bits
            : IsReal ? Real : Convert.ToDouble(tag, CultureInfo.InvariantCulture);
        public float ToSingle() => IsInteger ? bits
            : IsReal ? (float)Real : Convert.ToSingle(tag, CultureInfo.InvariantCulture);

        public static Cell Read(SqliteDataReader reader, int ordinal)
        {
            if (reader.IsDBNull(ordinal))
                return new Cell(DBNull.Value, 0);
            var type = reader.GetFieldType(ordinal);
            if (type == typeof(string))
                return new Cell(reader.GetString(ordinal), 0);
            if (type == typeof(long))
                return new Cell(IntegerTag, reader.GetInt64(ordinal));
            if (type == typeof(double))
                return new Cell(RealTag, BitConverter.DoubleToInt64Bits(reader.GetDouble(ordinal)));
            return new Cell(reader.GetValue(ordinal), 0);
        }
    }
}
