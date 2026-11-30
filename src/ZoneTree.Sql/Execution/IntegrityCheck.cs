using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Transactions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// PRAGMA integrity_check: every row decodes, every index entry matches its row and
/// every row has its index entries, read in one consistent snapshot.
/// </summary>
internal static class IntegrityCheck
{
  public static List<string> Run(ZoneSqlDatabase database, CatalogSnapshot catalog)
  {
    var problems = new List<string>();
    using var tx = new Transaction(database.Store.Tree, readOnly: true, snapshotIsolation: false, recordUndo: false);
    foreach (var table in catalog.Tables.Values)
    {
      var codec = new TableCodec(table);
      var row = new SqlValue[codec.RowWidth];
      var expected = table.Indexes.ToDictionary(i => i, _ => 0L);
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
          try
          {
            Array.Clear(row);
            codec.DecodeRow(in key, it.CurrentValue, row);
          }
          catch (Exception e)
          {
            problems.Add($"row {key} of {table.Name} does not decode: {e.Message}");
            continue;
          }
          foreach (var c in table.Columns)
          {
            if (c.NotNull && row[c.Ordinal].IsNull && c.Ordinal != table.RowidColumn)
              problems.Add($"NULL value in {table.Name}.{c.Name}");
          }
          var suffix = key.ToArray().AsSpan(prefixLength).ToArray();
          foreach (var index in table.Indexes)
          {
            if (index.Where != null && !database.PartialIndexMatches(index, row))
              continue;
            ++expected[index];
            codec.IndexEntry(index, row, suffix, out var entryKey, out var entryValue);
            if (!tx.TryGet(in entryKey, out var actual))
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
      _ = rows;
    }
    return problems;
  }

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
