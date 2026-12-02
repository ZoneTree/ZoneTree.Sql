using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Transactions;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// VACUUM INTO: writes a consistent copy of the database to a new directory or database file, as
/// of one snapshot, while sessions go on reading and writing. It is SQLite's online backup.
/// </summary>
/// <remarks>
/// The copy has the source's layout: one file for a single-file database, a directory for any
/// other. A target of the form <c>file:path?single_file=1</c> (or <c>=0</c>), SQLite's URI
/// filename syntax, chooses it.
/// </remarks>
internal static class Vacuum
{
  const int BatchSize = 50_000;

  /// <summary>Splits a target into its path and an explicit layout, if it names one.</summary>
  static (string Path, bool? SingleFile) ParseTarget(string target)
  {
    if (!target.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
      return (target, null);
    var rest = target[5..];
    var query = rest.IndexOf('?');
    if (query < 0)
      return (rest, null);
    bool? singleFile = null;
    foreach (var parameter in rest[(query + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
    {
      var equals = parameter.IndexOf('=');
      var name = equals < 0 ? parameter : parameter[..equals];
      var value = equals < 0 ? "" : parameter[(equals + 1)..];
      if (!name.Equals("single_file", StringComparison.OrdinalIgnoreCase))
        throw ZoneTreeSqlException.Error($"unknown VACUUM INTO option: {name}");
      singleFile = value.ToLowerInvariant() switch
      {
        "1" or "true" or "yes" or "on" => true,
        "0" or "false" or "no" or "off" => false,
        _ => throw ZoneTreeSqlException.Error($"invalid single_file value: {value}"),
      };
    }
    return (rest[..query], singleFile);
  }

  public static void Into(ZoneTreeSqlDatabase database, string target, Interruption interruption = default)
  {
    if (string.IsNullOrWhiteSpace(target))
      throw ZoneTreeSqlException.Error("VACUUM INTO needs a directory or a file name");
    var (name, explicitSingleFile) = ParseTarget(target);
    if (string.IsNullOrWhiteSpace(name))
      throw ZoneTreeSqlException.Error("VACUUM INTO needs a directory or a file name");
    var singleFile = explicitSingleFile ?? database.Store.SingleFile;
    var path = Path.GetFullPath(name);
    if (Directory.Exists(path) && (singleFile || Directory.EnumerateFileSystemEntries(path).Any()) || File.Exists(path))
      throw ZoneTreeSqlException.Error($"output file already exists: {name}");
    if (database.Store.InMemory == false && string.Equals(path, Path.GetFullPath(database.Options.DataDirectory), StringComparison.Ordinal))
      throw ZoneTreeSqlException.Error("VACUUM INTO cannot write over its own database");
    var options = new ZoneTreeSqlOptions
    {
      DataDirectory = path,
      SingleFile = singleFile,
      SingleFileOptions = database.Options.SingleFileOptions,
      CompressDiskSegments = database.Options.CompressDiskSegments,
      CompressionBlockSize = database.Options.CompressionBlockSize,
      SparseArrayStepSize = database.Options.SparseArrayStepSize,
      RowCacheSize = 0,
    };
    // TEMP tables' rows are one session's: they are not copied.
    var b = new KeyBuilder();
    b.WriteInt64(ZoneTreeSqlDatabase.TemporaryIdStart);
    var end = b.ToKey();
    using var source = new Transaction(database.Store, readOnly: true, snapshotIsolation: false, recordUndo: false);
    // Dropped tables' keys still waiting for the purger stay behind, with their records.
    var dropped = Catalog.CatalogStore.ReadPendingDrops(source).ToHashSet();
    using var store = Store.Open(options);
    try
    {
      using (var it = source.CreateIterator(false, 64, false))
      {
        Transaction tx = null;
        var count = 0;
        try
        {
          while (it.Next())
          {
            var key = it.CurrentKey;
            if (StoreKey.Compare(in key, in end) >= 0)
              break;
            if (dropped.Count > 0 && Dropped(in key, dropped))
              continue;
            if ((count & 0xFFF) == 0)
              interruption.Check();
            tx ??= new Transaction(store, readOnly: false, snapshotIsolation: false, recordUndo: false);
            tx.Put(in key, it.CurrentValue, null);
            if (++count == BatchSize)
            {
              Commit(tx);
              tx = null;
              count = 0;
            }
          }
          if (tx != null)
            Commit(tx);
          tx = null;
        }
        finally
        {
          tx?.Rollback();
        }
      }
      // The system tree: AUTOINCREMENT high-water marks and ANALYZE statistics.
      using (var it = database.Store.System.CreateIterator())
      {
        while (it.Next())
          store.System.Upsert(it.CurrentKey, it.CurrentValue);
      }
      store.Checkpoint();
    }
    catch
    {
      store.Dispose();
      try
      {
        if (singleFile)
          File.Delete(path);
        else
          Directory.Delete(path, true);
      }
      catch (IOException)
      {
      }
      throw;
    }
  }

  /// <summary>Whether a key belongs to a dropped storage id, or is the record of one.</summary>
  static bool Dropped(in StoreKey key, HashSet<int> dropped)
  {
    var bytes = key.ToArray();
    var reader = new KeyReader(bytes, 0, bytes.Length);
    var first = reader.ReadInt64();
    if (first != 0)
      return dropped.Contains((int)first);
    return reader.ReadInt64() == 4;
  }

  static void Commit(Transaction tx)
  {
    if (!tx.TryCommit(durable: true))
      throw ZoneTreeSqlException.Conflict();
  }
}
