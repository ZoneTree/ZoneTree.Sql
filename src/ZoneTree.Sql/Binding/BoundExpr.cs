using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Types;
using SortKey = ZoneTree.Sql.Planning.SortKey;

namespace ZoneTree.Sql.Binding;

/// <summary>
/// A bound expression: names resolved, types known.
/// </summary>
internal abstract class BoundExpr
{
  public SqlType Type { get; set; }

  /// <summary>The collation the expression carries, for comparisons and ordering.</summary>
  public Collation Collation { get; set; }

  /// <summary>Even an explicit BINARY takes precedence over a column's declared collation.</summary>
  public bool ExplicitCollation { get; set; }

  public bool HasColumnCollation => this is BoundColumn or BoundOuterColumn or BoundVirtual;

  /// <summary>The first explicit COLLATE in a text expression wins.</summary>
  public void InheritCollation(BoundExpr child)
  {
    if (!ExplicitCollation && child is { ExplicitCollation: true })
    {
      Collation = child.Collation;
      ExplicitCollation = true;
    }
  }

  public BoundExpr WithCollation(Collation collation)
  {
    // Applying COLLATE to a boolean result cannot change how the predicate compared its inputs.
    if (Type == SqlType.Boolean)
      return this;
    var copy = (BoundExpr)MemberwiseClone();
    copy.Collation = collation;
    copy.ExplicitCollation = true;
    return copy;
  }

  /// <summary>True when the expression reads no column, outer column or volatile function.</summary>
  public virtual bool IsConstant => false;

  /// <summary>Visits the direct children.</summary>
  public virtual IEnumerable<BoundExpr> Children => [];
}

/// <summary>A column of the input row, by position.</summary>
internal sealed class BoundColumn : BoundExpr
{
  public int Index { get; set; }

  /// <summary>The output slot of a JSON aggregate in this SELECT.</summary>
  public bool IsJson { get; set; }

  /// <summary>For diagnostics: the column name.</summary>
  public string Name { get; set; }

  /// <summary>The table column this reads, when it reads one directly.</summary>
  public ColumnDef Source { get; set; }

  public override string ToString() => Name ?? "#" + Index;
}

internal readonly record struct BoundGenerated(int Ordinal, BoundExpr Value)
{
  public bool Deferred { get; init; }
}

/// <summary>A conditional read. Only the stored inputs belong to the surrounding query's scope.</summary>
internal sealed class BoundVirtual : BoundExpr
{
  public TableDef Table { get; init; }
  public BoundGenerated[] Definitions { get; init; }
  public int[] Ordinals { get; init; }
  public BoundExpr Key { get; set; }
  public List<BoundExpr> Inputs { get; set; }

  public override IEnumerable<BoundExpr> Children => Inputs.Append(Key);

  public BoundVirtual Map(Func<BoundExpr, BoundExpr> map)
  {
    var copy = (BoundVirtual)MemberwiseClone();
    copy.Key = map(Key);
    copy.Inputs = Inputs.Select(map).ToList();
    return copy;
  }
}

/// <summary>A column of an enclosing query's row, in a correlated subquery.</summary>
internal sealed class BoundOuterColumn : BoundExpr
{
  /// <summary>1 for the directly enclosing query.</summary>
  public int Depth { get; set; }

  public int Index { get; set; }

  /// <summary>A shared reference only needs to move to its grouped slot once.</summary>
  public bool Lifted { get; set; }
  public bool IsJson { get; set; }

  public string Name { get; set; }
}

internal sealed class BoundConstant : BoundExpr
{
  public SqlValue Value { get; set; }

  /// <summary>A string literal as written, which adapts to the type its context needs.</summary>
  public bool IsLiteral { get; set; }

  /// <summary>Folded from a JSON function: JSON text, which JSON functions embed as JSON.</summary>
  public bool IsJson { get; set; }

  /// <summary>
  /// A numeric literal's digits as written, for a REAL literal: converted to DECIMAL, the
  /// literal is exact, as in PostgreSQL, rather than the nearest double.
  /// </summary>
  public string NumericText { get; set; }

  public override bool IsConstant => true;

  public override string ToString() => Value.ToString();
}

internal sealed class BoundParameter : BoundExpr
{
  /// <summary>The 0-based parameter slot.</summary>
  public int Index { get; set; }

  public BoundParameter WithType(SqlType type) =>
      new() { Index = Index, Type = type, Collation = Collation, ExplicitCollation = ExplicitCollation };

