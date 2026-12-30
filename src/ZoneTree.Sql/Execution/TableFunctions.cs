using System.Text.Json;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>Streams foreign key violations on the statement's transaction, including its pending writes.</summary>
internal sealed class ForeignKeyCheckOp : Operator
{
  readonly CatalogSnapshot catalog;
  readonly VExpr argument;
  IEnumerator<(SqlValue Table, SqlValue Rowid, SqlValue Parent, int Id)> rows;
  DataChunk output;
  int limitHint = DataChunk.DefaultCapacity;
  int batch;

  public ForeignKeyCheckOp(CatalogSnapshot catalog, VExpr argument, SqlType[] types)
  {
    this.catalog = catalog;
    this.argument = argument;
    Types = types;
  }

  public override void SetLimitHint(long count) => limitHint = (int)Math.Clamp(count, 1, DataChunk.DefaultCapacity);

  protected override void OpenCore(ExecContext context)
  {
    Close();
    batch = limitHint;
    var table = argument?.Evaluate(DataChunk.OneRow, context).Get(0).TextValue;
    rows = Pragmas.ForeignKeyCheckRows(catalog, table, context.Transaction, context.Interruption).GetEnumerator();
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (rows == null)
      return null;
    context.CheckCancellation();
    if (!rows.MoveNext())
    {
      Close();
      return null;
    }
    output ??= NewChunk(Types);
    ResetNulls(output);
    var count = 0;
    do
    {
      var (table, rowid, parent, id) = rows.Current;
      output.Columns[0].Set(count, table);
      output.Columns[1].Set(count, rowid);
      output.Columns[2].Set(count, parent);
      output.Columns[3].I64[count++] = id;
    } while (count < batch && rows.MoveNext());
    if (count < batch)
      Close();
    // A filter can ask for more rows after discarding the first batch.
    batch = DataChunk.DefaultCapacity;
    output.Count = count;
    return output;
  }

  public override void Close()
  {
    rows?.Dispose();
    rows = null;
  }

  public override string Describe() => "SCAN pragma_foreign_key_check()";
}

/// <summary>
/// json_each and json_tree: a row per child of a JSON value, or per descendant, with
/// SQLite's columns key, value, type, atom, id, parent, fullkey and path.
/// </summary>
/// <remarks>
/// Columns are typed: key is TEXT, also for array indexes, and value and atom are TEXT as
/// ->> returns them (docs/differences.md). id numbers the nodes in visiting order.
/// </remarks>
internal sealed class JsonEachOp : Operator
{
  readonly VExpr[] arguments;

  readonly bool tree;

  readonly List<SqlValue[]> rows = [];

  int position;

  DataChunk output;

  public JsonEachOp(VExpr[] arguments, bool tree)
  {
    this.arguments = arguments;
    this.tree = tree;
    Types = [SqlType.Text, SqlType.Text, SqlType.Text, SqlType.Text, SqlType.Integer, SqlType.Integer, SqlType.Text, SqlType.Text];
  }

  protected override void OpenCore(ExecContext context)
  {
    rows.Clear();
    position = 0;
    var text = arguments[0].Evaluate(DataChunk.OneRow, context).Get(0);
    if (text.IsNull)
      return;
    var root = Json.Parse(text);
    var path = "$";
    var steps = Array.Empty<Json.Step>();
    if (arguments.Length > 1)
    {
      var p = arguments[1].Evaluate(DataChunk.OneRow, context).Get(0);
      if (p.IsNull)
        return;
      path = p.ToString();
      steps = Json.ParsePath(path);
      if (!Json.TryFind(root, steps, out root))
        return;
    }
    long id = 0;
    if (tree)
    {
      var key = steps.Length == 0 ? SqlValue.NullOf(SqlType.Text) : Key(steps[^1]);
      Walk(root, key, null, path, steps.Length == 0 ? "$" : Json.PathText(steps[..^1]), ref id);
      return;
    }
    switch (root.ValueKind)
    {
      case JsonValueKind.Object:
        foreach (var member in root.EnumerateObject())
        {
          var name = member.Name;
          Add(member.Value, SqlValue.Text(name), null, Json.PathText([.. steps, new Json.Step(name, 0, false, false)]), path, ref id);
        }
        break;
      case JsonValueKind.Array:
        var index = 0;
        foreach (var child in root.EnumerateArray())
        {
          var step = new Json.Step(null, index++, false, false);
          Add(child, Key(step), null, Json.PathText([.. steps, step]), path, ref id);
        }
        break;
      default:
        Add(root, SqlValue.NullOf(SqlType.Text), null, path, path, ref id);
        break;
    }
  }

