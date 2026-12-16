using ZoneTree.Sql.Binding;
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
    var needed = TableCodec.IndexedOrdinalsOf(table, index, includeGuarded: true);
    // Follow virtual dependencies, stopping at stored inputs. On reopen
    // establish the baseline only after the referenced expressions bind.
    var inputs = Planner.BindGenerated(catalog.Functions, table, required: needed, reading: true);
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

  // A filtered view may have a second predicate on the outside. Its scan
  // needs both predicates' inputs, but can leave the other virtuals until
  // both filters have run. Keep the two predicates in their original order.
  public static VirtualColumns AfterPredicates(TableDef table, CatalogSnapshot catalog, bool[] needed,
      HashSet<int> predicates)
  {
    foreach (var column in table.Columns)
    {
      if (!column.IsVirtual || !needed[column.Ordinal] || predicates.Contains(column.Ordinal))
        continue;
      var available = new bool[needed.Length];
      foreach (var i in predicates)
        if ((uint)i < (uint)table.ColumnCount && table.Columns[i].IsVirtual)
          available[i] = true;
      var after = new VirtualColumns(table, catalog, needed, available);
      foreach (var i in predicates)
        after.Inputs[i] = true;
      return after;
    }
    return null;
  }

  // A virtual predicate must not force unrelated projection or SET values
  // on rows that it rejects. Carry shared dependencies through the filter.
  public static VirtualColumns ForFilteredScan(TableDef table, CatalogSnapshot catalog, bool[] needed,
      HashSet<int> predicate, out VirtualColumns before)
  {
    before = null;
    bool[] available = null;
    foreach (var i in predicate)
      if ((uint)i < (uint)table.ColumnCount && table.Columns[i].IsVirtual)
        (available ??= new bool[needed.Length])[i] = true;
    if (available == null)
      return ForRead(table, catalog, needed);

    before = new VirtualColumns(table, catalog, available);
    foreach (var (column, _) in before.expressions)
      available[column.Ordinal] = true;
    foreach (var column in table.Columns)
    {
      if (!column.IsVirtual || !needed[column.Ordinal] || available[column.Ordinal])
        continue;
      var after = new VirtualColumns(table, catalog, needed, available);
      for (var i = 0; i < after.Inputs.Length; ++i)
        after.Inputs[i] |= before.Inputs[i];
      return after;
    }
    // All requested virtual values were dependencies of the predicate.
    for (var i = 0; i < before.Inputs.Length; ++i)
      before.Inputs[i] |= needed[i] && !available[i];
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

  VirtualColumns(TableDef table, CatalogSnapshot catalog, bool[] needed, bool[] available = null)
  {
    Inputs = new bool[table.ColumnCount + (table.IsRowidTable ? 1 : 0)];
    if (needed == null)
      Array.Fill(Inputs, true);
    else
      Array.Copy(needed, Inputs, Math.Min(needed.Length, Inputs.Length));
    if (available != null)
      for (var i = 0; i < Inputs.Length; ++i)
        if (available[i])
          Inputs[i] = false;
    var bound = Planner.BindGenerated(catalog.Functions, table, required: Inputs, reading: true, available: available);
    foreach (var (ordinal, _) in bound)
      Inputs[ordinal] = false;
    expressions = ExpressionCompiler.CompileGenerated(table, bound);
  }

  public void Evaluate(DataChunk chunk, ExecContext context) => Evaluate(expressions, chunk, context);

  internal static void Evaluate((ColumnDef Column, VExpr Value)[] expressions, DataChunk chunk, ExecContext context)
  {
    chunk.ResetDeferred();
    foreach (var (column, expression) in expressions)
      Assign(column, expression.Evaluate(chunk, context), chunk.Columns[column.Ordinal], chunk.Count);
  }

  // The result may alias another column or be constant. Keep the output slot
  // independent of both before computing the next expression.
  static void Assign(ColumnDef column, Vector values, Vector target, int count)
  {
    if (column.DecimalScale >= 0)
    {
      for (var r = 0; r < count; ++r)
        target.Set(r, DecimalScale.Assign(values.Get(r), column));
    }
    else
      for (var r = 0; r < count; ++r)
        target.CopyRow(values, r, r);
  }

  internal sealed class Deferred : VExpr
  {
    readonly ColumnDef column;
    readonly VExpr expression;

    public Deferred(ColumnDef column, VExpr expression)
    {
      Type = column.Type;
      this.column = column;
      this.expression = expression;
    }

    public override Vector Evaluate(DataChunk input, ExecContext context)
    {
      SqlDepth.EnsureStack();
      input.Deferred ??= new (Vector, bool)[input.ColumnCount];
      ref var slot = ref input.Deferred[column.Ordinal];
      if (!slot.Ready)
      {
        (slot.Values ??= new Vector(Type, input.Count)).EnsureCapacity(input.Count);
        Assign(column, expression.Evaluate(input, context), slot.Values, input.Count);
        slot.Ready = true;
      }
      return slot.Values;
    }
  }

  // The enclosing conditional supplies just the selected rows. Share stored
  // vectors with it and keep one reusable slot per generated dependency.
  internal sealed class Conditional : VExpr
  {
    readonly (ColumnDef Column, VExpr Value)[] expressions;
    readonly int[] ordinals;
    readonly VExpr[] inputs;
    readonly DataChunk frame;

    public Conditional(BoundVirtual value, VExpr[] inputs)
    {
      Type = value.Type;
      this.inputs = inputs;
      ordinals = value.Ordinals;
      expressions = ExpressionCompiler.CompileGenerated(value.Table, value.Definitions);
      frame = new DataChunk(new Vector[value.Table.ColumnCount + 1], 0);
    }

    public override Vector Evaluate(DataChunk input, ExecContext context)
    {
      frame.Count = input.Count;
      foreach (var (column, _) in expressions)
        (frame.Columns[column.Ordinal] ??= new Vector(column.Type, input.Count)).EnsureCapacity(input.Count);
      try
      {
        for (var i = 0; i < inputs.Length; ++i)
          frame.Columns[ordinals[i]] = inputs[i].Evaluate(input, context);
        VirtualColumns.Evaluate(expressions, frame, context);
        return frame.Columns[expressions[^1].Column.Ordinal];
      }
      finally
      {
        foreach (var i in ordinals)
          frame.Columns[i] = null;
      }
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
