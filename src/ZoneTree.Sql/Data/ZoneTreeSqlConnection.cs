using System.Data;
using System.Data.Common;

namespace ZoneTree.Sql;

/// <summary>
/// Shares one open database per path inside the process, counted by reference.
/// </summary>
internal static class DatabaseRegistry
{
  sealed class Entry
  {
    public ZoneTreeSqlDatabase Database;
    public int References;
    public bool Pooling;
  }

  static readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

  static readonly object gate = new();

  static DatabaseRegistry()
  {
    AppDomain.CurrentDomain.ProcessExit += (_, _) => ClearAll(force: true);
  }

  public static ZoneTreeSqlDatabase Acquire(string key, Func<ZoneTreeSqlDatabase> open, bool pooling)
  {
    lock (gate)
    {
      if (!entries.TryGetValue(key, out var entry))
      {
        entry = new Entry { Database = open(), Pooling = pooling };
        entries[key] = entry;
      }
      ++entry.References;
      return entry.Database;
    }
  }

  public static void Release(string key)
  {
    lock (gate)
    {
      if (!entries.TryGetValue(key, out var entry))
        return;
      if (--entry.References > 0 || entry.Pooling)
        return;
      entries.Remove(key);
      entry.Database.Dispose();
    }
  }

  public static void ClearAll(bool force)
  {
    lock (gate)
    {
      foreach (var (key, entry) in entries.ToList())
      {
        if (entry.References == 0 || force)
        {
          entries.Remove(key);
          entry.Database.Dispose();
        }
      }
    }
  }
}

/// <summary>
/// An ADO.NET connection to a ZoneTree.Sql database.
/// </summary>
public sealed partial class ZoneTreeSqlConnection : DbConnection
{
  string connectionString = "";

  ConnectionState state = ConnectionState.Closed;

  string registryKey;

  ZoneTreeSqlDatabase privateDatabase;

  internal ZoneTreeSqlSession Session { get; private set; }

  // SQL and NativeSession can end a transaction without going through
  // the provider. A later BEGIN must never revive the old handle.
  internal ZoneTreeSqlTransaction Transaction
  {
    get
    {
      if (field != null && field.Version != Session.TransactionVersion)
        field = null;
      return field;
    }
    private set;
  }

  /// <summary>Creates a closed connection with no connection string.</summary>
  public ZoneTreeSqlConnection()
  {
  }

  /// <summary>Creates a closed connection with a connection string (<see cref="ZoneTreeSqlConnectionStringBuilder"/> lists its keys).</summary>
  public ZoneTreeSqlConnection(string connectionString)
  {
    ConnectionString = connectionString;
  }

  /// <summary>Disposes the pooled databases that no connection uses.</summary>
  public static void ClearAllPools() => DatabaseRegistry.ClearAll(force: false);

  /// <summary>
  /// The connection string (<see cref="ZoneTreeSqlConnectionStringBuilder"/> lists its keys). It cannot
  /// change while the connection is open.
  /// </summary>
  public override string ConnectionString
  {
    get => connectionString;
    set
    {
      if (state != ConnectionState.Closed)
        throw new InvalidOperationException("The connection string cannot change while the connection is open.");
      connectionString = value ?? "";
    }
  }

  /// <summary>Always "main": a connection has one database.</summary>
  public override string Database => "main";

  /// <summary>The Data Source of the connection string: a directory, a file or a memory name.</summary>
  public override string DataSource => new ZoneTreeSqlConnectionStringBuilder(connectionString).DataSource;

  /// <summary>The version of the ZoneTree.Sql assembly.</summary>
  public override string ServerVersion => typeof(ZoneTreeSqlConnection).Assembly.GetName().Version?.ToString() ?? "0";

  /// <inheritdoc/>
  public override ConnectionState State => state;

  /// <summary>The session behind this connection, for the native API.</summary>
  public ZoneTreeSqlSession NativeSession => Session ?? throw new InvalidOperationException("The connection is not open.");

  /// <summary>
  /// The background work of the connection's database: <see cref="ZoneTreeSqlDatabase.Maintenance"/>. Connections
  /// to one database share it.
  /// </summary>
  public ZoneTreeSqlMaintenance Maintenance => NativeSession.Database.Maintenance;

