using System.Data.Common;
using System.Globalization;

namespace ZoneTree.Sql;

/// <summary>How a connection opens its database: the Mode key of the connection string.</summary>
public enum ZoneTreeSqlOpenMode
{
  /// <summary>Reads and writes, and creates the database when it is missing. The default.</summary>
  ReadWriteCreate,
  /// <summary>Reads and writes an existing database; a missing one fails with <see cref="ZoneTreeSqlErrorCode.CantOpen"/>.</summary>
  ReadWrite,
  /// <summary>
  /// Reads an existing database through a read-only session (<see cref="ZoneTreeSqlSession.ReadOnly"/>); a
  /// missing one fails with <see cref="ZoneTreeSqlErrorCode.CantOpen"/>. Other connections to it may still write.
  /// </summary>
  ReadOnly,
  /// <summary>An in-memory database, private or shared by name as <see cref="ZoneTreeSqlCacheMode"/> says.</summary>
  Memory,
}

/// <summary>Whether connections share an in-memory database: the Cache key of the connection string.</summary>
public enum ZoneTreeSqlCacheMode
{
  /// <summary>Each connection opens its own in-memory database. The default.</summary>
  Private,
  /// <summary>
  /// Connections with <see cref="ZoneTreeSqlOpenMode.Memory"/> and the same Data Source share one in-memory
  /// database, which lives while one of them is open.
  /// </summary>
  Shared,
}

/// <summary>
/// Connection string keys: Data Source, Single File, Mode, Cache, Synchronous, Write Concurrency,
/// Busy Timeout, Foreign Keys, Out Of Row Threshold, Pooling, Query Memory Limit, Temp Directory.
/// </summary>
public sealed class ZoneTreeSqlConnectionStringBuilder : DbConnectionStringBuilder
{
  /// <summary>Creates a builder with an empty connection string.</summary>
  public ZoneTreeSqlConnectionStringBuilder()
  {
  }

  /// <summary>Creates a builder from a connection string.</summary>
  public ZoneTreeSqlConnectionStringBuilder(string connectionString)
  {
    ConnectionString = connectionString;
  }

  string Get(params string[] keys)
  {
    foreach (var k in keys)
    {
      if (TryGetValue(k, out var v) && v != null)
        return Convert.ToString(v, CultureInfo.InvariantCulture);
    }
    return null;
  }

  /// <summary>
  /// Data Source (also DataSource or Filename): the database's directory, or its file with Single File,
  /// or ":memory:" for a private in-memory database, or a name for <see cref="ZoneTreeSqlOpenMode.Memory"/>.
  /// </summary>
  public string DataSource
  {
    get => Get("Data Source", "DataSource", "Filename");
    set => this["Data Source"] = value;
  }

  /// <summary>
  /// Keeps the database in the one file that Data Source names instead of a directory:
  /// <c>Data Source=app.ztdb;Single File=True</c>. An existing database file opens as one without it.
  /// </summary>
  public bool SingleFile
  {
    get => bool.TryParse(Get("Single File", "SingleFile"), out var b) && b;
    set => this["Single File"] = value;
  }

  /// <summary>Mode: how the connection opens the database, <see cref="ZoneTreeSqlOpenMode.ReadWriteCreate"/> by default.</summary>
  public ZoneTreeSqlOpenMode Mode
  {
    get => Enum.TryParse<ZoneTreeSqlOpenMode>(Get("Mode"), true, out var m) ? m : ZoneTreeSqlOpenMode.ReadWriteCreate;
    set => this["Mode"] = value.ToString();
  }

  /// <summary>Cache: whether connections share an in-memory database, <see cref="ZoneTreeSqlCacheMode.Private"/> by default.</summary>
  public ZoneTreeSqlCacheMode Cache
  {
    get => Enum.TryParse<ZoneTreeSqlCacheMode>(Get("Cache"), true, out var m) ? m : ZoneTreeSqlCacheMode.Private;
    set => this["Cache"] = value.ToString();
  }

  /// <summary>
  /// Synchronous: how the connection's commits wait for the disk, <see cref="SynchronousMode.Normal"/> by
  /// default (<see cref="ZoneTreeSqlOptions.Synchronous"/>).
  /// </summary>
  public SynchronousMode Synchronous
  {
    get => Enum.TryParse<SynchronousMode>(Get("Synchronous"), true, out var m) ? m : SynchronousMode.Normal;
    set => this["Synchronous"] = value.ToString();
  }

  /// <summary>
  /// Write Concurrency: how writing transactions run concurrently, <see cref="Sql.WriteConcurrency.Optimistic"/>
  /// by default. Set when the database opens: connections that share it get the setting of the first.
  /// </summary>
  public WriteConcurrency WriteConcurrency
  {
    get => Enum.TryParse<WriteConcurrency>(Get("Write Concurrency", "WriteConcurrency"), true, out var m) ? m : WriteConcurrency.Optimistic;
    set => this["Write Concurrency"] = value.ToString();
  }

  /// <summary>
  /// Seconds a statement retries conflicts or waits for locks, and seconds opening the connection waits while
  /// another process has the database open. Default 5; 0 does not wait.
  /// </summary>
  public double BusyTimeout
  {
    get => double.TryParse(Get("Busy Timeout", "BusyTimeout", "Default Timeout"), NumberStyles.Float, CultureInfo.InvariantCulture, out var t) ? t : 5;
    set => this["Busy Timeout"] = value.ToString(CultureInfo.InvariantCulture);
  }

  /// <summary>Foreign Keys: enforces foreign key constraints. True by default.</summary>
  public bool ForeignKeys
  {
    get => !bool.TryParse(Get("Foreign Keys", "ForeignKeys"), out var b) || b;
    set => this["Foreign Keys"] = value;
  }

  /// <summary>
  /// The longest TEXT or BLOB value, in bytes, a row holds inline; longer ones are stored out of
  /// row (<see cref="ZoneTreeSqlOptions.OutOfRowThreshold"/>). Default 4096.
  /// </summary>
  public int OutOfRowThreshold
  {
    get => int.TryParse(Get("Out Of Row Threshold", "OutOfRowThreshold"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : 4096;
    set => this["Out Of Row Threshold"] = value.ToString(CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// Keeps a file database open after its last connection closes, so the next open is free, until
  /// <see cref="ZoneTreeSqlConnection.ClearPool"/>, <see cref="ZoneTreeSqlConnection.ClearAllPools"/> or the end of
  /// the process closes it. True by default. Set when the database opens: connections that share it get the
  /// setting of the first.
  /// </summary>
  public bool Pooling
  {
    get => !bool.TryParse(Get("Pooling"), out var b) || b;
    set => this["Pooling"] = value;
  }

  /// <summary>
  /// The connection's memory limit per statement, in bytes, past which statements spill to disk
  /// (<see cref="ZoneTreeSqlSession.QueryMemoryLimit"/>); 0 sets none. Unset, the session keeps the
  /// database's default.
  /// </summary>
  public long QueryMemoryLimit
  {
    get => long.TryParse(Get("Query Memory Limit", "QueryMemoryLimit"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
    set => this["Query Memory Limit"] = value.ToString(CultureInfo.InvariantCulture);
  }

  /// <summary>Where statements spill to disk (<see cref="ZoneTreeSqlOptions.TempDirectory"/>), set when the database opens.</summary>
  public string TempDirectory
  {
    get => Get("Temp Directory", "TempDirectory");
    set => this["Temp Directory"] = value;
  }
}
