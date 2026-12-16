using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>One reader's virtual expressions and the stored inputs needed to compute them.</summary>
internal sealed class VirtualColumns
{
  readonly (ColumnDef Column, VExpr Value)[] expressions;

  public bool[] Inputs { get; }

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
