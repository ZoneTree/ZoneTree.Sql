using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Transactions;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// VACUUM INTO: writes a consistent copy of the database to a new directory, as of one
/// snapshot, while sessions go on reading and writing. It is SQLite's online backup.
/// </summary>
internal static class Vacuum
{
  const int BatchSize = 50_000;

  public static void Into(ZoneSqlDatabase database, string target, CancellationToken cancellation = default)
  {
    if (string.IsNullOrWhiteSpace(target))
      throw ZoneSqlException.Error("VACUUM INTO needs a directory");
    var path = Path.GetFullPath(target);
    if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any() || File.Exists(path))
      throw ZoneSqlException.Error($"output file already exists: {target}");
    if (database.Store.InMemory == false && string.Equals(path, Path.GetFullPath(database.Options.DataDirectory), StringComparison.Ordinal))
      throw ZoneSqlException.Error("VACUUM INTO cannot write over its own database");
    var options = new ZoneSqlOptions
    {
      DataDirectory = path,
      CompressDiskSegments = database.Options.CompressDiskSegments,
      CompressionBlockSize = database.Options.CompressionBlockSize,
      SparseArrayStepSize = database.Options.SparseArrayStepSize,
      RowCacheSize = 0,
    };
    // TEMP tables' rows are one session's: they are not copied.
    var b = new KeyBuilder();
    b.WriteInt64(ZoneSqlDatabase.TemporaryIdStart);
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
              ExecContext.CheckCancellation(cancellation);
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
      throw ZoneSqlException.Conflict();
  }
}