  public override bool IsConstant => true;
}

internal enum UnaryOp : byte
{
  Negate,
  Not,
  BitwiseNot,
}

internal sealed class BoundUnary : BoundExpr
{
  public UnaryOp Op { get; set; }

  public BoundExpr Operand { get; set; }

  public override bool IsConstant => Operand.IsConstant;

  public override IEnumerable<BoundExpr> Children => [Operand];
}

internal enum BinaryOp : byte
{
  Add,
  Subtract,
  Multiply,
  Divide,
  Modulo,
  Concat,
  Equal,
  NotEqual,
  Less,
  LessOrEqual,
  Greater,
  GreaterOrEqual,
  And,
  Or,
  BitwiseAnd,
  BitwiseOr,
  ShiftLeft,
  ShiftRight,
  /// <summary>IS: equality where NULL equals NULL.</summary>
  Is,
  IsNot,
}

internal static class BinaryOps
{
  public static bool IsComparison(this BinaryOp op) =>
      op is BinaryOp.Equal or BinaryOp.NotEqual or BinaryOp.Less or BinaryOp.LessOrEqual
      or BinaryOp.Greater or BinaryOp.GreaterOrEqual or BinaryOp.Is or BinaryOp.IsNot;

  public static bool IsArithmetic(this BinaryOp op) =>
      op is BinaryOp.Add or BinaryOp.Subtract or BinaryOp.Multiply or BinaryOp.Divide or BinaryOp.Modulo;

  /// <summary>The comparison with its operands swapped: a &lt; b is b &gt; a.</summary>
  public static BinaryOp Flip(this BinaryOp op) => op switch
  {
    BinaryOp.Less => BinaryOp.Greater,
    BinaryOp.LessOrEqual => BinaryOp.GreaterOrEqual,
    BinaryOp.Greater => BinaryOp.Less,
    BinaryOp.GreaterOrEqual => BinaryOp.LessOrEqual,
    _ => op,
  };

  public static string Symbol(this BinaryOp op) => op switch
  {
    BinaryOp.Add => "+",
    BinaryOp.Subtract => "-",
    BinaryOp.Multiply => "*",
    BinaryOp.Divide => "/",
    BinaryOp.Modulo => "%",
    BinaryOp.Concat => "||",
    BinaryOp.Equal => "=",
    BinaryOp.NotEqual => "<>",
    BinaryOp.Less => "<",
    BinaryOp.LessOrEqual => "<=",
    BinaryOp.Greater => ">",
    BinaryOp.GreaterOrEqual => ">=",
    BinaryOp.And => "AND",
    BinaryOp.Or => "OR",
    BinaryOp.BitwiseAnd => "&",
    BinaryOp.BitwiseOr => "|",
    BinaryOp.ShiftLeft => "<<",
    BinaryOp.ShiftRight => ">>",
    BinaryOp.Is => "IS",
    BinaryOp.IsNot => "IS NOT",
    _ => "?",
  };
}

internal sealed class BoundBinary : BoundExpr
{
  public BinaryOp Op { get; set; }

  public BoundExpr Left { get; set; }

  public BoundExpr Right { get; set; }

  public override bool IsConstant => Left.IsConstant && Right.IsConstant;

  public override IEnumerable<BoundExpr> Children => [Left, Right];
}

internal sealed class BoundIsNull : BoundExpr
{
  public BoundExpr Operand { get; set; }

  public bool Not { get; set; }

  public override bool IsConstant => Operand.IsConstant;

  public override IEnumerable<BoundExpr> Children => [Operand];
}

internal sealed class BoundCast : BoundExpr
{
  public BoundExpr Operand { get; set; }

  /// <summary>An implicit, lossless conversion rather than CAST.</summary>
  public bool Implicit { get; set; }

  /// <summary>A number used as a condition: x &lt;&gt; 0.</summary>
  public bool Truth { get; set; }

  /// <summary>A value stored into a column: a failed conversion is a datatype constraint error.</summary>
  public bool Store { get; set; }

  /// <summary>CAST(x AS DECIMAL(p, s)): the precision p, or -1 for any other cast.</summary>
  public int DecimalPrecision { get; set; } = -1;

  /// <summary>CAST(x AS DECIMAL(p, s)): the scale s, or -1 for any other cast.</summary>
  public int DecimalScale { get; set; } = -1;

