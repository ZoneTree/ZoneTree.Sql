using System.Data;
using System.Data.Common;

namespace ZoneTree.Sql;

/// <summary>
/// Shares one open database per path inside the process, counted by reference.
/// </summary>
internal static class DatabaseRegistry
{
  /// <summary>
  /// The database of one key. Its own lock is held while the database opens or closes, which can take a while
  /// (recovery, a running merge), so that no other database waits for it.
  /// </summary>
  internal sealed class Entry(string key)
  {
    public readonly string Key = key;
    public ZoneTreeSqlDatabase Database;
    public int References;
    public bool Pooling;
    public bool Removed;
  }

  static readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

  // Guards the dictionary only. It may be taken under an entry's lock, never the other way around.
  static readonly object gate = new();

  static DatabaseRegistry()
  {
    AppDomain.CurrentDomain.ProcessExit += (_, _) => ClearAll(force: true);
  }

  public static Entry Acquire(string key, Func<ZoneTreeSqlDatabase> open, bool pooling)
  {
    while (true)
    {
      Entry entry;
      lock (gate)
      {
        if (!entries.TryGetValue(key, out entry))
          entries[key] = entry = new Entry(key);
      }
      lock (entry)
      {
        // It closed, or failed to open, while this thread waited for its lock.
        if (entry.Removed)
          continue;
        if (entry.Database == null)
        {
          try
          {
            entry.Database = open();
          }
          catch
          {
            Remove(entry);
            throw;
          }
          entry.Pooling = pooling;
        }
        ++entry.References;
        return entry;
      }
    }
  }

  public static void Release(Entry entry)
  {
    lock (entry)
    {
      if (entry.Removed || --entry.References > 0 || entry.Pooling)
        return;
      Close(entry);
    }
  }

  /// <summary>
  /// Closes the key's database if nothing uses it, and otherwise lets its last connection close it. Returns
  /// whether the process holds it no longer.
  /// </summary>
  public static bool Clear(string key)
  {
    Entry entry;
    lock (gate)
    {
      if (!entries.TryGetValue(key, out entry))
        return true;
    }
    return Clear(entry, force: false);
  }

  static bool Clear(Entry entry, bool force)
  {
    lock (entry)
    {
      if (entry.Removed)
        return true;
      entry.Pooling = false;
      if (entry.References > 0 && !force)
        return false;
      Close(entry);
      return true;
    }
  }

  public static void ClearAll(bool force)
  {
    List<Entry> all;
    lock (gate)
      all = [.. entries.Values];
    foreach (var entry in all)
      Clear(entry, force);
  }

  // Under the entry's lock. The entry stays until its database has closed,
  // so an open of the same path waits for it instead of finding the file held.
  static void Close(Entry entry)
  {
    try
    {
      entry.Database?.Dispose();
    }
    finally
    {
      Remove(entry);
    }
  }

  static void Remove(Entry entry)
  {
    entry.Removed = true;
    lock (gate)
      entries.Remove(entry.Key);
  }
}

/// <summary>
/// An ADO.NET connection to a ZoneTree.Sql database.
/// </summary>
public sealed partial class ZoneTreeSqlConnection : DbConnection
{
  string connectionString = "";

  ConnectionState state = ConnectionState.Closed;

  DatabaseRegistry.Entry sharedDatabase;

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

  /// <summary>
  /// Closes every database that Pooling keeps open and no connection uses. One in use closes with its last
  /// connection.
  /// </summary>
  public static void ClearAllPools() => DatabaseRegistry.ClearAll(force: false);

  /// <summary>
  /// Closes the database a connection's connection string names, as <see cref="ClearAllPools"/> does, and leaves
  /// every other database as it is: another process can then open it. It ends no connection: a database in use,
  /// by this connection or another, closes with the last of them.
  /// </summary>
  /// <param name="connection">A connection to the database, open or closed.</param>
  /// <returns>True when the database is closed; false while a connection still uses it.</returns>
  public static bool ClearPool(ZoneTreeSqlConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var key = RegistryKey(new ZoneTreeSqlConnectionStringBuilder(connection.connectionString), out _);
    return key == null ? connection.state != ConnectionState.Open : DatabaseRegistry.Clear(key);
  }

  /// <summary>
  /// The key connections share a database by; null for an in-memory database, which is one connection's alone.
  /// The path is a file database's, else null.
  /// </summary>
  static string RegistryKey(ZoneTreeSqlConnectionStringBuilder builder, out string path)
  {
    path = null;
    var source = builder.DataSource;
    if (string.IsNullOrEmpty(source))
      throw new InvalidOperationException("The connection string has no Data Source.");
    if (source == ":memory:")
      return null;
    if (builder.Mode == ZoneTreeSqlOpenMode.Memory)
      return builder.Cache == ZoneTreeSqlCacheMode.Private ? null : "memory:" + source;
    // One database per path, however it is spelled: a trailing separator names the same directory.
    path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
    return "file:" + path;
  }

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
  /// <remarks>
  /// One process has a database open at a time. While another has it, this waits up to the Busy Timeout for that
  /// process to close it, and then fails with <see cref="ZoneTreeSqlErrorCode.Busy"/>.
  /// </remarks>
  public override void Open() => OpenAsync(blocking: true, CancellationToken.None).GetAwaiter().GetResult();

