using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Planning;

internal sealed partial class Planner
{
  Dictionary<LogicalAggregate, LogicalNode> eagerAggregates;

  /// <summary>
  /// The aggregate rewritten to aggregate before its join (<see cref="AggregateFirst"/>), once per plan: parallel
  /// partitions and repeated builds reuse it. Null when it does not qualify.
  /// </summary>
  LogicalNode EagerAggregate(LogicalAggregate a)
  {
    var input = a.Input;
    while (input is LogicalFilter f)
      input = f.Input;
    if (a.GroupBy.Count == 0 || input is not LogicalJoin { Kind: JoinKind.Inner or JoinKind.Left })
      return null;
    eagerAggregates ??= [];
    if (!eagerAggregates.TryGetValue(a, out var rewritten))
      eagerAggregates[a] = rewritten = AggregateFirst(a);
    return rewritten;
  }

  static readonly HashSet<string> OuterFillable = new(StringComparer.OrdinalIgnoreCase) { "count", "sum", "total", "avg", "min", "max", "any_value" };

  static bool CheckedTotal(BoundAggregate a) =>
      a.Function.Name == "sum" && a.Type is SqlType.Integer or SqlType.Decimal ||
      a.Function.Name == "avg" && a.Type == SqlType.Decimal;

  // A retry must never repeat an application callback or a volatile expression
  // inside a derived table or a virtual column. Join predicates pass CanOmit too.
  static bool CanRepeatInput(LogicalNode node)
  {
    SqlDepth.EnsureStack();
    return node switch
    {
      LogicalScan scan => !scan.Table.HasVirtualColumns,
      LogicalProject p => p.Expressions.TrueForAll(CanOmit) && CanRepeatInput(p.Input),
      LogicalFilter f => CanOmit(f.Predicate) && CanRepeatInput(f.Input),
      LogicalTrim t => CanRepeatInput(t.Input),
      _ => false,
    };
  }

  // The hash join consumes every early group while opening its build side, before
  // it returns any rows. An exact total can overflow for a key the join discards.
  // Only on overflow, build the original plan and let the joined rows decide.
  sealed class EagerSumOp : Operator
  {
    Operator plan;
    LogicalAggregate original;
    readonly CatalogSnapshot catalog;

    public EagerSumOp(Operator plan, LogicalAggregate original, CatalogSnapshot catalog)
    {
      this.plan = plan;
      this.original = original;
      this.catalog = catalog;
      Types = plan.Types;
    }

    protected override void OpenCore(ExecContext context)
    {
      try
      {
        plan.Open(context);
      }
      catch (Exception e) when (original != null && e is OverflowException or ZoneTreeSqlException { Code: ZoneTreeSqlErrorCode.Range })
      {
        plan.Close();
        // A subquery can open on a worker. Keep the retry local to this operator.
        var planner = new Planner(context.Database, catalog) { buildingPartition = true };
        planner.Require(original, AllColumns(original));
        plan = planner.BuildHashAggregate(original);
        original = null;
        plan.Open(context);
      }
    }

    protected override DataChunk NextCore(ExecContext context) => plan.Next(context);
    public override void SetLimitHint(long rows) => plan.SetLimitHint(rows);
    public override void Close() => plan.Close();
    public override string Describe() => plan.Describe();
    public override IEnumerable<Operator> Children => plan.Children;
  }

