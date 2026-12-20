using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Expressions;

/// <summary>
/// Compiles bound expressions into vectorized expressions.
/// </summary>
internal sealed class ExpressionCompiler
{
  readonly Planner planner;

  public ExpressionCompiler(Planner planner)
  {
    this.planner = planner;
  }

  /// <summary>How deeply the expression being compiled nests (<see cref="Compile"/>).</summary>
  int depth;
  bool conditional;
  VBetweenValue betweenValue;

  VExpr[] deferred;

  // Compile each definition just once. A deferred dependency is a shared
  // expression over a branch's input, not a slot populated by the scan.
  internal static (ColumnDef Column, VExpr Value)[] CompileGenerated(TableDef table, BoundGenerated[] bound)
  {
    var compiler = new ExpressionCompiler(null);
    var count = bound.Length;
    foreach (var item in bound)
      if (item.Deferred)
        --count;
    var result = new (ColumnDef, VExpr)[count];
    var i = 0;
    foreach (var item in bound)
    {
      var column = table.Columns[item.Ordinal];
      var expression = compiler.Compile(item.Value);
      if (item.Deferred)
        (compiler.deferred ??= new VExpr[table.ColumnCount])[item.Ordinal] = new VirtualColumns.Deferred(column, expression);
      else
        result[i++] = (column, expression);
    }
    return result;
  }

  /// <summary>
  /// Compiles an expression. Evaluating it recurses as deeply as it nests, so in a deep one every
  /// <see cref="Operator.StackCheckInterval"/>-th level checks the thread's stack (<see cref="VStackCheck"/>);
  /// a shallower one has no check.
  /// </summary>
  public VExpr Compile(BoundExpr e)
  {
    SqlDepth.EnsureStack();
    ++depth;
    var compiled = CompileNode(e);
    if (depth % Operator.StackCheckInterval == 0)
      compiled = new VStackCheck(compiled);
    --depth;
    return compiled;
  }

  VExpr CompileNode(BoundExpr e)
  {
    switch (e)
    {
      case BoundColumn c:
        if (deferred != null && c.Index < deferred.Length && deferred[c.Index] is { } value)
          return value;
        return new VColumn(c.Index) { Type = c.Type };
      case BoundVirtual v:
        return new VCase(null, [new VIsNull(Compile(v.Key), true) { Type = SqlType.Boolean }],
            [new VirtualColumns.Conditional(v, v.Inputs.Select(Compile).ToArray())], null, v.Type);
      case BoundConstant c:
        return new VConstant(c.Value, c.Type);
      case BoundParameter p:
        return new VParameter(p.Index, p.Type);
      case BoundOuterColumn o:
        return new VOuterColumn(o.Depth, o.Index, o.Type);
      case BoundUnary u:
        return u.Op switch
        {
          UnaryOp.Negate => new VNegate(Compile(u.Operand)),
          UnaryOp.Not => new VNot(Compile(u.Operand)) { Type = SqlType.Boolean },
          _ => new VBitwiseNot(Compile(u.Operand)),
        };
      case BoundBinary b:
        return CompileBinary(b);
      case BoundIsNull n:
        return new VIsNull(Compile(n.Operand), n.Not) { Type = SqlType.Boolean };
      case BoundCast c:
        // Explicit TEXT to BOOLEAN uses the same parser as a BOOLEAN column.
        if (c.Truth || (c.Type == SqlType.Boolean && c.Operand.Type is not (SqlType.Boolean or SqlType.Text) && !c.Implicit))
          return new VTruth(Compile(c.Operand)) { Type = SqlType.Boolean };
        return new VCast(Compile(c.Operand), c.Type, c.Implicit, c.DecimalPrecision, c.DecimalScale, c.MaxLength);
      case BoundCase c:
        return new VCase(
            c.Operand == null ? null : Compile(c.Operand),
            c.Whens.Select(CompileBranch).ToArray(),
            c.Thens.Select(CompileBranch).ToArray(),
            c.Else == null ? null : CompileBranch(c.Else),
            c.Type,
            c.WhenCollations);
      case BoundInList { ListIndex: > 0 } i:
        return new VInParameter(Compile(i.Operand), i.ListIndex - 1, i.Not, i.Collation);
      case BoundInList i:
        return new VInList(Compile(i.Operand), i.Values.Select(Compile).ToArray(), i.Not, i.Collation, i.Values.All(v => v.IsConstant));
      case BoundBetween b:
        {
          var operand = Compile(b.Operand);
          var previous = betweenValue;
          betweenValue = new VBetweenValue { Type = operand.Type };
          try { return new VBetween(operand, betweenValue, Compile(b.Test)) { Type = SqlType.Boolean }; }
          finally { betweenValue = previous; }
        }
      case BoundBetweenValue:
        return betweenValue;
      case BoundLike l:
        return new VLike(Compile(l.Operand), Compile(l.Pattern), l.Escape == null ? null : Compile(l.Escape), l.Kind, l.Not, l.CaseSensitive);
      case BoundFunction { Function: { Registered: false, Name: "iif" } } f:
        return new VCase(null, [Compile(f.Arguments[0])], [CompileBranch(f.Arguments[1])], CompileBranch(f.Arguments[2]), f.Type);
      case BoundFunction { Function: { Registered: false, Name: "coalesce" or "ifnull" } } f:
        return new VCase(null, f.Arguments.Take(f.Arguments.Count - 1).Select(CompileBranch).ToArray(),
            null, CompileBranch(f.Arguments[^1]), f.Type);
      case BoundFunction f:
        return new VFunction(f.Function, f.Arguments.Select(Compile).ToArray());
      case BoundSubquery s:
        return CompileSubquery(s);
      case BoundAggregate:
        throw new InvalidOperationException("aggregate outside an aggregate node");
      default:
        throw new InvalidOperationException($"cannot compile {e.GetType().Name}");
    }
  }