  /// <summary>CAST(x AS VARCHAR(n)): the characters, or bytes of a blob, each value is cut to, or -1.</summary>
  public int MaxLength { get; set; } = -1;

  public override bool IsConstant => Operand.IsConstant;

  public override IEnumerable<BoundExpr> Children => [Operand];
}

internal sealed class BoundCase : BoundExpr
{
  /// <summary>Simple CASE compares its operand with each WHEN as a separate equality.</summary>
  public Collation[] WhenCollations { get; set; }

  /// <summary>CASE x WHEN ...: the operand, or null for CASE WHEN ...</summary>
  public BoundExpr Operand { get; set; }

  public List<BoundExpr> Whens { get; set; } = [];

  public List<BoundExpr> Thens { get; set; } = [];

  public BoundExpr Else { get; set; }

  public override bool IsConstant =>
      (Operand?.IsConstant ?? true) && Whens.All(x => x.IsConstant) && Thens.All(x => x.IsConstant) && (Else?.IsConstant ?? true);

  public override IEnumerable<BoundExpr> Children
  {
    get
    {
      if (Operand != null)
        yield return Operand;
      foreach (var w in Whens)
        yield return w;
      foreach (var t in Thens)
        yield return t;
      if (Else != null)
        yield return Else;
    }
  }
}

internal sealed class BoundInList : BoundExpr
{
  // 1-based, or zero for a SQL expression list. Keep the parameter in Values
  // so expression visitors see the dependency and never constant-fold it.
  public int ListIndex { get; set; }

  public BoundExpr Operand { get; set; }

  public List<BoundExpr> Values { get; set; } = [];

  public bool Not { get; set; }

  public override bool IsConstant => Operand.IsConstant && Values.All(x => x.IsConstant);

  public override IEnumerable<BoundExpr> Children => [Operand, .. Values];
}

// Keep both comparisons together if repeating the left expression could
// yield another value. Each comparison can still use its own coercions.
internal sealed class BoundBetween(BoundExpr operand, BoundExpr test) : BoundExpr
{
  public BoundExpr Operand { get; } = operand;

  public BoundExpr Test { get; } = test;

  public override IEnumerable<BoundExpr> Children => [Operand, Test];
}

internal sealed class BoundBetweenValue : BoundExpr
{
  public SqlType Spells { get; init; }
}

internal sealed class BoundLike : BoundExpr
{
  public LikeKind Kind { get; set; }

  public BoundExpr Operand { get; set; }

  public BoundExpr Pattern { get; set; }

  public BoundExpr Escape { get; set; }

  public bool Not { get; set; }

  public bool CaseSensitive { get; set; }

  public override bool IsConstant => Operand.IsConstant && Pattern.IsConstant && (Escape?.IsConstant ?? true);

  public override IEnumerable<BoundExpr> Children =>
      Escape == null ? [Operand, Pattern] : [Operand, Pattern, Escape];
}

internal sealed class BoundFunction : BoundExpr
{
  public ScalarFunction Function { get; set; }

  public List<BoundExpr> Arguments { get; set; } = [];

  public override bool IsConstant => Function.Deterministic && Arguments.All(x => x.IsConstant);

  public override IEnumerable<BoundExpr> Children => Arguments;
}

internal enum SubqueryKind : byte
{
  Scalar,
  Exists,
  In,
}

/// <summary>A subquery inside an expression.</summary>
internal sealed class BoundSubquery : BoundExpr
{
  public SubqueryKind Kind { get; set; }

  public LogicalNode Plan { get; set; }

  /// <summary>The operand of x IN (SELECT ...).</summary>
  public BoundExpr Operand { get; set; }

  public bool Not { get; set; }

  /// <summary>True when the subquery reads columns of an enclosing query.</summary>
  public bool Correlated { get; set; }

  /// <summary>A RETURNING subquery that sees each successive write, including through a nested query.</summary>
  public bool ReadsReturningTarget { get; set; }

  /// <summary>x IN (SELECT ...) where x is of a storage class no result value has.</summary>
  public bool NeverMatches { get; set; }

  public BoundSubquery WithOperand(BoundExpr operand)
  {
    var copy = (BoundSubquery)MemberwiseClone();
    copy.Operand = operand;
    return copy;
  }

  public override IEnumerable<BoundExpr> Children => Operand == null ? [] : [Operand];
}

