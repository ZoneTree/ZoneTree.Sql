using System.Data.Common;
using System.Globalization;

namespace ZoneTree.Sql;

public enum ZoneSqlOpenMode
{
  ReadWriteCreate,
  ReadWrite,
  ReadOnly,
  Memory,
}

public enum ZoneSqlCacheMode
{
  Private,
  Shared,
}

/// <summary>
/// Connection string keys: Data Source, Single File, Mode, Cache, Synchronous, Write Concurrency,
/// Busy Timeout, Foreign Keys, Pooling.
/// </summary>
public sealed class ZoneSqlConnectionStringBuilder : DbConnectionStringBuilder
{
  public ZoneSqlConnectionStringBuilder()
  {
  }

  public ZoneSqlConnectionStringBuilder(string connectionString)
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

  public ZoneSqlOpenMode Mode
  {
    get => Enum.TryParse<ZoneSqlOpenMode>(Get("Mode"), true, out var m) ? m : ZoneSqlOpenMode.ReadWriteCreate;
    set => this["Mode"] = value.ToString();
  }

  public ZoneSqlCacheMode Cache
  {
    get => Enum.TryParse<ZoneSqlCacheMode>(Get("Cache"), true, out var m) ? m : ZoneSqlCacheMode.Private;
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

  /// <summary>Keeps a file database open after its last connection closes, so the next open is free.</summary>
  public bool Pooling
  {
    get => !bool.TryParse(Get("Pooling"), out var b) || b;
    set => this["Pooling"] = value;
  }
}