  /// <summary>
  /// Opens a session on the database the connection string names. Connections in the process
  /// share one open database per path; it closes with the last of them unless Pooling keeps it
  /// open. ":memory:" opens a new in-memory database for this connection alone.
  /// </summary>
  public override void Open()
  {
    if (state == ConnectionState.Open)
      return;
    var builder = new ZoneTreeSqlConnectionStringBuilder(connectionString);
    var source = builder.DataSource;
    if (string.IsNullOrEmpty(source))
      throw new InvalidOperationException("The connection string has no Data Source.");
    var options = new ZoneTreeSqlOptions
    {
      Synchronous = builder.Synchronous,
      WriteConcurrency = builder.WriteConcurrency,
      BusyTimeout = TimeSpan.FromSeconds(builder.BusyTimeout),
      ForeignKeys = builder.ForeignKeys,
      OutOfRowThreshold = builder.OutOfRowThreshold,
      QueryMemoryLimit = Math.Max(0, builder.QueryMemoryLimit),
      TempDirectory = builder.TempDirectory,
    };
    // Connections to a path share one database, so read-only is the session's, as it is a
    // connection's in SQLite: a writing connection may share the database with it.
    var readOnly = builder.Mode == ZoneTreeSqlOpenMode.ReadOnly;
    ZoneTreeSqlDatabase database;
    var memory = source == ":memory:" || builder.Mode == ZoneTreeSqlOpenMode.Memory;
    if (memory && (source == ":memory:" || builder.Cache == ZoneTreeSqlCacheMode.Private))
    {
      options.InMemory = true;
      privateDatabase = ZoneTreeSqlDatabase.Open(options);
      database = privateDatabase;
    }
    else if (memory)
    {
      options.InMemory = true;
      registryKey = "memory:" + source;
      database = DatabaseRegistry.Acquire(registryKey, () => ZoneTreeSqlDatabase.Open(options), pooling: false);
    }
    else
    {
      // One database per path, however it is spelled: a trailing separator names the same directory.
      var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
      options.SingleFile = builder.SingleFile || File.Exists(path);
      if (builder.Mode == ZoneTreeSqlOpenMode.ReadWrite && !(options.SingleFile ? File.Exists(path) : Directory.Exists(path)))
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.CantOpen, $"unable to open database: {path}");
      // Read-only creates nothing.
      if (readOnly && !Storage.Store.Exists(path))
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.CantOpen, $"unable to open database: {path}");
      options.DataDirectory = path;
      registryKey = "file:" + path;
      database = DatabaseRegistry.Acquire(registryKey, () => ZoneTreeSqlDatabase.Open(options), builder.Pooling);
    }
    Session = database.OpenSession();
    Session.ReadOnly = readOnly;
    Session.Synchronous = builder.Synchronous;
    Session.BusyTimeout = ZoneTreeSqlSession.WithinBusyTimeoutRange(options.BusyTimeout);
    Session.ForeignKeys = options.ForeignKeys;
    if (builder.ContainsKey("Query Memory Limit") || builder.ContainsKey("QueryMemoryLimit"))
      Session.QueryMemoryLimit = options.QueryMemoryLimit;
    state = ConnectionState.Open;
    OnStateChange(new StateChangeEventArgs(ConnectionState.Closed, ConnectionState.Open));
  }

  /// <summary>
  /// Rolls back the connection's open transaction, ends its session, and releases its database:
  /// a database no other connection uses closes, unless Pooling keeps it open.
  /// </summary>
  public override void Close()
  {
    if (state == ConnectionState.Closed)
      return;
    Transaction?.Dispose();
    Transaction = null;
    Session?.Dispose();
    Session = null;
    if (privateDatabase != null)
    {
      privateDatabase.Dispose();
      privateDatabase = null;
    }
    else if (registryKey != null)
    {
      DatabaseRegistry.Release(registryKey);
      registryKey = null;
    }
    state = ConnectionState.Closed;
    OnStateChange(new StateChangeEventArgs(ConnectionState.Open, ConnectionState.Closed));
  }

  /// <summary>Not supported: a connection has one database. Throws <see cref="NotSupportedException"/>.</summary>
  public override void ChangeDatabase(string databaseName) =>
      throw new NotSupportedException("A ZoneTree.Sql connection has one database.");

  /// <inheritdoc/>
  protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => BeginTransaction(isolationLevel);

  /// <summary>Begins a serializable transaction.</summary>
  public new ZoneTreeSqlTransaction BeginTransaction() => BeginTransaction(IsolationLevel.Unspecified);

  /// <summary>
  /// Begins a transaction. <see cref="IsolationLevel.Snapshot"/> runs it under snapshot isolation;
  /// every other level runs it serializable, at least as strict as asked. A connection has one
  /// transaction at a time.
  /// </summary>
  public new ZoneTreeSqlTransaction BeginTransaction(IsolationLevel isolationLevel)
  {
    if (state != ConnectionState.Open)
      throw new InvalidOperationException("The connection is not open.");
    if (Session.InTransaction)
      throw new InvalidOperationException("The connection already has a transaction.");
    var snapshot = isolationLevel is IsolationLevel.Snapshot or IsolationLevel.RepeatableRead or IsolationLevel.ReadCommitted or IsolationLevel.ReadUncommitted;
    Session.Begin(new Parsing.BeginStatement { Snapshot = snapshot && isolationLevel == IsolationLevel.Snapshot });
    Transaction = new ZoneTreeSqlTransaction(this, isolationLevel == IsolationLevel.Unspecified ? IsolationLevel.Serializable : isolationLevel);
    return Transaction;
  }

  /// <summary>Creates a command on this connection, in its open transaction.</summary>
  public new ZoneTreeSqlCommand CreateCommand() => new() { Connection = this, Transaction = Transaction };

  /// <inheritdoc/>
  protected override DbCommand CreateDbCommand() => CreateCommand();

  /// <inheritdoc/>
  protected override DbProviderFactory DbProviderFactory => ZoneTreeSqlFactory.Instance;

  /// <inheritdoc/>
  public override bool CanCreateBatch => true;

  /// <inheritdoc/>
  protected override DbBatch CreateDbBatch() => new ZoneTreeSqlBatch(this);

  /// <summary>Creates a batch on this connection.</summary>
  public new ZoneTreeSqlBatch CreateBatch() => new(this);

  /// <inheritdoc/>
  protected override void Dispose(bool disposing)
  {
    if (disposing)
      Close();
    base.Dispose(disposing);
  }
}