  VExpr CompileBranch(BoundExpr e)
  {
    var previous = conditional;
    conditional = true;
    try { return Compile(e); }
    finally { conditional = previous; }
  }

  /// <summary>Compiles a subquery; the planner compiles one for the values of an index seek too.</summary>
  public VSubquery CompileSubquery(BoundSubquery s)
  {
    var v = new VSubquery(s, planner, s.Operand == null ? null : Compile(s.Operand));
    // Plan on this thread. A conditional subquery must wait for a selected row.
    // EnsureRun shares its result lazily across workers on first use.
    if (planner.PlanSubqueriesNow)
    {
      if (s.Correlated || conditional)
        v.BuildPlan();
      else
        planner.ShareSubquery(s);
    }
    return v;
  }

  VExpr CompileBinary(BoundBinary b)
  {
    if (b.Op == BinaryOp.And && CompileRange(b) is { } range)
      return range;
    var left = Compile(b.Left);
    var right = Compile(b.Right);
    switch (b.Op)
    {
      case BinaryOp.And:
        return new VAnd(left, right) { Type = SqlType.Boolean };
      case BinaryOp.Or:
        return new VOr(left, right) { Type = SqlType.Boolean };
      case BinaryOp.Concat:
        return new VConcat(left, right);
    }
    if (b.Op.IsArithmetic() || b.Op is BinaryOp.BitwiseAnd or BinaryOp.BitwiseOr or BinaryOp.ShiftLeft or BinaryOp.ShiftRight)
    {
      switch (b.Type)
      {
        case SqlType.Integer:
          return b.Op switch
          {
            BinaryOp.Add => new VInt64Binary<AddInt64>(left, right, SqlType.Integer),
            BinaryOp.Subtract => new VInt64Binary<SubtractInt64>(left, right, SqlType.Integer),
            BinaryOp.Multiply => new VInt64Binary<MultiplyInt64>(left, right, SqlType.Integer),
            BinaryOp.Divide => new VInt64Binary<DivideInt64>(left, right, SqlType.Integer),
            BinaryOp.Modulo => new VInt64Binary<ModuloInt64>(left, right, SqlType.Integer),
            BinaryOp.BitwiseAnd => new VInt64Binary<BitAndInt64>(left, right, SqlType.Integer),
            BinaryOp.BitwiseOr => new VInt64Binary<BitOrInt64>(left, right, SqlType.Integer),
            BinaryOp.ShiftLeft => new VInt64Binary<ShiftLeftInt64>(left, right, SqlType.Integer),
            _ => new VInt64Binary<ShiftRightInt64>(left, right, SqlType.Integer),
          };
        case SqlType.Real:
          return b.Op switch
          {
            BinaryOp.Add => new VDoubleBinary<AddDouble>(left, right),
            BinaryOp.Subtract => new VDoubleBinary<SubtractDouble>(left, right),
            BinaryOp.Multiply => new VDoubleBinary<MultiplyDouble>(left, right),
            BinaryOp.Divide => new VDoubleBinary<DivideDouble>(left, right),
            _ => new VDoubleBinary<ModuloDouble>(left, right),
          };
        case SqlType.Decimal:
          return new VDecimalBinary(left, right, b.Op);
        default:
          throw ZoneTreeSqlException.Error($"cannot apply {b.Op.Symbol()} to {b.Type.DeclaredName()}");
      }
    }
    // Comparisons.
    var operandType = b.Left.Type == SqlType.Null ? b.Right.Type : b.Left.Type;
    var nullSafe = b.Op is BinaryOp.Is or BinaryOp.IsNot;
    if (!nullSafe && operandType.Physical() == PhysicalType.Int64 && b.Right.Type != SqlType.Real)
    {
      return b.Op switch
      {
        BinaryOp.Equal => new VInt64Compare<EqualOp>(left, right),
        BinaryOp.NotEqual => new VInt64Compare<NotEqualOp>(left, right),
        BinaryOp.Less => new VInt64Compare<LessOp>(left, right),
        BinaryOp.LessOrEqual => new VInt64Compare<LessOrEqualOp>(left, right),
        BinaryOp.Greater => new VInt64Compare<GreaterOp>(left, right),
        _ => new VInt64Compare<GreaterOrEqualOp>(left, right),
      };
    }
    var collation = b.Collation;
    return b.Op switch
    {
      BinaryOp.Equal or BinaryOp.Is => new VGenericCompare<EqualOp>(left, right, collation, nullSafe),
      BinaryOp.NotEqual or BinaryOp.IsNot => new VGenericCompare<NotEqualOp>(left, right, collation, nullSafe),
      BinaryOp.Less => new VGenericCompare<LessOp>(left, right, collation),
      BinaryOp.LessOrEqual => new VGenericCompare<LessOrEqualOp>(left, right, collation),
      BinaryOp.Greater => new VGenericCompare<GreaterOp>(left, right, collation),
      _ => new VGenericCompare<GreaterOrEqualOp>(left, right, collation),
    };
  }

