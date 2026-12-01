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
    public ZoneSqlDatabase Database;
    public int References;
    public bool Pooling;
  }

  static readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

  static readonly object gate = new();

  static DatabaseRegistry()
  {
    AppDomain.CurrentDomain.ProcessExit += (_, _) => ClearAll(force: true);
  }

  public static ZoneSqlDatabase Acquire(string key, Func<ZoneSqlDatabase> open, bool pooling)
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
public sealed partial class ZoneSqlConnection : DbConnection
{
  string connectionString = "";

  ConnectionState state = ConnectionState.Closed;

  string registryKey;

  ZoneSqlDatabase privateDatabase;

  internal ZoneSqlSession Session { get; private set; }

  internal ZoneSqlTransaction Transaction { get; set; }

  public ZoneSqlConnection()
  {
  }

  public ZoneSqlConnection(string connectionString)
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

  public override string DataSource => new ZoneSqlConnectionStringBuilder(connectionString).DataSource;

  public override string ServerVersion => typeof(ZoneSqlConnection).Assembly.GetName().Version?.ToString() ?? "0";

  public override ConnectionState State => state;

  /// <summary>The session behind this connection, for the native API.</summary>
  public ZoneSqlSession NativeSession => Session ?? throw new InvalidOperationException("The connection is not open.");

  public override void Open()
  {
    if (state == ConnectionState.Open)
      return;
    var builder = new ZoneSqlConnectionStringBuilder(connectionString);
    var source = builder.DataSource;
    if (string.IsNullOrEmpty(source))
      throw new InvalidOperationException("The connection string has no Data Source.");
    var options = new ZoneSqlOptions
    {
      Synchronous = builder.Synchronous,
      WriteConcurrency = builder.WriteConcurrency,
      BusyTimeout = TimeSpan.FromSeconds(builder.BusyTimeout),
      ForeignKeys = builder.ForeignKeys,
    };
    // Connections to a path share one database, so read-only is the session's, as it is a
    // connection's in SQLite: a writing connection may share the database with it.
    var readOnly = builder.Mode == ZoneSqlOpenMode.ReadOnly;
    ZoneSqlDatabase database;
    var memory = source == ":memory:" || builder.Mode == ZoneSqlOpenMode.Memory;
    if (memory && (source == ":memory:" || builder.Cache == ZoneSqlCacheMode.Private))
    {
      options.InMemory = true;
      privateDatabase = ZoneSqlDatabase.Open(options);
      database = privateDatabase;
    }
    else if (memory)
    {
      options.InMemory = true;
      registryKey = "memory:" + source;
      database = DatabaseRegistry.Acquire(registryKey, () => ZoneSqlDatabase.Open(options), pooling: false);
    }
    else
    {
      var path = Path.GetFullPath(source);
      options.SingleFile = builder.SingleFile || File.Exists(path);
      if (builder.Mode == ZoneSqlOpenMode.ReadWrite && !(options.SingleFile ? File.Exists(path) : Directory.Exists(path)))
        throw new ZoneSqlException(ZoneSqlErrorCode.CantOpen, $"unable to open database: {path}");
      // Read-only creates nothing.
      if (readOnly && !Storage.Store.Exists(path))
        throw new ZoneSqlException(ZoneSqlErrorCode.CantOpen, $"unable to open database: {path}");
      options.DataDirectory = path;
      registryKey = "file:" + path;
      database = DatabaseRegistry.Acquire(registryKey, () => ZoneSqlDatabase.Open(options), builder.Pooling);
    }
    Session = database.OpenSession();
    Session.ReadOnly = readOnly;
    Session.Synchronous = builder.Synchronous;
    Session.BusyTimeout = options.BusyTimeout;
    Session.ForeignKeys = options.ForeignKeys;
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

  public new ZoneSqlTransaction BeginTransaction() => BeginTransaction(IsolationLevel.Unspecified);

  public new ZoneSqlTransaction BeginTransaction(IsolationLevel isolationLevel)
  {
    if (state != ConnectionState.Open)
      throw new InvalidOperationException("The connection is not open.");
    if (Transaction != null)
      throw new InvalidOperationException("The connection already has a transaction.");
    var snapshot = isolationLevel is IsolationLevel.Snapshot or IsolationLevel.RepeatableRead or IsolationLevel.ReadCommitted or IsolationLevel.ReadUncommitted;
    Session.Begin(new Parsing.BeginStatement { Snapshot = snapshot && isolationLevel == IsolationLevel.Snapshot });
    Transaction = new ZoneSqlTransaction(this, isolationLevel == IsolationLevel.Unspecified ? IsolationLevel.Serializable : isolationLevel);
    return Transaction;
  }

  public new ZoneSqlCommand CreateCommand() => new() { Connection = this, Transaction = Transaction };

  protected override DbCommand CreateDbCommand() => CreateCommand();

  protected override DbProviderFactory DbProviderFactory => ZoneSqlFactory.Instance;

  public override bool CanCreateBatch => true;

  protected override DbBatch CreateDbBatch() => new ZoneSqlBatch(this);

  public new ZoneSqlBatch CreateBatch() => new(this);

  protected override void Dispose(bool disposing)
  {
    if (disposing)
      Close();
    base.Dispose(disposing);
  }
}

public sealed class ZoneSqlTransaction : DbTransaction
{
  ZoneSqlConnection connection;

  readonly IsolationLevel isolationLevel;

  internal ZoneSqlTransaction(ZoneSqlConnection connection, IsolationLevel isolationLevel)
  {
    this.connection = connection;
    this.isolationLevel = isolationLevel;
  }

  public override IsolationLevel IsolationLevel => isolationLevel;

  protected override DbConnection DbConnection => connection;

  public new ZoneSqlConnection Connection => connection;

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

public sealed class ZoneSqlFactory : DbProviderFactory
{
  public static readonly ZoneSqlFactory Instance = new();

  public override DbCommand CreateCommand() => new ZoneSqlCommand();

  public override DbConnection CreateConnection() => new ZoneSqlConnection();

  public override DbConnectionStringBuilder CreateConnectionStringBuilder() => new ZoneSqlConnectionStringBuilder();

  public override DbParameter CreateParameter() => new ZoneSqlParameter();

  public override bool CanCreateBatch => true;

  public override DbBatch CreateBatch() => new ZoneSqlBatch();

  public override DbBatchCommand CreateBatchCommand() => new ZoneSqlBatchCommand();

  public override DbDataSource CreateDataSource(string connectionString) => new ZoneSqlDataSource(connectionString);
}
