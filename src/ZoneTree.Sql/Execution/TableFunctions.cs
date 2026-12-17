using System.Text.Json;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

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

  readonly Queue<DataChunk> pending = new();

  readonly Stack<DataChunk> free = new();

  DataChunk returned;

  DataChunk current;

  DataChunk batch;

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

  protected override void OpenCore(ExecContext context)
  {
    left.Open(context);
    pending.Clear();
    current = null;
  }

  DataChunk Rent()
  {
    var c = free.Count > 0 ? free.Pop() : NewChunk(Types);
    ResetNulls(c);
    c.Count = 0;
    return c;
  }

  /// <summary>Copies a row of a combined batch into the output.</summary>
  void Emit(DataChunk source, int row)
  {
    current ??= Rent();
    var n = current.Count;
    for (var c = 0; c < Types.Length; ++c)
      current.Columns[c].CopyRow(source.Columns[c], row, n);
    current.Count = n + 1;
    if (current.Count == DataChunk.DefaultCapacity)
    {
      pending.Enqueue(current);
      current = null;
    }
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (returned != null)
    {
      free.Push(returned);
      returned = null;
    }
    while (pending.Count == 0)
    {
      var chunk = left.Next(context);
      if (chunk == null)
      {
        if (current == null)
          return null;
        pending.Enqueue(current);
        current = null;
        break;
      }
      for (var r = 0; r < chunk.Count; ++r)
        Join(chunk, r, context);
    }
    returned = pending.Dequeue();
    return returned;
  }

  void Join(DataChunk chunk, int r, ExecContext context)
  {
    var matched = false;
    batch ??= NewChunk(Types);
    // Only the table function's arguments bind against the extra left row.
    // Filters on its output and the ON condition see the enclosing query.
    context.PushOuter(chunk, r);
    try
    {
      right.Open(context);
    }
    finally
    {
      context.PopOuter();
    }
    try
    {
      DataChunk rc;
      while ((rc = right.Next(context)) != null)
      {
        if (rc.Count == 0)
          continue;
        ResetNulls(batch);
        for (var i = 0; i < rc.Count; ++i)
        {
          for (var c = 0; c < leftWidth; ++c)
            batch.Columns[c].CopyRow(chunk.Columns[c], r, i);
          for (var c = 0; c < rc.Columns.Length; ++c)
            batch.Columns[leftWidth + c].CopyRow(rc.Columns[c], i, i);
        }
        batch.Count = rc.Count;
        var mask = condition?.Evaluate(batch, context);
        for (var i = 0; i < batch.Count; ++i)
        {
          if (mask != null && (mask.IsNull(i) || mask.I64[mask.IsConstant ? 0 : i] == 0))
            continue;
          matched = true;
          Emit(batch, i);
        }
      }
    }
    finally
    {
      right.Close();
    }
    if (matched || kind != Parsing.JoinKind.Left)
      return;
    ResetNulls(batch);
    for (var c = 0; c < leftWidth; ++c)
      batch.Columns[c].CopyRow(chunk.Columns[c], r, 0);
    for (var c = leftWidth; c < Types.Length; ++c)
      batch.Columns[c].SetNull(0);
    batch.Count = 1;
    Emit(batch, 0);
  }

  public override void Close() => left.Close();

  public override string Describe() => kind == Parsing.JoinKind.Left ? "LEFT APPLY" : "APPLY";
}