  /// <summary>
  /// x &gt;= a AND x &lt;= b (BETWEEN, or written out, either bound strict, the terms in either
  /// order) over one column of integers, dates, times, timestamps or reals and constant
  /// bounds of its type: one range kernel. Null when the AND has another shape.
  /// </summary>
  VExpr CompileRange(BoundBinary and)
  {
    if (and.Left is not BoundBinary first || and.Right is not BoundBinary second ||
        !RangeTerm(first, out var x, out var op1, out var k1) || !RangeTerm(second, out var y, out var op2, out var k2) ||
        x.Index != y.Index || x.Type != y.Type || k1.Type != x.Type || k2.Type != x.Type ||
        x.Type is not (SqlType.Integer or SqlType.Real or SqlType.Date or SqlType.Time or SqlType.Timestamp))
      return null;
    var firstIsLow = op1 is BinaryOp.Greater or BinaryOp.GreaterOrEqual;
    var secondIsLow = op2 is BinaryOp.Greater or BinaryOp.GreaterOrEqual;
    if (firstIsLow == secondIsLow)
      return null;
    var (lowOp, low, highOp, high) = firstIsLow ? (op1, k1, op2, k2) : (op2, k2, op1, k1);
    var operand = Compile(x);
    var lowExpr = Compile(low);
    var highExpr = Compile(high);
    var fallback = new VAnd(Compile(and.Left), Compile(and.Right)) { Type = SqlType.Boolean };
    return (lowOp == BinaryOp.Greater, highOp == BinaryOp.Less) switch
    {
      (false, false) => new VRange<GreaterOrEqualOp, LessOrEqualOp>(operand, lowExpr, highExpr, fallback),
      (true, false) => new VRange<GreaterOp, LessOrEqualOp>(operand, lowExpr, highExpr, fallback),
      (false, true) => new VRange<GreaterOrEqualOp, LessOp>(operand, lowExpr, highExpr, fallback),
      _ => new VRange<GreaterOp, LessOp>(operand, lowExpr, highExpr, fallback),
    };
  }

