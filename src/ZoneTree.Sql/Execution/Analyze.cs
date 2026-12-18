using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Transactions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// ANALYZE: measures each table's rows and each column's distinct values and NULLs, for
/// the planner's join order and selectivity estimates.
/// </summary>
/// <remarks>
/// A table is read once, in parallel over key ranges at one snapshot. Distinct values are
/// counted by HyperLogLog sketches, which merge across ranges. The statistics are kept in
/// the system tree: they are estimates, need no atomicity with user transactions, and are
/// replaced by the next ANALYZE.
/// </remarks>
internal static class Analyzer
{
  sealed class Part
  {
    public long Rows;
    public HyperLogLog[] Sketches;
    public long[] Nulls;
  }

  public static void Analyze(ZoneTreeSqlSession session, AnalyzeStatement statement, Interruption interruption = default)
  {
    // The statistics are written: a read-only session measures nothing.
    session.EnsureWritable();
    var database = session.Database;
    var catalog = session.Catalog;
    List<TableDef> tables;
    if (statement.Name == null)
      tables = [.. catalog.Tables.Values];
    else
    {
      var name = statement.Name.Name;
      var table = catalog.FindTable(name) ?? catalog.FindIndex(name)?.Table;
      if (table == null)
      {
        // ANALYZE of a schema name analyzes every table, as in SQLite.
        if (name.Equals("main", StringComparison.OrdinalIgnoreCase))
          tables = [.. catalog.Tables.Values];
        else
          throw ZoneTreeSqlException.Error($"no such table: {name}");
      }
      else
        tables = [table];
    }
    using var transaction = new Transaction(database.Store, readOnly: true, snapshotIsolation: false, recordUndo: false);
    foreach (var table in tables)
      database.SaveStatistics(table, Measure(session, transaction, table, interruption));
  }

  static TableStatistics Measure(ZoneTreeSqlSession session, Transaction transaction, TableDef table, Interruption interruption)
  {
    var database = session.Database;
    var b = new KeyBuilder();
    b.WriteInt64(table.StorageId);
    var lower = b.ToKey();
    b.AppendPrefixEnd();
    var upper = b.ToKey();
    var context = new ExecContext { Database = database, Session = session, Transaction = transaction, Interruption = interruption };
    var degree = Math.Max(1, ParallelScan.Degree(context));
    var splits = degree > 1 ? RangeSplitter.Split(context, lower, upper, degree * 4) : [];
    var bounds = new List<(StoreKey Lower, StoreKey Upper)>();
    var previous = lower;
    foreach (var split in splits)
    {
      bounds.Add((previous, split));
      previous = split;
    }
    bounds.Add((previous, upper));
    var parts = new Part[bounds.Count];
    var transactions = bounds.Count > 1 ? ParallelScan.Snapshots(context, Math.Min(degree, bounds.Count)) : null;
    if (transactions == null)
    {
      parts = [Scan(table, database.Catalog, transaction, lower, upper, interruption)];
    }
    else
    {
      ParallelScan.Run(context, transactions, bounds.Count, (_, p, worker) =>
          parts[p] = Scan(table, database.Catalog, worker.Transaction, bounds[p].Lower, bounds[p].Upper, interruption));
    }
    var result = new TableStatistics();
    var sketches = table.Columns.Select(_ => new HyperLogLog()).ToArray();
    var nulls = new long[table.Columns.Length];
    foreach (var part in parts)
    {
      result.Rows += part.Rows;
      for (var c = 0; c < sketches.Length; ++c)
      {
        sketches[c].Merge(part.Sketches[c]);
        nulls[c] += part.Nulls[c];
      }
    }
    for (var c = 0; c < table.Columns.Length; ++c)
    {
      var distinct = Math.Min(sketches[c].Estimate(), result.Rows - nulls[c]);
      result.Columns[table.Columns[c].ColumnId] = new ColumnStatistics { Distinct = Math.Max(distinct, 0), Nulls = nulls[c] };
    }
    return result;
  }

  static Part Scan(TableDef table, CatalogSnapshot catalog, Transaction transaction, StoreKey lower, StoreKey upper, Interruption interruption)
  {
    var codec = new TableCodec(table);
    var virtuals = VirtualColumns.ForRead(table, catalog);
    var width = table.Columns.Length;
    var part = new Part
    {
      Sketches = table.Columns.Select(_ => new HyperLogLog()).ToArray(),
      Nulls = new long[width],
    };
    var row = new SqlValue[width + 1];
    using var it = transaction.CreateIterator(false, 64, true);
    it.Seek(in lower, in upper, false);
    while (it.Next())
    {
      var key = it.CurrentKey;
      if (StoreKey.Compare(in key, in upper) >= 0)
        break;
      Array.Clear(row);
      codec.DecodeRow(in key, it.CurrentValue, row, transaction, virtuals: virtuals);
      if ((++part.Rows & 0xFFF) == 0)
        interruption.Check();
      for (var c = 0; c < width; ++c)
      {
        if (row[c].IsNull)
          ++part.Nulls[c];
        else
          part.Sketches[c].Add(HyperLogLog.Hash(in row[c]));
      }
    }
    return part;
  }
}