/// <summary>A transaction of a <see cref="ZoneTreeSqlConnection"/>. Disposing it before it commits rolls it back.</summary>
public sealed class ZoneTreeSqlTransaction : DbTransaction
{
  ZoneTreeSqlConnection connection;

  readonly IsolationLevel isolationLevel;

  internal long Version { get; }

  internal ZoneTreeSqlTransaction(ZoneTreeSqlConnection connection, IsolationLevel isolationLevel)
  {
    this.connection = connection;
    this.isolationLevel = isolationLevel;
    Version = connection.Session.TransactionVersion;
  }

  /// <summary>
  /// The level asked for; <see cref="IsolationLevel.Serializable"/> for Unspecified. Only
  /// <see cref="IsolationLevel.Snapshot"/> changes how the transaction runs: every other level runs serializable.
  /// </summary>
  public override IsolationLevel IsolationLevel => isolationLevel;

  /// <inheritdoc/>
  protected override DbConnection DbConnection => Connection;

  /// <summary>The connection; null once the transaction has committed or rolled back.</summary>
  public new ZoneTreeSqlConnection Connection => connection?.Transaction == this ? connection : null;

  ZoneTreeSqlSession Session => Connection?.Session ?? throw new InvalidOperationException("The transaction has completed.");

  // A deferred constraint failure leaves the same transaction open.
  void DetachIfEnded()
  {
    if (connection?.Transaction != this)
      connection = null;
  }

  /// <summary>
  /// Commits the transaction. A conflict with a transaction that committed first fails it with
  /// <see cref="ZoneTreeSqlErrorCode.Busy"/> and rolls it back. A violated deferred foreign key fails
  /// it and leaves it open, as SQLite does, to fix the rows and commit again, or to roll back.
  /// </summary>
  public override void Commit()
  {
    try
    {
      Session.Commit();
    }
    finally
    {
      DetachIfEnded();
    }
  }

  /// <summary>
  /// Commits the transaction as <see cref="Commit"/> does, without holding the thread while a durable
  /// commit's sync runs (<see cref="ZoneTreeSqlSession.CommitAsync"/>). When nothing waits, it completes
  /// synchronously. A token cancelled before the call cancels the task.
  /// </summary>
  public override Task CommitAsync(CancellationToken cancellationToken = default) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : RunCommitAsync();

  async Task RunCommitAsync()
  {
    try
    {
      await Session.CommitAsync().ConfigureAwait(false);
    }
    finally
    {
      DetachIfEnded();
    }
  }

  /// <inheritdoc/>
  public override void Rollback()
  {
    Session.Rollback();
    connection = null;
  }

  /// <inheritdoc/>
  public override bool SupportsSavepoints => true;

  /// <inheritdoc/>
  public override void Save(string savepointName) => Session.Savepoint(savepointName);

  /// <inheritdoc/>
  public override void Rollback(string savepointName) => Session.RollbackTo(savepointName);

  /// <inheritdoc/>
  public override void Release(string savepointName) => Session.Release(savepointName);

  /// <inheritdoc/>
  protected override void Dispose(bool disposing)
  {
    if (disposing)
    {
      Connection?.Session.Rollback();
      connection = null;
    }
    base.Dispose(disposing);
  }
}

/// <summary>Creates the provider's ADO.NET objects, for code that works through <see cref="DbProviderFactory"/>.</summary>
public sealed class ZoneTreeSqlFactory : DbProviderFactory
{
  /// <summary>The factory's one instance, as <see cref="DbProviderFactories"/> registration expects.</summary>
  public static readonly ZoneTreeSqlFactory Instance = new();

  /// <inheritdoc/>
  public override DbCommand CreateCommand() => new ZoneTreeSqlCommand();

  /// <inheritdoc/>
  public override DbConnection CreateConnection() => new ZoneTreeSqlConnection();

  /// <inheritdoc/>
  public override DbConnectionStringBuilder CreateConnectionStringBuilder() => new ZoneTreeSqlConnectionStringBuilder();

  /// <inheritdoc/>
  public override DbParameter CreateParameter() => new ZoneTreeSqlParameter();

  /// <inheritdoc/>
  public override bool CanCreateBatch => true;

  /// <inheritdoc/>
  public override DbBatch CreateBatch() => new ZoneTreeSqlBatch();

  /// <inheritdoc/>
  public override DbBatchCommand CreateBatchCommand() => new ZoneTreeSqlBatchCommand();

  /// <inheritdoc/>
  public override DbDataSource CreateDataSource(string connectionString) => new ZoneTreeSqlDataSource(connectionString);
}