  /// <summary>A comparison of a column with a constant, as column op constant: a constant on the left mirrors the operator.</summary>
  static bool RangeTerm(BoundBinary b, out BoundColumn column, out BinaryOp op, out BoundExpr constant)
  {
    column = null;
    op = b.Op;
    constant = null;
    if (b.Op is not (BinaryOp.Less or BinaryOp.LessOrEqual or BinaryOp.Greater or BinaryOp.GreaterOrEqual))
      return false;
    if (b.Left is BoundColumn l && b.Right.IsConstant)
    {
      column = l;
      constant = b.Right;
      return true;
    }
    if (b.Right is BoundColumn r && b.Left.IsConstant)
    {
      column = r;
      constant = b.Left;
      op = b.Op switch
      {
        BinaryOp.Less => BinaryOp.Greater,
        BinaryOp.LessOrEqual => BinaryOp.GreaterOrEqual,
        BinaryOp.Greater => BinaryOp.Less,
        _ => BinaryOp.LessOrEqual,
      };
      return true;
    }
    return false;
  }
}

/// <summary>
/// A scalar, EXISTS or IN subquery. An uncorrelated subquery runs once per execution;
/// a correlated one runs per row with the row pushed as the outer row.
/// </summary>
internal sealed class VSubquery : VExpr
{
  readonly BoundSubquery subquery;

  readonly Planner planner;

  readonly VExpr operand;

  readonly SqlType setType;

  Operator plan;

  long cachedExecution = -1;

  SqlValue cachedScalar;

  bool cachedExists;

  HashSet<ByteKey> cachedSet;

  bool cachedSetHasNull;

  // An index seek needs a representative original value for each collated
  // key. A registered collation's sort key need not itself be valid text.
  List<SqlValue> seekValues;
  byte[] scratch;

  /// <summary>What the uncorrelated IN set reserved from a memory limit.</summary>
  MemoryHold held;

  readonly Storage.KeyBuilder builder;

  public VSubquery(BoundSubquery subquery, Planner planner, VExpr operand)
  {
    this.subquery = subquery;
    this.planner = planner;
    this.operand = operand;
    if (subquery.Kind == SubqueryKind.In && !subquery.Correlated)
    {
      setType = subquery.Plan.Columns[0].Type;
      builder = new();
    }
    Type = subquery.Type;
  }

  Operator Plan => plan ??= BuildOperator();

  Operator BuildOperator()
  {
    var op = planner.BuildSubquery(subquery);
    // An uncorrelated IN subquery reads its whole result: over a large scan, in parallel.
    if (subquery.Kind == SubqueryKind.In && !subquery.Correlated)
      op = planner.GatherBuildSide(subquery.Plan, [], op);
    // EXISTS needs one row: scans start with a batch of one.
    if (subquery.Kind == SubqueryKind.Exists)
      op.SetLimitHint(1);
    else if (subquery.Kind == SubqueryKind.Scalar)
      ProjectOp.LimitScalar(op);
    return op;
  }

  public void BuildPlan() => _ = Plan;

  /// <summary>Cache once per execution, or once per returned row for a read of the target.</summary>
  void EnsureRun(ExecContext context)
  {
    var execution = subquery.ReadsReturningTarget ? context.ReturningExecutionId : context.ExecutionId;
    if (cachedExecution == execution)
      return;
    if (context.SharedSubqueries is { } shared)
      Restore((Captured)shared.GetOrAdd(ResultKey, _ => new Lazy<object>(() =>
      {
        Run(context);
        return Capture();
      })).Value);
    else
      Run(context);
    cachedExecution = execution;
  }

  /// <summary>
  /// The distinct values an uncorrelated IN subquery returns, without NULL, typed as type:
  /// the keys an index seek reads x IN (SELECT ...) by.
  /// </summary>
  public List<SqlValue> InValues(ExecContext context, SqlType type)
  {
    EnsureRun(context);
    if (seekValues != null)
      return seekValues;
    var values = new List<SqlValue>(cachedSet.Count);
    foreach (var key in cachedSet)
      values.Add(new Storage.KeyReader(key.Bytes).Read(type));
    return values;
  }

  public BoundSubquery Bound => subquery;

  /// <summary>
  /// What identifies an uncorrelated subquery's result: its plan and how it is read.
  /// Copies of an expression share the plan but not the bound node.
  /// </summary>
  public object ResultKey => (subquery.Plan, subquery.Kind);