  /// <summary>
  /// Aggregates the other side of a join before the join. A GROUP BY that holds a table's whole primary key has one
  /// row of that table per group, so when the aggregates read only the rows it joins, those rows aggregate first,
  /// grouped by their join columns, and the table joins one row per key: SUM(p.amount) GROUP BY c.id over customer
  /// c JOIN payment p ON p.customer_id = c.id sums payments per customer_id, then joins customers to the sums. The
  /// join meets one row per key instead of every payment, and the aggregate reads a scan, which runs in parallel.
  /// <para>
  /// Each table row matches exactly the rows of one group: the join compares equal keys of one integer type, or
  /// text under the collation that groups it. The table has no filter of its own, so the groups it misses are few.
  /// In a LEFT JOIN, a row without a match keeps the one row of NULLs it had: its count is 0, count(*) is 1 and
  /// total() is 0.0, and the other aggregates of a NULL column are NULL. Null when the aggregate does not qualify.
  /// </para>
  /// </summary>
  static LogicalNode AggregateFirst(LogicalAggregate a)
  {
    foreach (var g in a.GroupBy)
    {
      if (g is not BoundColumn)
        return null;
    }
    var conjuncts = new List<BoundExpr>();
    var input = a.Input;
    while (input is LogicalFilter f)
    {
      BoundExprs.Conjuncts(f.Predicate, conjuncts);
      input = f.Input;
    }
    if (input is not LogicalJoin { Kind: JoinKind.Inner or JoinKind.Left } join)
      return null;

    // The relations the join reads, and the one whose key the groups hold.
    var outer = join.Kind == JoinKind.Left;
    var relations = new List<Relation>();
    if (outer)
    {
      // A WHERE term above a LEFT JOIN sees its rows of NULLs.
      if (conjuncts.Count != 0 || IsLateral(join.Right))
        return null;
      relations.Add(new Relation { Node = join.Left, Offset = 0, Width = join.Left.Columns.Count });
      relations.Add(new Relation { Node = join.Right, Offset = join.Left.Columns.Count, Width = join.Right.Columns.Count });
      BoundExprs.Conjuncts(join.Condition, conjuncts);
    }
    else
      Flatten(join, 0, relations, conjuncts);
    var first = ((BoundColumn)a.GroupBy[0]).Index;
    var keyed = relations.Find(r => first >= r.Offset && first < r.Offset + r.Width);
    if (keyed?.Node is not LogicalScan scan || outer && keyed != relations[0] || !Unique(a.GroupBy, scan, keyed.Offset))
      return null;

    // Each input slot's position in the rows the aggregate reads first, or -1 in the keyed table.
    var map = new int[join.Columns.Count];
    var width = 0;
    foreach (var r in relations)
    {
      if (r == keyed)
      {
        Array.Fill(map, -1, r.Offset, r.Width);
        continue;
      }
      if (IsLateral(r.Node))
        return null;
      for (var i = 0; i < r.Width; ++i)
        map[r.Offset + i] = width + i;
      width += r.Width;
    }

    // Join keys: equalities between the table and the other rows. Terms over the other rows filter them first.
    var tableKeys = new List<BoundColumn>();
    var otherKeys = new List<BoundColumn>();
    var comparisons = new List<BoundBinary>();
    var filters = new List<BoundExpr>();
    var columns = new HashSet<int>();
    foreach (var c in conjuncts)
    {
      if (!CanOmit(c))
        return null;
      columns.Clear();
      BoundExprs.Columns(c, columns);
      var reads = 0;
      foreach (var i in columns)
      {
        if (map[i] < 0)
          ++reads;
      }
      if (reads == 0)
      {
        filters.Add(Move(c, map));
        continue;
      }
      if (c is not BoundBinary { Op: BinaryOp.Equal, Left: BoundColumn x, Right: BoundColumn y } b || (map[x.Index] < 0) == (map[y.Index] < 0))
        return null;
      var (own, other) = map[x.Index] < 0 ? (x, y) : (y, x);
      if (!JoinsOneGroup(b, own, other))
        return null;
      tableKeys.Add(own);
      otherKeys.Add(other);
      comparisons.Add(b);
    }
    if (tableKeys.Count == 0)
      return null;

    if (a.Aggregates.Exists(CheckedTotal) && relations.Exists(static r => !CanRepeatInput(r.Node)))
      return null;

    // Aggregates over the other rows run first. A bare column of the table is its value.
    var early = new List<BoundAggregate>();
    var slots = new int[a.Aggregates.Count];
    for (var i = 0; i < a.Aggregates.Count; ++i)
    {
      var x = a.Aggregates[i];
      if (x.Function.IsBareColumn && x.Arguments[0] is BoundColumn bare && map[bare.Index] < 0)
      {
        slots[i] = -1;
        continue;
      }
      if (BoundExprs.Any(x, NeedsJoinedRow))
        return null;
      columns.Clear();
      BoundExprs.Columns(x, columns);
      foreach (var c in columns)
      {
        if (map[c] < 0)
          return null;
      }
      if (outer && !Fillable(x))
        return null;
      slots[i] = early.Count;
      early.Add((BoundAggregate)Move(x, map));
    }

    LogicalNode others = null;
    foreach (var r in relations)
    {
      if (r == keyed)
        continue;
      others = others == null ? r.Node : new LogicalJoin
      {
        Left = others,
        Right = r.Node,
        Kind = JoinKind.Inner,
        Columns = [.. others.Columns, .. r.Node.Columns],
      };
    }
    if (filters.Count != 0)
      others = new LogicalFilter { Input = others, Predicate = filters.Aggregate(BoundExprs.And), Columns = others.Columns };

    var grouped = new LogicalAggregate { Input = others, Aggregates = early };
    for (var i = 0; i < otherKeys.Count; ++i)
    {
      var k = otherKeys[i];
      grouped.GroupBy.Add(Move(k, map));
      grouped.Columns.Add(new OutputColumn("key" + i, k.Type, Collation: k.Collation));
    }
    var groups = a.GroupBy.Count;
    for (var i = 0; i < a.Aggregates.Count; ++i)
    {
      if (slots[i] >= 0)
        grouped.Columns.Add(a.Columns[groups + i]);
    }

    // The table joins the groups by the same comparisons, then each output takes its group's value.
    var tableWidth = scan.Columns.Count;
    BoundExpr condition = null;
    for (var i = 0; i < tableKeys.Count; ++i)
    {
      var k = otherKeys[i];
      condition = BoundExprs.And(condition, new BoundBinary
      {
        Op = BinaryOp.Equal,
        Left = Column(tableKeys[i], tableKeys[i].Index - keyed.Offset),
        Right = new BoundColumn { Index = tableWidth + i, Type = k.Type, Name = k.Name, Collation = k.Collation },
        Type = SqlType.Boolean,
        Collation = comparisons[i].Collation,
      });
    }
    var joined = new LogicalJoin
    {
      Left = scan,
      Right = grouped,
      Kind = join.Kind,
      Condition = condition,
      Columns = [.. scan.Columns, .. grouped.Columns],
    };
    var project = new LogicalProject { Input = joined, Columns = a.Columns };
    foreach (BoundColumn g in a.GroupBy)
      project.Expressions.Add(Column(g, g.Index - keyed.Offset));
    for (var i = 0; i < a.Aggregates.Count; ++i)
    {
      var x = a.Aggregates[i];
      if (slots[i] < 0)
      {
        var bare = (BoundColumn)x.Arguments[0];
        project.Expressions.Add(Column(bare, bare.Index - keyed.Offset));
        continue;
      }
      BoundExpr value = new BoundColumn
      {
        Index = tableWidth + otherKeys.Count + slots[i], Type = x.Type, Collation = x.Collation,
        ExplicitCollation = x.ExplicitCollation, IsJson = x.Function.WithJsonArguments != null,
      };
      if (outer && Unmatched(x) is { } fill)
      {
        value = new BoundFunction
        {
          Function = Functions.Resolve("coalesce", [x.Type, x.Type]),
          Arguments = [value, BoundExprs.Constant(fill)],
          Type = x.Type,
          Collation = x.Collation,
        };
      }
      project.Expressions.Add(value);
    }
    return project;
  }