  /// <summary>
  /// Opens the connection as <see cref="Open"/> does, without holding the thread while another process has the
  /// database open. When nothing waits, it completes synchronously. Cancelling the token ends the wait.
  /// </summary>
  public override Task OpenAsync(CancellationToken cancellationToken) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : OpenAsync(blocking: false, cancellationToken);

  async Task OpenAsync(bool blocking, CancellationToken cancellationToken)
  {
    if (state == ConnectionState.Open)
      return;
    if (state == ConnectionState.Connecting)
      throw new InvalidOperationException("The connection is already opening.");
    var builder = new ZoneTreeSqlConnectionStringBuilder(connectionString);
    var busyTimeout = ZoneTreeSqlSession.WithinBusyTimeoutRange(TimeSpan.FromSeconds(builder.BusyTimeout));
    var deadline = Environment.TickCount64 + (long)busyTimeout.TotalMilliseconds;
    state = ConnectionState.Connecting;
    try
    {
      // No system reports a released file lock, so try again, with nothing held in between.
      for (var delay = 10; !TryOpen(builder, busyTimeout, deadline); delay = Math.Min(2 * delay, 100))
      {
        var wait = (int)Math.Clamp(deadline - Environment.TickCount64, 1, delay);
        if (blocking)
          Thread.Sleep(wait);
        else
          await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
        // An open given up without a token must not take the database later.
        if (state != ConnectionState.Connecting)
          throw new InvalidOperationException("The connection was closed while it was opening.");
      }
    }
    catch
    {
      state = ConnectionState.Closed;
      throw;
    }
    state = ConnectionState.Open;
    OnStateChange(new StateChangeEventArgs(ConnectionState.Closed, ConnectionState.Open));
  }

  /// <summary>Opens the session; false when another process has the database and the deadline has not passed.</summary>
  bool TryOpen(ZoneTreeSqlConnectionStringBuilder builder, TimeSpan busyTimeout, long deadline)
  {
    var key = RegistryKey(builder, out var path);
    var options = new ZoneTreeSqlOptions
    {
      Synchronous = builder.Synchronous,
      WriteConcurrency = builder.WriteConcurrency,
      BusyTimeout = busyTimeout,
      ForeignKeys = builder.ForeignKeys,
      OutOfRowThreshold = builder.OutOfRowThreshold,
      QueryMemoryLimit = Math.Max(0, builder.QueryMemoryLimit),
      TempDirectory = builder.TempDirectory,
    };
    // Connections to a path share one database, so read-only is the session's, as it is a
    // connection's in SQLite: a writing connection may share the database with it.
    var readOnly = builder.Mode == ZoneTreeSqlOpenMode.ReadOnly;
    ZoneTreeSqlDatabase database;
    if (key == null)
    {
      options.InMemory = true;
      database = privateDatabase = ZoneTreeSqlDatabase.Open(options);
    }
    else
    {
      var pooling = false;
      if (path == null)
        options.InMemory = true;
      else
      {
        options.SingleFile = builder.SingleFile || File.Exists(path);
        if (builder.Mode == ZoneTreeSqlOpenMode.ReadWrite && !(options.SingleFile ? File.Exists(path) : Directory.Exists(path)))
          throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.CantOpen, $"unable to open database: {path}");
        // Read-only creates nothing.
        if (readOnly && !Storage.Store.Exists(path))
          throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.CantOpen, $"unable to open database: {path}");
        options.DataDirectory = path;
        pooling = builder.Pooling;
      }
      try
      {
        sharedDatabase = DatabaseRegistry.Acquire(key, () => ZoneTreeSqlDatabase.Open(options), pooling);
      }
      catch (ZoneTreeSqlException e) when (e.Code == ZoneTreeSqlErrorCode.Busy && Environment.TickCount64 < deadline)
      {
        return false;
      }
      database = sharedDatabase.Database;
    }
    Session = database.OpenSession();
    Session.ReadOnly = readOnly;
    Session.Synchronous = builder.Synchronous;
    Session.BusyTimeout = busyTimeout;
    Session.ForeignKeys = options.ForeignKeys;
    if (builder.ContainsKey("Query Memory Limit") || builder.ContainsKey("QueryMemoryLimit"))
      Session.QueryMemoryLimit = options.QueryMemoryLimit;
    return true;
  }

  /// <summary>
  /// Rolls back the connection's open transaction, ends its session, and releases its database:
  /// a database no other connection uses closes, unless Pooling keeps it open.
  /// </summary>
  public override void Close()
  {
    if (state == ConnectionState.Closed)
      return;
    if (state == ConnectionState.Connecting)
    {
      // Nothing is open yet. The waiting open sees this and stops.
      state = ConnectionState.Closed;
      return;
    }
    Transaction?.Dispose();
    Transaction = null;
    Session?.Dispose();
    Session = null;
    if (privateDatabase != null)
    {
      privateDatabase.Dispose();
      privateDatabase = null;
    }
    else if (sharedDatabase != null)
    {
      DatabaseRegistry.Release(sharedDatabase);
      sharedDatabase = null;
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