/// <summary>An aggregate call, collected into an aggregate node by the binder.</summary>
internal sealed class BoundAggregate : BoundExpr
{
  public AggregateFunction Function { get; set; }

  public List<BoundExpr> Arguments { get; set; } = [];

  public bool Distinct { get; set; }

  public BoundExpr Filter { get; set; }

  /// <summary>group_concat(x, sep ORDER BY ...).</summary>
  public List<SortKey> OrderBy { get; set; }

  public override IEnumerable<BoundExpr> Children
  {
    get
    {
      foreach (var argument in Arguments)
        yield return argument;
      if (Filter != null)
        yield return Filter;
      if (OrderBy != null)
        foreach (var key in OrderBy)
          yield return key.Expression;
    }
  }
}

internal sealed class BoundFrame
{
  public FrameUnit Unit { get; set; } = FrameUnit.Range;

  public FrameBoundKind StartKind { get; set; } = FrameBoundKind.UnboundedPreceding;

  public BoundExpr StartOffset { get; set; }

  public FrameBoundKind EndKind { get; set; } = FrameBoundKind.CurrentRow;

  public BoundExpr EndOffset { get; set; }

  public FrameExclude? Exclude { get; set; }
}

/// <summary>A window function call: evaluated by a window node over sorted partitions.</summary>
internal sealed class BoundWindow : BoundExpr
{
  /// <summary>The function name, lower case.</summary>
  public string Name { get; set; }

  /// <summary>For aggregate functions used as window functions.</summary>
  public AggregateFunction Aggregate { get; set; }

  public List<BoundExpr> Arguments { get; set; } = [];

  public List<BoundExpr> PartitionBy { get; set; } = [];

  public List<SortKey> OrderBy { get; set; } = [];

  public BoundFrame Frame { get; set; } = new();

  public BoundExpr Filter { get; set; }

  public override IEnumerable<BoundExpr> Children =>
      [.. Arguments, .. PartitionBy, .. OrderBy.Select(k => k.Expression), .. (Filter == null ? [] : new[] { Filter })];
}

internal static class BoundExprs
{
  public static BoundConstant Constant(in SqlValue value) => new() { Value = value, Type = value.Type };

  /// <summary>Whether each group identifies at most one row of the table at this FROM offset.</summary>
  public static bool GroupsPrimaryKey(List<BoundExpr> groups, TableDef table, int offset)
  {
    if (table.View != null || table.Key.Length == 0)
      return false;
    foreach (var key in table.Key)
    {
      var found = false;
      foreach (var g in groups)
      {
        if (g is not BoundColumn column)
          continue;
        // All unshadowed rowid names read the slot following the declared columns.
        // With an INTEGER PRIMARY KEY the declared column reads the same value.
        var slot = column.Index - offset;
        if (key.Ordinal < 0 ? !table.IsRowidTable || slot != table.ColumnCount : table.ResolveRowidAlias(slot) != key.Ordinal)
          continue;
        // Binary grouping distinguishes every text value even when the key folds case or spaces.
        if (column.Type == SqlType.Text && column.Collation != Collation.Binary && column.Collation != key.Collation)
          continue;
        found = true;
        break;
      }
      if (!found)
        return false;
    }
    return true;
  }

  public static BoundExpr And(BoundExpr left, BoundExpr right)
  {
    if (left == null)
      return right;
    if (right == null)
      return left;
    return new BoundBinary { Op = BinaryOp.And, Left = left, Right = right, Type = SqlType.Boolean };
  }

  /// <summary>Splits a predicate into its AND-ed conjuncts.</summary>
  /// <summary>
  /// Splits a predicate into its AND terms. An OR whose branches share terms yields those
  /// terms on their own: (A AND B) OR (A AND C) is A AND (B OR C), also in three-valued
  /// logic, so a join key or an index bound inside every branch is found.
  /// </summary>
  public static void Conjuncts(BoundExpr expr, List<BoundExpr> result)
  {
    SqlDepth.EnsureStack();
    if (expr is BoundBinary { Op: BinaryOp.And } b)
    {
      Conjuncts(b.Left, result);
      Conjuncts(b.Right, result);
    }
    else if (expr is BoundBinary { Op: BinaryOp.Or } && FactorOr(expr) is { } factored)
      Conjuncts(factored, result);
    else if (expr != null)
      result.Add(expr);
  }

