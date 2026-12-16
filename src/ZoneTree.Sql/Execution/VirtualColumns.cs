using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>One reader's virtual expressions and the stored inputs needed to compute them.</summary>
internal sealed class VirtualColumns
{
  readonly (ColumnDef Column, VExpr Value)[] expressions;

  public bool[] Inputs { get; }

  // Rebinding a virtual expression changes the value in a scan, but cannot
  // change existing keys. Check only when binding a plan or opening a writer.
  public static bool IndexCurrent(IndexDef index, CatalogSnapshot catalog)
  {
    const long stale = -2;
    var version = Volatile.Read(ref index.VirtualVersion);
    var current = catalog.Functions.Version;
    if (version == current)
      return true;
    if (version == stale)
      return false;
    var table = index.Table;
    var needed = TableCodec.IndexedOrdinalsOf(table, index);
    // Follow virtual dependencies, stopping at stored inputs. On reopen
    // establish the baseline only after the referenced expressions bind.
    var inputs = Planner.BindGenerated(catalog, table, required: needed, reading: true);
    if (version >= 0)
      foreach (var (ordinal, _) in inputs)
        foreach (var node in SqlNodes.Descendants(table.Columns[ordinal].Generated))
          if (node is FunctionExpr call && catalog.Functions.ScalarChangedSince(call.Name, version))
          {
            Interlocked.Exchange(ref index.VirtualVersion, stale);
            return false;
          }
    Interlocked.CompareExchange(ref index.VirtualVersion, current, version);
    return true;
  }

  public static void RequireCurrentIndex(IndexDef index, CatalogSnapshot catalog)
  {
    if (!IndexCurrent(index, catalog))
      throw ZoneTreeSqlException.Error($"A function used by a virtual column changed. Run REINDEX on {index.Name}");
  }

  // A row to be rewritten must keep all base values, including fields that
  // no expression needs. Only virtual values can be omitted from this row.
  public static VirtualColumns ForWrite(TableDef table, CatalogSnapshot catalog, bool[] required)
  {
    var virtuals = ForRead(table, catalog, required);
    if (virtuals != null)
    {
      foreach (var column in table.Columns)
        if (!column.IsVirtual)
          virtuals.Inputs[column.Ordinal] = true;
      if (table.IsRowidTable)
        virtuals.Inputs[table.ColumnCount] = true;
    }
    return virtuals;
  }

  public static VirtualColumns ForRead(TableDef table, CatalogSnapshot catalog, bool[] needed = null)
  {
    if (table.HasVirtualColumns)
      foreach (var column in table.Columns)
        if (column.IsVirtual && (needed == null || needed[column.Ordinal]))
          return new VirtualColumns(table, catalog, needed);
    return null;
  }

  // A write already computes the virtuals needed for constraints and indexes.
  // Only bind additional values when the expression that reads them will run.
  public static VirtualColumns Additional(TableDef table, CatalogSnapshot catalog, HashSet<int> read,
      bool[] available, int offset = 0)
  {
    bool[] extra = null;
    foreach (var slot in read)
    {
      var i = slot - offset;
      if ((uint)i < (uint)table.ColumnCount && table.Columns[i].IsVirtual && !available[i])
        (extra ??= new bool[table.ColumnCount])[i] = true;
    }
    return extra == null ? null : new VirtualColumns(table, catalog, extra);
  }

  VirtualColumns(TableDef table, CatalogSnapshot catalog, bool[] needed)
  {
    Inputs = new bool[table.ColumnCount + (table.IsRowidTable ? 1 : 0)];
    if (needed == null)
      Array.Fill(Inputs, true);
    else
      Array.Copy(needed, Inputs, Math.Min(needed.Length, Inputs.Length));
    var bound = Planner.BindGenerated(catalog, table, required: Inputs, reading: true);
    var compiler = new ExpressionCompiler(null);
    expressions = new (ColumnDef, VExpr)[bound.Length];
    for (var i = 0; i < bound.Length; ++i)
    {
      var (ordinal, expression) = bound[i];
      expressions[i] = (table.Columns[ordinal], compiler.Compile(expression));
      Inputs[ordinal] = false;
    }
  }

  public void Evaluate(DataChunk chunk, ExecContext context)
  {
    foreach (var (column, expression) in expressions)
    {
      var values = expression.Evaluate(chunk, context);
      // The result may alias another column or be constant. Keep the scan's
      // output slot independent of both before computing the next expression.
      var target = chunk.Columns[column.Ordinal];
      if (column.DecimalScale >= 0)
      {
        for (var r = 0; r < chunk.Count; ++r)
          target.Set(r, DecimalScale.Assign(values.Get(r), column));
      }
      else
        for (var r = 0; r < chunk.Count; ++r)
          target.CopyRow(values, r, r);
    }
  }

  DataChunk single;
  ExecContext context;

  // Index maintenance, constraint checks and ANALYZE decode one row at a time.
  public void EvaluateRow(TableDef table, Span<SqlValue> row)
  {
    if (single == null)
    {
      var types = new SqlType[Inputs.Length];
      for (var i = 0; i < types.Length; ++i)
        types[i] = i < table.ColumnCount ? table.Columns[i].Type : SqlType.Integer;
      single = new DataChunk(types, 1) { Count = 1 };
      context = new ExecContext();
    }
    for (var i = 0; i < Inputs.Length; ++i)
      if (Inputs[i])
        single.Columns[i].Set(0, row[i]);
    Evaluate(single, context);
    foreach (var (column, _) in expressions)
      row[column.Ordinal] = single.Get(column.Ordinal, 0);
  }
}

/// <summary>Two rows in one expression scope, each with its own virtual inputs.</summary>
internal sealed class VirtualRowPair(VirtualColumns first, VirtualColumns second)
{
  DataChunk secondRow;

  public static VirtualRowPair Create(TableDef table, CatalogSnapshot catalog, HashSet<int> read,
      bool[] available, int width)
  {
    var left = VirtualColumns.Additional(table, catalog, read, available);
    var right = VirtualColumns.Additional(table, catalog, read, available, width);
    return left == null && right == null ? null : new VirtualRowPair(left, right);
  }

  public void Evaluate(DataChunk pair, ExecContext context)
  {
    first?.Evaluate(pair, context);
    if (second == null)
      return;
    // Share the second row's vectors. The executor can change between uses of a plan.
    var offset = pair.ColumnCount / 2;
    if (secondRow == null || secondRow.Columns[0] != pair.Columns[offset])
      secondRow = new DataChunk(pair.Columns[offset..], 1);
    second.Evaluate(secondRow, context);
  }
}

/// <summary>Populates the requested virtual slots in a scan batch before its consumers run.</summary>
internal sealed class VirtualColumnOp : Operator
{
  readonly Operator input;
  readonly VirtualColumns columns;

  public VirtualColumnOp(Operator input, VirtualColumns columns, bool[] needed)
  {
    this.input = input;
    this.columns = columns;
    Types = input.Types;
    Needed = needed;
  }

  public override bool[] Needed { get; }
  public override IEnumerable<Operator> Children => [input];
  public override void SetLimitHint(long rows) => input.SetLimitHint(rows);
  protected override void OpenCore(ExecContext context) => input.Open(context);
  public override void Close() => input.Close();
  public override string Describe() => "VIRTUAL COLUMNS";

  protected override DataChunk NextCore(ExecContext context)
  {
    var chunk = input.Next(context);
    if (chunk != null)
      columns.Evaluate(chunk, context);
    return chunk;
  }
}
