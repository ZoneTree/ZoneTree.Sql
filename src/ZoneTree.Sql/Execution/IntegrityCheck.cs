using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Transactions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// PRAGMA integrity_check: every row decodes, every index entry matches its row and
/// every row has its index entries, every out-of-row value has its chunks with the sizes
/// its length implies and no chunk belongs to no value, read in one consistent snapshot.
/// </summary>
internal static class IntegrityCheck
{
  public static List<string> Run(ZoneTreeSqlSession session, string schema)
  {
    // Pending index definitions and their entries must be read in the same transaction.
    var explicitTx = session.ExplicitTransaction(write: false);
    var tx = explicitTx ?? session.AcquireReadTransaction();
    try
    {
      return Check(session.Database, session.Catalog.ForSchema(schema), tx);
    }
    finally
    {
      if (explicitTx == null)
        session.ReleaseReadTransaction(tx);
    }
  }

  static List<string> Check(ZoneTreeSqlDatabase database, CatalogSnapshot catalog, Transaction tx)
  {
    var problems = new List<string>();
    foreach (var table in catalog.AllTables)
    {
      table.RequireVisible(tx.SnapshotTimestamp);
      var codec = new TableCodec(table);
      VirtualColumns virtuals = null;
      if (table.HasVirtualColumns)
      {
        var required = TableCodec.IndexedOrdinalsOf(table);
        foreach (var column in table.Columns)
          if (column.NotNull)
            required[column.Ordinal] = true;
        virtuals = VirtualColumns.ForRead(table, catalog, required);
      }
      var row = new SqlValue[codec.RowWidth];
      var expected = table.Indexes.ToDictionary(i => i, _ => 0L);
      var chunkKeys = new KeyBuilder();
      long chunks = 0;
      var builder = new KeyBuilder();
      builder.WriteInt64(table.StorageId);
      var prefixLength = builder.Length;
      var lower = builder.ToKey();
      builder.AppendPrefixEnd();
      var upper = builder.ToKey();
      long rows = 0;
      using (var it = tx.CreateIterator(false, 64, false))
      {
        it.Seek(lower);
        while (it.Next())
        {
          var key = it.CurrentKey;
          if (StoreKey.Compare(in key, in upper) >= 0)
            break;
          ++rows;
          var value = it.CurrentValue;
          try
          {
            Array.Clear(row);
            // The index checks read the indexed values; the chunks of every value are checked below.
            codec.DecodeRow(in key, value, row, tx, referenceUnindexed: true, virtuals: virtuals);
          }
          catch (Exception e)
          {
            problems.Add($"row {key} of {table.Name} does not decode: {e.Message}");
            continue;
          }
          if (codec.OutOfRowOf(value) is { } outOfRow)
          {
            foreach (var (columnId, length) in outOfRow)
            {
              var prefix = codec.BeginOverflowPrefix(chunkKeys, in key, columnId);
              if (Overflow.Check(tx, chunkKeys, prefix, length) is { } problem)
                problems.Add($"out-of-row value of column {ColumnName(table, columnId)} in row {key} of {table.Name}: {problem}");
              chunks += Overflow.ChunkCount(length);
            }
          }
          foreach (var c in table.Columns)
          {
            if (c.NotNull && row[c.Ordinal].IsNull && c.Ordinal != table.RowidColumn)
              problems.Add($"NULL value in {table.Name}.{c.Name}");
          }
          var suffix = key.ToArray().AsSpan(prefixLength).ToArray();
          foreach (var index in table.Indexes)
          {
            if (index.Where != null && !index.Partial.PrepareEntry(database, row))
              continue;
            ++expected[index];
            codec.IndexEntry(index, row, suffix, out var entryKey, out var entryValue);
            // Check storage directly. Nonunique entries are otherwise read
            // by range scans and never participate in row-cache invalidation.
            if (!tx.TryGetUncached(in entryKey, out var actual))
              problems.Add($"row {key} missing from index {index.Name}");
            else if (!actual.AsSpan().SequenceEqual(entryValue))
              problems.Add($"index {index.Name} entry {entryKey} has a wrong value");
          }
        }
      }
      foreach (var index in table.Indexes)
      {
        var count = CountKeys(tx, index.StorageId);
        if (count != expected[index])
          problems.Add($"index {index.Name} has {count} entries for {expected[index]} rows");
      }
      // Every chunk belongs to a value: more chunks than the values' lengths need are orphans.
      var stored = CountKeys(tx, table.OverflowStorageId);
      if (stored > chunks)
        problems.Add($"{stored - chunks} out-of-row chunks of {table.Name} belong to no value");
      _ = rows;
    }
    return problems;
  }

  /// <summary>A column's name by its id, or the id of a dropped column, which old rows may still hold.</summary>
  static string ColumnName(TableDef table, int columnId) =>
      table.Columns.FirstOrDefault(c => c.ColumnId == columnId)?.Name ?? $"#{columnId}";

  static long CountKeys(Transaction tx, int storageId)
  {
    var builder = new KeyBuilder();
    builder.WriteInt64(storageId);
    var lower = builder.ToKey();
    builder.AppendPrefixEnd();
    var upper = builder.ToKey();
    long count = 0;
    using var it = tx.CreateIterator(false, 64, false);
    it.Seek(lower);
    while (it.Next())
    {
      var key = it.CurrentKey;
      if (StoreKey.Compare(in key, in upper) >= 0)
        break;
      ++count;
    }
    return count;
  }
}