  // The early aggregate also sees rows with no match. Even deterministic
  // arguments, FILTER predicates and ordering keys can fail on those rows.
  // Keep checked arithmetic and fallible conversions above the join.
  static bool NeedsJoinedRow(BoundExpr e) => e switch
  {
    BoundAggregate a => a.Function.Registered,
    BoundFunction f => !SafeOnUnmatchedRows(f.Function),
    BoundColumn or BoundOuterColumn or BoundConstant or BoundParameter or BoundIsNull => false,
    BoundBinary b => b.Op is BinaryOp.Divide or BinaryOp.Modulo ||
        b.Op.IsArithmetic() && b.Type != SqlType.Real,
    BoundUnary u => u.Op == UnaryOp.Negate && u.Type == SqlType.Integer,
    BoundCast c => !c.Truth && !(c.Type == SqlType.Real && c.Operand.Type.IsNumeric() ||
        c.Type == SqlType.Integer && c.Operand.Type == SqlType.Boolean ||
        c.Type == SqlType.Decimal && c.DecimalPrecision < 0 && c.Operand.Type == SqlType.Integer),
    BoundCase or BoundBetween or BoundBetweenValue or BoundInList => false,
    BoundLike { Kind: LikeKind.Like or LikeKind.Glob, Escape: null } => false,
    _ => true,
  };

