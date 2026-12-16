using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Catalog;

/// <summary>Checks membership before computing virtual values used only by the entry.</summary>
internal sealed class PartialIndex
{
  readonly IndexDef index;
  readonly VExpr predicate;
  readonly (ColumnDef Column, VExpr Value)[] generated = [];
  readonly DataChunk frame;
  readonly Lock gate = new();
  ExecContext context;

  /// <summary>Stored inputs and virtual values the predicate itself needs.</summary>
  public readonly int[] Inputs;

  public PartialIndex(IndexDef index)
  {
    this.index = index;
    var table = index.Table;
    var version = index.Functions.Version;
    var bound = new Binder(index.Functions).BindPartialIndex(index);
    predicate = new ExpressionCompiler(null).Compile(bound);
    var read = new HashSet<int>();
    BoundExprs.Columns(bound, read);
    if (table.HasVirtualColumns)
    {
      var available = new bool[table.ColumnCount + 1];
      foreach (var i in read)
        available[i] = true;
      var entry = new bool[available.Length];
      TableCodec.IncludeEntry(index, entry);
      var values = Planner.BindGenerated(index.Functions, table, required: entry, reading: true, available: available);
      generated = ExpressionCompiler.CompileGenerated(table, values);
      // The decoder must load the stored dependencies even on paths that
      // otherwise leave large values as out-of-row references.
      for (var i = 0; i < entry.Length; ++i)
        if (entry[i] && (i == table.ColumnCount || !table.Columns[i].IsVirtual))
          read.Add(i);
    }
    Inputs = [.. read];
    frame = new DataChunk([.. table.Columns.Select(c => c.Type), SqlType.Integer], 1) { Count = 1 };
    Interlocked.CompareExchange(ref index.PredicateVersion, version, -1);
  }

  public bool PrepareEntry(ZoneTreeSqlDatabase database, SqlValue[] row)
  {
    // Rebinding cannot change membership of rows already indexed.
    var previous = Volatile.Read(ref index.PredicateVersion);
    var current = index.Functions.Version;
    if (previous != current)
    {
      foreach (var node in SqlNodes.Descendants(index.Where))
        if (node is FunctionExpr call && index.Functions.ScalarChangedSince(call.Name, previous))
          throw ZoneTreeSqlException.Error($"function {call.Name} changed. Run REINDEX on partial index {index.Name}");
      Volatile.Write(ref index.PredicateVersion, current);
    }
    lock (gate)
    {
      context ??= new ExecContext { Database = database };
      context.StatementTime = default;
      try
      {
        foreach (var i in Inputs)
          frame.Columns[i].Set(0, in row[i]);
        var result = predicate.Evaluate(frame, context);
        if (result.IsNull(0) || result.I64[0] == 0)
          return false;
        if (generated.Length != 0)
        {
          VirtualColumns.Evaluate(generated, frame, context);
          foreach (var (column, _) in generated)
            row[column.Ordinal] = frame.Get(column.Ordinal, 0);
        }
        return true;
      }
      finally
      {
        foreach (var column in frame.Columns)
          if (column.Bytes != null)
            column.Bytes[0] = default;
      }
    }
  }
}