  static SqlValue Key(in Json.Step step) =>
      step.IsKey ? SqlValue.Text(step.Key) : SqlValue.Text(step.Index.ToString(System.Globalization.CultureInfo.InvariantCulture));

  /// <summary>json_tree: the node, then its descendants depth first.</summary>
  void Walk(JsonElement node, SqlValue key, long? parent, string fullkey, string path, ref long id)
  {
    Parsing.SqlDepth.EnsureStack();
    var self = id;
    Add(node, key, parent, fullkey, path, ref id);
    switch (node.ValueKind)
    {
      case JsonValueKind.Object:
        foreach (var member in node.EnumerateObject())
        {
          var name = member.Name;
          Walk(member.Value, SqlValue.Text(name), self, fullkey + Json.PathText([new Json.Step(name, 0, false, false)])[1..], fullkey, ref id);
        }
        break;
      case JsonValueKind.Array:
        var index = 0;
        foreach (var child in node.EnumerateArray())
        {
          var label = (index++).ToString(System.Globalization.CultureInfo.InvariantCulture);
          Walk(child, SqlValue.Text(label), self, fullkey + "[" + label + "]", fullkey, ref id);
        }
        break;
    }
  }

  void Add(JsonElement node, SqlValue key, long? parent, string fullkey, string path, ref long id)
  {
    var container = node.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
    var value = Json.ToSqlText(node);
    rows.Add(
    [
      key,
      value,
      SqlValue.Text(Json.TypeName(node)),
      container ? SqlValue.NullOf(SqlType.Text) : value,
      SqlValue.Integer(id++),
      parent.HasValue ? SqlValue.Integer(parent.Value) : SqlValue.NullOf(SqlType.Integer),
      SqlValue.Text(fullkey),
      SqlValue.Text(path),
    ]);
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (position >= rows.Count)
      return null;
    output ??= NewChunk(Types);
    ResetNulls(output);
    var n = Math.Min(DataChunk.DefaultCapacity, rows.Count - position);
    for (var r = 0; r < n; ++r)
    {
      var row = rows[position + r];
      for (var c = 0; c < row.Length; ++c)
        output.Columns[c].Set(r, in row[c]);
    }
    output.Count = n;
    position += n;
    return output;
  }

  public override string Describe() => tree ? "SCAN json_tree" : "SCAN json_each";
}

/// <summary>
/// A table-valued function the application registered (<see cref="ZoneTreeSqlDatabase.CreateTableFunction"/>): when
/// the operator opens, the function adds its rows for the session that runs the statement, and the operator returns
/// them a chunk at a time. Without arguments the function runs once per execution, however often the plan opens the
/// operator (a nested loop's inner side, a subquery that runs again), so every read of it sees the same rows.
/// </summary>
internal sealed class HostTableFunctionOp : Operator
{
  readonly TableFunction function;

  readonly VExpr[] arguments;

  readonly SqlValue[] values;

  readonly ZoneTreeSqlTableRows rows;

  /// <summary>The execution whose rows <see cref="rows"/> holds, or -1.</summary>
  long execution = -1;

  int position;

  DataChunk output;

  public HostTableFunctionOp(TableFunction function, VExpr[] arguments)
  {
    this.function = function;
    this.arguments = arguments;
    values = new SqlValue[arguments.Length];
    rows = new ZoneTreeSqlTableRows(function);
    Types = function.Types;
  }

  protected override void OpenCore(ExecContext context)
  {
    position = 0;
    if (arguments.Length == 0 && execution == context.ExecutionId)
      return;
    execution = -1;
    for (var i = 0; i < arguments.Length; ++i)
      values[i] = arguments[i].Evaluate(DataChunk.OneRow, context).Get(0);
    rows.Clear();
    context.CheckCancellation();
    function.Function(context.Session, values, rows);
    execution = context.ExecutionId;
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    var stored = rows.Rows;
    if (position >= stored.Count)
      return null;
    context.CheckCancellation();
    output ??= NewChunk(Types);
    ResetNulls(output);
    var n = Math.Min(DataChunk.DefaultCapacity, stored.Count - position);
    for (var c = 0; c < Types.Length; ++c)
    {
      var source = stored.Columns[c];
      var target = output.Columns[c];
      for (var r = 0; r < n; ++r)
        target.CopyRow(source, position + r, r);
    }
    output.Count = n;
    position += n;
    return output;
  }

  public override string Describe() => $"SCAN {function.Name}()";
}

/// <summary>
/// A lateral join: runs its right side once per left row, with that row as the outer row
/// its table function's arguments read. Inner, or left: a left row with no right rows
/// comes out once with NULLs.
/// </summary>
internal sealed class ApplyOp : Operator
{
  readonly Operator left;

  readonly Operator right;

  readonly Parsing.JoinKind kind;