  /// <summary>Runs an uncorrelated subquery and captures its result, for parallel workers to share.</summary>
  public object Compute(ExecContext context)
  {
    Run(context);
    return Capture();
  }

  public override Vector Evaluate(DataChunk input, ExecContext context)
  {
    var operandVector = operand?.Evaluate(input, context);
    if (!subquery.Correlated)
    {
      EnsureRun(context);
      if (subquery.Kind != SubqueryKind.In)
      {
        var c = ConstantResult();
        if (subquery.Kind == SubqueryKind.Exists)
          c.I64[0] = cachedExists != subquery.Not ? 1 : 0;
        else
          c.Set(0, in cachedScalar);
        return c;
      }
    }
    var count = operandVector != null && operandVector.IsConstant && !subquery.Correlated ? 1 : Math.Max(input.Count, 1);
    using var builds = subquery.Correlated && context.Memory != null && count > 1
        ? new ExecContext.BuildScope(context) : default;
    var o = count == 1 && (operandVector?.IsConstant ?? false) ? ConstantResult() : Result(count);
    for (var i = 0; i < count; ++i)
    {
      if (subquery.Correlated)
      {
        context.PushOuter(input, i);
        try
        {
          if (subquery.Kind == SubqueryKind.In)
          {
            o.Set(i, Probe(context, operandVector.Get(i)));
            continue;
          }
          Run(context);
        }
        finally
        {
          context.PopOuter();
        }
      }
      switch (subquery.Kind)
      {
        case SubqueryKind.Scalar:
          o.Set(i, in cachedScalar);
          break;
        case SubqueryKind.Exists:
          o.I64[i] = cachedExists != subquery.Not ? 1 : 0;
          break;
        default:
          {
            if (subquery.NeverMatches)
            {
              if (cachedSetHasNull)
                o.SetNull(i);
              else
                o.I64[i] = subquery.Not ? 1 : 0;
              break;
            }
            if (operandVector.IsNull(i))
            {
              if (!cachedSetHasNull && cachedSet.Count == 0)
                o.I64[i] = subquery.Not ? 1 : 0;
              else
                o.SetNull(i);
              break;
            }
            var value = operandVector.Get(i);
            var found = Contains(value);
            if (found)
              o.I64[i] = subquery.Not ? 0 : 1;
            else if (cachedSetHasNull)
              o.SetNull(i);
            else
              o.I64[i] = subquery.Not ? 1 : 0;
            break;
          }
      }
    }
    return o;
  }

  // A correlated IN has just one probe per run. Compare as the input
  // arrives so no set or reservation survives into the next outer row.
  SqlValue Probe(ExecContext context, in SqlValue probe)
  {
    SqlDepth.EnsureStack();
    var op = Plan;
    op.Open(context);
    try
    {
      var unknown = false;
      var found = false;
      DataChunk chunk;
      while ((chunk = op.Next(context)) != null)
      {
        // Finish evaluating the subquery even after a match, as for a cached set.
        if (found)
          continue;
        var values = chunk.Columns[0];
        for (var r = 0; r < chunk.Count; ++r)
        {
          // NeverMatches has a placeholder NULL operand. Only an actual
          // NULL in the results makes that comparison unknown.
          if (values.IsNull(r) || probe.IsNull && !subquery.NeverMatches)
            unknown = true;
          else if (!subquery.NeverMatches && Comparison.Compare(probe, values.Get(r), subquery.Collation) == 0)
          {
            found = true;
            break;
          }
        }
      }
      return !found && unknown ? SqlValue.NullOf(SqlType.Boolean) : SqlValue.Boolean(found != subquery.Not);
    }
    finally
    {
      op.Close();
    }
  }

  void Encode(in SqlValue value)
  {
    builder.Clear();
    if (value.Type == SqlType.Text && subquery.Collation != Collation.Binary)
      builder.WriteText(Comparison.Collate(value.Span, subquery.Collation, ref scratch));
    else
      builder.Write(in value, value.Type, false);
  }

  bool Contains(SqlValue value)
  {
    // The set keeps its projected type. A lossy conversion is a miss,
    // which still has to observe NULLs on the right of IN or NOT IN.
    if (value.Type != setType)
    {
      if (!Comparison.TryEqualityKey(value, setType, out var key))
        return false;
      value = key;
    }
    Encode(in value);
    return cachedSet.GetAlternateLookup<ReadOnlySpan<byte>>().Contains(builder.Span);
  }

