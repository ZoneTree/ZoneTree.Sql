using System.Data.Common;
using System.Globalization;

namespace ZoneTree.Sql;

public enum ZoneTreeSqlOpenMode
{
  ReadWriteCreate,
  ReadWrite,
  ReadOnly,
  Memory,
}

public enum ZoneTreeSqlCacheMode
{
  Private,
  Shared,
}

/// <summary>
/// Connection string keys: Data Source, Single File, Mode, Cache, Synchronous, Write Concurrency,
/// Busy Timeout, Foreign Keys, Out Of Row Threshold, Pooling, Query Memory Limit, Temp Directory.
/// </summary>
public sealed class ZoneTreeSqlConnectionStringBuilder : DbConnectionStringBuilder
{
  public ZoneTreeSqlConnectionStringBuilder()
  {
  }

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

  public ZoneTreeSqlOpenMode Mode
  {
    get => Enum.TryParse<ZoneTreeSqlOpenMode>(Get("Mode"), true, out var m) ? m : ZoneTreeSqlOpenMode.ReadWriteCreate;
    set => this["Mode"] = value.ToString();
  }

  public ZoneTreeSqlCacheMode Cache
  {
    get => Enum.TryParse<ZoneTreeSqlCacheMode>(Get("Cache"), true, out var m) ? m : ZoneTreeSqlCacheMode.Private;
    set => this["Cache"] = value.ToString();
  }

  public SynchronousMode Synchronous
  {
    get => Enum.TryParse<SynchronousMode>(Get("Synchronous"), true, out var m) ? m : SynchronousMode.Normal;
    set => this["Synchronous"] = value.ToString();
  }

  public WriteConcurrency WriteConcurrency
  {
    get => Enum.TryParse<WriteConcurrency>(Get("Write Concurrency", "WriteConcurrency"), true, out var m) ? m : WriteConcurrency.Optimistic;
    set => this["Write Concurrency"] = value.ToString();
  }

  /// <summary>Seconds a statement retries conflicts or waits for locks.</summary>
  public double BusyTimeout
  {
    get => double.TryParse(Get("Busy Timeout", "BusyTimeout", "Default Timeout"), NumberStyles.Float, CultureInfo.InvariantCulture, out var t) ? t : 5;
    set => this["Busy Timeout"] = value.ToString(CultureInfo.InvariantCulture);
  }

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

  /// <summary>Keeps a file database open after its last connection closes, so the next open is free.</summary>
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
