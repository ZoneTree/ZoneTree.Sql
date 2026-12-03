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

  internal ZoneTreeSqlTransaction Transaction { get; set; }

  public ZoneTreeSqlConnection()
  {
  }

  public ZoneTreeSqlConnection(string connectionString)
  {
    ConnectionString = connectionString;
  }

  /// <summary>Disposes the pooled databases that no connection uses.</summary>
  public static void ClearAllPools() => DatabaseRegistry.ClearAll(force: false);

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

  public override string Database => "main";

  public override string DataSource => new ZoneTreeSqlConnectionStringBuilder(connectionString).DataSource;

  public override string ServerVersion => typeof(ZoneTreeSqlConnection).Assembly.GetName().Version?.ToString() ?? "0";

  public override ConnectionState State => state;

  /// <summary>The session behind this connection, for the native API.</summary>
  public ZoneTreeSqlSession NativeSession => Session ?? throw new InvalidOperationException("The connection is not open.");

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
      var path = Path.GetFullPath(source);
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
    Session.BusyTimeout = options.BusyTimeout;
    Session.ForeignKeys = options.ForeignKeys;
    if (builder.ContainsKey("Query Memory Limit") || builder.ContainsKey("QueryMemoryLimit"))
      Session.QueryMemoryLimit = options.QueryMemoryLimit;
    state = ConnectionState.Open;
    OnStateChange(new StateChangeEventArgs(ConnectionState.Closed, ConnectionState.Open));
  }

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

  public override void ChangeDatabase(string databaseName) =>
      throw new NotSupportedException("A ZoneTree.Sql connection has one database.");

  protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => BeginTransaction(isolationLevel);

  public new ZoneTreeSqlTransaction BeginTransaction() => BeginTransaction(IsolationLevel.Unspecified);

  public new ZoneTreeSqlTransaction BeginTransaction(IsolationLevel isolationLevel)
  {
    if (state != ConnectionState.Open)
      throw new InvalidOperationException("The connection is not open.");
    if (Transaction != null)
      throw new InvalidOperationException("The connection already has a transaction.");
    var snapshot = isolationLevel is IsolationLevel.Snapshot or IsolationLevel.RepeatableRead or IsolationLevel.ReadCommitted or IsolationLevel.ReadUncommitted;
    Session.Begin(new Parsing.BeginStatement { Snapshot = snapshot && isolationLevel == IsolationLevel.Snapshot });
    Transaction = new ZoneTreeSqlTransaction(this, isolationLevel == IsolationLevel.Unspecified ? IsolationLevel.Serializable : isolationLevel);
    return Transaction;
  }

  public new ZoneTreeSqlCommand CreateCommand() => new() { Connection = this, Transaction = Transaction };

  protected override DbCommand CreateDbCommand() => CreateCommand();

  protected override DbProviderFactory DbProviderFactory => ZoneTreeSqlFactory.Instance;

  public override bool CanCreateBatch => true;

  protected override DbBatch CreateDbBatch() => new ZoneTreeSqlBatch(this);

  public new ZoneTreeSqlBatch CreateBatch() => new(this);

  protected override void Dispose(bool disposing)
  {
    if (disposing)
      Close();
    base.Dispose(disposing);
  }
}

public sealed class ZoneTreeSqlTransaction : DbTransaction
{
  ZoneTreeSqlConnection connection;

  readonly IsolationLevel isolationLevel;

  internal ZoneTreeSqlTransaction(ZoneTreeSqlConnection connection, IsolationLevel isolationLevel)
  {
    this.connection = connection;
    this.isolationLevel = isolationLevel;
  }

  public override IsolationLevel IsolationLevel => isolationLevel;

  protected override DbConnection DbConnection => connection;

  public new ZoneTreeSqlConnection Connection => connection;

  public override void Commit()
  {
    if (connection == null)
      throw new InvalidOperationException("The transaction has completed.");
    var c = connection;
    connection = null;
    c.Transaction = null;
    if (c.Session.InTransaction)
      c.Session.Commit();
  }

  public override void Rollback()
  {
    if (connection == null)
      throw new InvalidOperationException("The transaction has completed.");
    var c = connection;
    connection = null;
    c.Transaction = null;
    if (c.Session.InTransaction)
      c.Session.Rollback();
  }

  public override bool SupportsSavepoints => true;

  public override void Save(string savepointName) => connection.Session.Savepoint(savepointName);

  public override void Rollback(string savepointName) => connection.Session.RollbackTo(savepointName);

  public override void Release(string savepointName) => connection.Session.Release(savepointName);

  protected override void Dispose(bool disposing)
  {
    if (disposing && connection != null)
      Rollback();
    base.Dispose(disposing);
  }
}

public sealed class ZoneTreeSqlFactory : DbProviderFactory
{
  public static readonly ZoneTreeSqlFactory Instance = new();

  public override DbCommand CreateCommand() => new ZoneTreeSqlCommand();

  public override DbConnection CreateConnection() => new ZoneTreeSqlConnection();

  public override DbConnectionStringBuilder CreateConnectionStringBuilder() => new ZoneTreeSqlConnectionStringBuilder();

  public override DbParameter CreateParameter() => new ZoneTreeSqlParameter();

  public override bool CanCreateBatch => true;

  public override DbBatch CreateBatch() => new ZoneTreeSqlBatch();

  public override DbBatchCommand CreateBatchCommand() => new ZoneTreeSqlBatchCommand();

  public override DbDataSource CreateDataSource(string connectionString) => new ZoneTreeSqlDataSource(connectionString);
}