  public static void Disjuncts(BoundExpr expr, List<BoundExpr> result)
  {
    SqlDepth.EnsureStack();
    if (expr is BoundBinary { Op: BinaryOp.Or } b)
    {
      Disjuncts(b.Left, result);
      Disjuncts(b.Right, result);
    }
    else
      result.Add(expr);
  }

  static bool SameTerm(BoundExpr a, BoundExpr b) => a.Collation == b.Collation && Binder.ExprEquals(a, b);

  /// <summary>The OR with the terms all its branches share pulled out, or null when they share none.</summary>
  static BoundExpr FactorOr(BoundExpr expr)
  {
    var branches = new List<BoundExpr>();
    Disjuncts(expr, branches);
    var terms = branches.Select(d =>
    {
      var l = new List<BoundExpr>();
      Conjuncts(d, l);
      return l;
    }).ToList();
    var common = new List<BoundExpr>();
    foreach (var t in terms[0])
    {
      if (!common.Exists(c => SameTerm(c, t)) && terms.Skip(1).All(l => l.Exists(x => SameTerm(x, t))))
        common.Add(t);
    }
    if (common.Count == 0)
      return null;
    BoundExpr rest = null;
    var absorbed = false;
    foreach (var l in terms)
    {
      var remaining = l.Where(x => !common.Exists(c => SameTerm(c, x))).ToList();
      if (remaining.Count == 0)
      {
        // A AND (true OR ...) is A.
        absorbed = true;
        break;
      }
      var branch = remaining.Aggregate(And);
      rest = rest == null ? branch : new BoundBinary { Op = BinaryOp.Or, Left = rest, Right = branch, Type = SqlType.Boolean };
    }
    var result = common.Aggregate(And);
    return absorbed ? result : And(result, rest);
  }

  public static bool Any(BoundExpr expr, Func<BoundExpr, bool> predicate)
  {
    SqlDepth.EnsureStack();
    if (expr == null)
      return false;
    if (predicate(expr))
      return true;
    foreach (var child in expr.Children)
    {
      if (Any(child, predicate))
        return true;
    }
    return false;
  }

  /// <summary>Visits references to the same enclosing row through nested subqueries.</summary>
  public static void VisitOuterColumns(LogicalNode node, int depth, Action<BoundOuterColumn> visitColumn,
      HashSet<CteDefinition> visited = null, Action<BoundOuterColumn, int> beyond = null)
  {
    SqlDepth.EnsureStack();
    void Visit(BoundExpr e) => VisitAt(e, depth);
    void VisitAt(BoundExpr e, int d)
    {
      Any(e, x =>
      {
        if (x is BoundOuterColumn o)
        {
          if (o.Depth == d)
            visitColumn(o);
          else if (o.Depth > d)
            beyond?.Invoke(o, o.Depth - d);
        }
        if (x is BoundSubquery s)
          VisitOuterColumns(s.Plan, d + 1, visitColumn, visited, beyond);
        return false;
      });
    }
    switch (node)
    {
      case LogicalCteRef c:
        // A worker can reach a shared CTE even when only its reader is correlated.
        // Only correlated definitions have outer columns to visit.
        if ((visited ??= []).Add(c.Cte) && c.OuterOffset is int offset && depth > offset)
        {
          if (c.Cte.Initial != null)
            VisitOuterColumns(c.Cte.Initial, depth - offset, visitColumn, visited, beyond);
          VisitOuterColumns(c.Cte.Plan, depth - offset, visitColumn, visited, beyond);
        }
        break;
      // A lateral function's arguments see the FROM rows before it at depth 1: the
      // enclosing queries are one level further out.
      case LogicalJsonEach je:
        je.Arguments.ForEach(a => VisitAt(a, je.Lateral ? depth + 1 : depth));
        break;
      case LogicalGenerateSeries gs:
        gs.Arguments.ForEach(a => VisitAt(a, gs.Lateral ? depth + 1 : depth));
        break;
      case LogicalHostTableFunction h:
        h.Arguments.ForEach(a => VisitAt(a, h.Lateral ? depth + 1 : depth));
        break;
      case LogicalFilter f:
        Visit(f.Predicate);
        break;
      case LogicalProject p:
        p.Expressions.ForEach(Visit);
        break;
      case LogicalJoin j:
        Visit(j.Condition);
        break;
      case LogicalAggregate a:
        a.GroupBy.ForEach(Visit);
        a.Aggregates.ForEach(Visit);
        break;
      case LogicalWindow w:
        w.Windows.ForEach(Visit);
        break;
      case LogicalSort s:
        foreach (var k in s.Keys)
          Visit(k.Expression);
        break;
      case LogicalLimit l:
        Visit(l.Limit);
        Visit(l.Offset);
        break;
      case LogicalValues v:
        foreach (var r in v.Rows)
          r.ForEach(Visit);
        break;
    }
    foreach (var input in node.Inputs)
      VisitOuterColumns(input, depth, visitColumn, visited, beyond);
  }