  /// <summary>An uncorrelated subquery's result, shared by the copies of a parallel pipeline.</summary>
  sealed record Captured(SqlValue Scalar, bool Exists, HashSet<ByteKey> Set, bool SetHasNull, List<SqlValue> Values);

  Captured Capture() => new(cachedScalar, cachedExists, cachedSet, cachedSetHasNull, seekValues);

  void Restore(Captured c)
  {
    cachedScalar = c.Scalar;
    cachedExists = c.Exists;
    cachedSet = c.Set;
    cachedSetHasNull = c.SetHasNull;
    seekValues = c.Values;
  }

  void Run(ExecContext context)
  {
    // The subquery's plan runs inside the plan that evaluates it: subqueries in subqueries recurse as deep as they nest.
    SqlDepth.EnsureStack();
    var op = Plan;
    op.Open(context);
    try
    {
      switch (subquery.Kind)
      {
        case SubqueryKind.Scalar:
          {
            cachedScalar = SqlValue.NullOf(Type);
            var chunk = op.Next(context);
            while (chunk != null && chunk.Count == 0)
              chunk = op.Next(context);
            if (chunk != null)
              cachedScalar = chunk.Columns[0].Get(0);
            break;
          }
        case SubqueryKind.Exists:
          {
            cachedExists = false;
            DataChunk chunk;
            while ((chunk = op.Next(context)) != null)
            {
              if (chunk.Count > 0)
              {
                cachedExists = true;
                break;
              }
            }
            break;
          }
        default:
          {
            cachedSet ??= new HashSet<ByteKey>(ByteKeyComparer.Instance);
            cachedSet.Clear();
            if (subquery.Collation != Collation.Binary && (operand == null || context.SharedSubqueries != null))
              (seekValues ??= []).Clear();
            cachedSetHasNull = false;
            held.Release();
            var lookup = cachedSet.GetAlternateLookup<ReadOnlySpan<byte>>();
            DataChunk chunk;
            while ((chunk = op.Next(context)) != null)
            {
              var v = chunk.Columns[0];
              long bytes = 0;
              for (var r = 0; r < chunk.Count; ++r)
              {
                if (v.IsNull(r))
                {
                  cachedSetHasNull = true;
                  continue;
                }
                if (subquery.NeverMatches)
                  continue;
                var value = v.Get(r);
                Encode(in value);
                // The span lookup copies a key only on its first insertion.
                if (!lookup.Add(builder.Span))
                  continue;
                bytes += 64L + builder.Length;
                if (seekValues != null)
                {
                  seekValues.Add(value);
                  bytes += 32L + value.Span.Length;
                }
              }
              if (bytes != 0 && context.Memory is { } memory)
                held.Add(memory, bytes);
            }
            break;
          }
      }
    }
    finally
    {
      op.Close();
    }
  }
}

/// <summary>Compares byte keys by value, with span lookups that do not allocate.</summary>
internal sealed class ByteKeyComparer : IEqualityComparer<ByteKey>, IAlternateEqualityComparer<ReadOnlySpan<byte>, ByteKey>
{
  public static readonly ByteKeyComparer Instance = new();

  public bool Equals(ByteKey x, ByteKey y) => x.Bytes.AsSpan().SequenceEqual(y.Bytes);

  public int GetHashCode(ByteKey obj) => Hash(obj.Bytes);

  public bool Equals(ReadOnlySpan<byte> alternate, ByteKey other) => alternate.SequenceEqual(other.Bytes);

  public int GetHashCode(ReadOnlySpan<byte> alternate) => Hash(alternate);

  public ByteKey Create(ReadOnlySpan<byte> alternate) => new(alternate.ToArray());

  public static int Hash(ReadOnlySpan<byte> bytes)
  {
    var h = new HashCode();
    h.AddBytes(bytes);
    return h.ToHashCode();
  }
}

/// <summary>Evaluates constant expressions at bind time.</summary>
internal static class ConstantEvaluator
{
  public static SqlValue Evaluate(BoundExpr e)
  {
    var compiled = new ExpressionCompiler(null).Compile(e);
    var context = new ExecContext { StatementTime = DateTime.UtcNow };
    var v = compiled.Evaluate(DataChunk.OneRow, context);
    return v.Get(0);
  }
}