  readonly VExpr condition;

  readonly int leftWidth;

  DataChunk leftRows;
  DataChunk rightRows;
  int leftRow;
  int rightRow;
  bool rightOpen;
  bool matched;
  bool done;
  long limitHint = long.MaxValue;
  long remainingHint;
  DataChunk output;
  DataChunk batch;
  Vector mask;

  public ApplyOp(Operator left, Operator right, Parsing.JoinKind kind, VExpr condition)
  {
    this.left = left;
    this.right = right;
    this.kind = kind;
    this.condition = condition;
    leftWidth = left.Types.Length;
    Types = [.. left.Types, .. right.Types];
  }

  public override IEnumerable<Operator> Children => [left, right];

  public override void SetLimitHint(long rows) => limitHint = Math.Max(1, rows);

  protected override void OpenCore(ExecContext context)
  {
    left.Open(context);
    leftRows = rightRows = null;
    rightOpen = done = false;
    remainingHint = limitHint;
  }

  // Keep the current pair of input batches across calls. A single left
  // row can produce an entire series, including a series without a stop.
  protected override DataChunk NextCore(ExecContext context)
  {
    if (done)
      return null;
    var target = (int)Math.Min(remainingHint, DataChunk.DefaultCapacity);
    if (output == null || output.ColumnCount > 0 && output.Columns[0].Capacity < target)
      output = NewChunk(Types, Math.Max(64, target));
    ResetNulls(output);
    output.Count = 0;
    while (output.Count < target)
    {
      if (!rightOpen)
      {
        while (leftRows == null || leftRow == leftRows.Count)
        {
          leftRows = left.Next(context);
          leftRow = 0;
          if (leftRows == null)
          {
            done = true;
            return output.Count == 0 ? null : output;
          }
        }
        OpenRight(context);
      }
      if (rightRows == null || rightRow == rightRows.Count)
      {
        rightRows = right.Next(context);
        rightRow = 0;
        if (rightRows == null)
        {
          right.Close();
          rightOpen = false;
          if (!matched && kind == Parsing.JoinKind.Left)
            Emit();
          ++leftRow;
          continue;
        }
        if (rightRows.Count == 0)
          continue;
        if (condition != null)
          mask = EvaluateCondition(context);
      }
      while (rightRow < rightRows.Count && output.Count < target)
      {
        if (mask == null || !mask.IsNull(rightRow) && mask.I64[mask.IsConstant ? 0 : rightRow] != 0)
        {
          matched = true;
          Emit();
        }
        ++rightRow;
      }
    }
    // A filter above this join may still need more rows after the hint.
    remainingHint = remainingHint == target ? long.MaxValue : remainingHint - target;
    return output;
  }

  void OpenRight(ExecContext context)
  {
    // Only the table function's arguments bind against the extra left row.
    // Filters on its output and the ON condition see the enclosing query.
    context.PushOuter(leftRows, leftRow);
    try
    {
      if (limitHint != long.MaxValue)
        right.SetLimitHint(remainingHint - output.Count);
      right.Open(context);
      rightOpen = true;
      matched = false;
    }
    finally
    {
      context.PopOuter();
    }
  }

  Vector EvaluateCondition(ExecContext context)
  {
    // The left row is constant across the batch. Borrow the right vectors
    // until the next right.Next call instead of copying every candidate.
    if (batch == null)
    {
      batch = new DataChunk(new Vector[Types.Length], 0);
      for (var c = 0; c < leftWidth; ++c)
        batch.Columns[c] = new Vector(Types[c], 1);
    }
    for (var c = 0; c < leftWidth; ++c)
      batch.Columns[c].SetConstant(leftRows.Columns[c].Get(leftRow));
    rightRows.Columns.CopyTo(batch.Columns, leftWidth);
    batch.Count = rightRows.Count;
    batch.ResetDeferred();
    return condition.Evaluate(batch, context);
  }

  void Emit()
  {
    var n = output.Count++;
    for (var c = 0; c < leftWidth; ++c)
      output.Columns[c].CopyRow(leftRows.Columns[c], leftRow, n);
    if (rightRows == null)
    {
      for (var c = leftWidth; c < Types.Length; ++c)
        output.Columns[c].SetNull(n);
    }
    else
      for (var c = 0; c < rightRows.Columns.Length; ++c)
        output.Columns[leftWidth + c].CopyRow(rightRows.Columns[c], rightRow, n);
  }

  public override void Close()
  {
    if (rightOpen)
    {
      right.Close();
      rightOpen = false;
    }
    left.Close();
    leftRows = rightRows = null;
    mask = null;
  }

  public override string Describe() => kind == Parsing.JoinKind.Left ? "LEFT APPLY" : "APPLY";
}