  /// <summary>Collects the input column indexes an expression reads.</summary>
  public static void Columns(BoundExpr expr, HashSet<int> result)
  {
    SqlDepth.EnsureStack();
    if (expr == null)
      return;
    if (expr is BoundColumn c)
      result.Add(c.Index);
    foreach (var child in expr.Children)
      Columns(child, result);
  }

  /// <summary>Rewrites the column references of an expression.</summary>
  public static BoundExpr MapColumns(BoundExpr expr, Func<BoundColumn, BoundExpr> map)
  {
    SqlDepth.EnsureStack();
    switch (expr)
    {
      case null:
        return null;
      case BoundColumn c:
        return map(c);
      case BoundVirtual v:
        return v.Map(x => MapColumns(x, map));
      case BoundUnary u:
        return new BoundUnary { Op = u.Op, Operand = MapColumns(u.Operand, map), Type = u.Type, Collation = u.Collation, ExplicitCollation = u.ExplicitCollation };
      case BoundBinary b:
        return new BoundBinary { Op = b.Op, Left = MapColumns(b.Left, map), Right = MapColumns(b.Right, map), Type = b.Type, Collation = b.Collation, ExplicitCollation = b.ExplicitCollation };
      case BoundIsNull n:
        return new BoundIsNull { Operand = MapColumns(n.Operand, map), Not = n.Not, Type = n.Type };
      case BoundCast c:
        return new BoundCast { Operand = MapColumns(c.Operand, map), Type = c.Type, Collation = c.Collation, ExplicitCollation = c.ExplicitCollation, Implicit = c.Implicit, Truth = c.Truth, Store = c.Store, DecimalPrecision = c.DecimalPrecision, DecimalScale = c.DecimalScale, MaxLength = c.MaxLength };
      case BoundCase c:
        return new BoundCase
        {
          WhenCollations = c.WhenCollations,
          ExplicitCollation = c.ExplicitCollation,
          Operand = MapColumns(c.Operand, map),
          Whens = c.Whens.Select(x => MapColumns(x, map)).ToList(),
          Thens = c.Thens.Select(x => MapColumns(x, map)).ToList(),
          Else = MapColumns(c.Else, map),
          Type = c.Type,
          Collation = c.Collation,
        };
      case BoundInList i:
        return new BoundInList { ListIndex = i.ListIndex, Collation = i.Collation, Operand = MapColumns(i.Operand, map), Values = i.Values.Select(x => MapColumns(x, map)).ToList(), Not = i.Not, Type = i.Type };
      case BoundBetween b:
        return new BoundBetween(MapColumns(b.Operand, map), MapColumns(b.Test, map)) { Type = b.Type };
      case BoundLike l:
        return new BoundLike { Kind = l.Kind, Operand = MapColumns(l.Operand, map), Pattern = MapColumns(l.Pattern, map), Escape = MapColumns(l.Escape, map), Not = l.Not, CaseSensitive = l.CaseSensitive, Type = l.Type };
      case BoundFunction f:
        return new BoundFunction { Function = f.Function, Arguments = f.Arguments.Select(x => MapColumns(x, map)).ToList(), Type = f.Type, Collation = f.Collation, ExplicitCollation = f.ExplicitCollation };
      case BoundAggregate a:
        return new BoundAggregate
        {
          Function = a.Function,
          Arguments = a.Arguments.Select(x => MapColumns(x, map)).ToList(),
          Distinct = a.Distinct,
          Filter = MapColumns(a.Filter, map),
          OrderBy = a.OrderBy?.Select(k => new SortKey { Expression = MapColumns(k.Expression, map), Descending = k.Descending, Nulls = k.Nulls }).ToList(),
          Type = a.Type,
          Collation = a.Collation,
          ExplicitCollation = a.ExplicitCollation,
        };
      case BoundSubquery s:
        return s.WithOperand(MapColumns(s.Operand, map));
      default:
        return expr;
    }
  }
}