  // BoundExprs.Any checks the arguments separately. Use the resolved built-in
  // name so aliases qualify, excluding even deterministic application overrides.
  static bool SafeOnUnmatchedRows(ScalarFunction f) =>
      !f.Registered && f.Deterministic && f.Name switch
      {
        "lower" or "upper" or "trim" or "ltrim" or "rtrim" or "length" or "octet_length" or "instr" => true,
        "coalesce" or "ifnull" or "nullif" or "iif" or "min" or "max" => true,
        "round" or "floor" or "ceil" or "ceiling" or "trunc" or "sign" or "sqrt" => true,
        // abs(long.MinValue) overflows.
        "abs" => f.ReturnType is SqlType.Real or SqlType.Decimal,
        _ => false,
      };

  /// <summary>Whether the groups hold every primary key column of the table read at offset, so a group has one of its rows.</summary>
  static bool Unique(List<BoundExpr> groups, LogicalScan scan, int offset)
  {
    foreach (BoundColumn g in groups)
    {
      if (g.Index < offset || g.Index >= offset + scan.Columns.Count)
        return false;
    }
    return BoundExprs.GroupsPrimaryKey(groups, scan.Table, offset);
  }

  /// <summary>
  /// Whether a key of the table matches the rows of one group of the other side's key: equal values of one integer
  /// type, or text compared under the collation that groups it.
  /// </summary>
  static bool JoinsOneGroup(BoundBinary comparison, BoundColumn own, BoundColumn other) =>
      own.Type == other.Type && other.Type switch
      {
        SqlType.Integer or SqlType.Boolean or SqlType.Date or SqlType.Time or SqlType.Timestamp => true,
        SqlType.Text => comparison.Collation == other.Collation,
        _ => false,
      };

  /// <summary>
  /// Whether we know the aggregate's value on the single row a LEFT JOIN supplies
  /// for a missing match. The argument must evaluate to NULL on that row, except for count(*).
  /// </summary>
  static bool Fillable(BoundAggregate x)
  {
    if (x.Filter != null || x.OrderBy is { Count: > 0 } || !OuterFillable.Contains(x.Function.Name))
      return false;
    if (x.Function.IsCountStar)
      return x.Arguments.Count == 0;
    if (x.Arguments is not [var value])
      return false;
    // One NULL argument suffices. Follow the first through calls such as
    // lower(trim(note)), stopping at functions like coalesce that can replace NULL.
    while (value is BoundFunction { Function.PropagatesNull: true, Arguments: [var first, ..] })
      value = first;
    return value is BoundColumn or BoundCast { Operand: BoundColumn };
  }

  /// <summary>The value of a fillable aggregate over one row of NULLs, where it is not NULL.</summary>
  static SqlValue? Unmatched(BoundAggregate x) => x.Function.Name.ToLowerInvariant() switch
  {
    "count" => SqlValue.Integer(x.Function.IsCountStar ? 1 : 0),
    "total" => SqlValue.Real(0),
    _ => null,
  };

  static BoundColumn Column(BoundColumn c, int index) => new()
  {
    Index = index, Type = c.Type, Name = c.Name, Source = c.Source, Collation = c.Collation,
    ExplicitCollation = c.ExplicitCollation, IsJson = c.IsJson,
  };

  static BoundExpr Move(BoundExpr e, int[] map) => BoundExprs.MapColumns(e, c => Column(c, map[c.Index]));
}
