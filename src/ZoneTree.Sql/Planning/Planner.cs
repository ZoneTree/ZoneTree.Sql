using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Planning;

internal abstract class ExecutablePlan
{
  public BoundStatement Bound { get; init; }

  // Replan only when a collection crosses an access path's seek/scan boundary.
  // Never capture the caller's arrays in a cached plan.
  internal List<(int Slot, int Limit, bool Seek)> ListChoices;

  public bool ListSizesMatch(SqlList?[] lists)
  {
    if (ListChoices != null)
      foreach (var (slot, limit, seek) in ListChoices)
        if ((lists[slot].Value.Count <= limit) != seek)
          return false;
    return true;
  }

  /// <summary>
  /// The memory its operators' batches take once they have run, estimated: a batch of 2,048 values for each column
  /// of each operator, each value its type's size and a null flag. A statement lets go of a plan past
  /// ZoneTreeSqlOptions.PlanBufferLimit when an execution ends.
  /// </summary>
  public long BufferBytes
  {
    // A result gather creates its worker copies lazily, after the plan was sized.
    get => this is QueryPlan { Root: ParallelGatherOp gather } ? field * gather.PipelineCount : field;
    set;
  }
}

internal sealed class QueryPlan : ExecutablePlan
{
  public Operator Root { get; init; }

  public List<OutputColumn> Columns { get; init; }
}

internal sealed class ReturningPlan
{
  public VirtualColumns Virtuals { get; init; }
  public bool ReadsTarget { get; init; }
  public Vector[] Vectors { get; init; }

  public VExpr[] Expressions { get; init; }

  public List<OutputColumn> Columns { get; init; }
}

internal sealed class InsertPlan : ExecutablePlan
{
  public TableDef Table { get; init; }

  public int[] Targets { get; init; }

  public Operator Source { get; init; }

  public VExpr[] Defaults { get; init; }

  public (int Ordinal, VExpr Value)[] ReplaceDefaults { get; init; }

  public ConflictAction Action { get; init; }

  public VExpr[] Checks { get; init; }

  public string[] CheckNames { get; init; }

  public ReturningPlan Returning { get; init; }

  public UpsertPlan[] Upserts { get; init; }

  /// <summary>For INSERT ... VALUES: the value expressions of each row, evaluated without chunks.</summary>
  public VExpr[][] ValuesRows { get; init; }

  /// <summary>A single VALUES row already in column order after parameter conversion.</summary>
  public bool ParameterRow { get; init; }

  /// <summary>No expression, trigger or result can retain an input buffer after this insert.</summary>
  public bool PrivateBindings { get; init; }

  /// <summary>Whether an INSERT trigger must wait for all the VALUES expressions to finish.</summary>
  public bool BufferForTriggers { get; init; }

  /// <summary>Per row slot: whether the source provides it.</summary>
  public bool[] Targeted { get; init; }

  /// <summary>The generated columns, in the order they are computed.</summary>
  public (ColumnDef Column, VExpr Value)[] Generated { get; init; }

  /// <summary>Replaces just the constants of a plain INSERT whose plan the previous statement released.</summary>
  public void BindRow(List<Expr> row)
  {
    var values = (LogicalValues)((BoundInsert)Bound).Source;
    for (var i = 0; i < row.Count; ++i)
    {
      var c = Binder.BindConstant((LiteralExpr)row[i], values.Columns[i].Type);
      values.Rows[0][i] = c;
      ValuesRows[0][i] = new VConstant(c.Value, c.Type);
    }
  }
}

internal sealed class UpsertPlan
{
  public VirtualColumns OldVirtuals { get; init; }
  public VirtualRowPair WhereVirtuals { get; init; }
  public VirtualRowPair SetVirtuals { get; init; }

  public IndexDef TargetIndex { get; init; }

  public bool TargetIsPrimaryKey { get; init; }

  public bool DoNothing { get; init; }

  public UpdatePlan Update { get; init; }

  public VExpr Where { get; init; }
}

internal sealed class UpdatePlan : ExecutablePlan
{
  public TableDef Table { get; init; }

  public Operator Source { get; init; }

  public (int Ordinal, VExpr Value)[] Sets { get; init; }

  /// <summary>Indexes to maintain when replacing just one stored integer, or null for a full update.</summary>
  public IndexDef[] IntegerIndexes { get; init; }

  // UPDATE OF matches names in the statement, including the particular rowid alias.
  public List<SetClause> Assignments { get; init; }

  public (int Ordinal, VExpr Value)[] ReplaceDefaults { get; init; }

  public ConflictAction Action { get; init; }

  /// <summary>Collect every target before writes can change the rows selected by the scan.</summary>
  public bool Materialize { get; init; }

  public VExpr[] Checks { get; init; }

  public string[] CheckNames { get; init; }

  public ReturningPlan Returning { get; init; }

  public (ColumnDef Column, VExpr Value)[] Generated { get; init; }

  public bool RefreshSets { get; init; }

  public VirtualColumns SetVirtuals { get; init; }
}

internal sealed class DeletePlan : ExecutablePlan
{
  public TableDef Table { get; init; }

  public Operator Source { get; init; }

  public ReturningPlan Returning { get; init; }
}

/// <summary>
/// Turns logical plans into operator trees: chooses access paths, pushes predicates
/// down, and picks join algorithms.
/// </summary>
internal sealed partial class Planner
{
  readonly ZoneTreeSqlDatabase database;

  readonly CatalogSnapshot catalog;

  readonly ExpressionCompiler compiler;

  readonly Dictionary<LogicalScan, bool[]> needed = [];

  // Cleared if the INSERT source's required-column walk reaches its target.
  TableDef insertTarget;

  Dictionary<LogicalProject, bool[]> unusedOutputs;

  // Columns read above a left join, before adding the ON predicate's inputs.
  Dictionary<LogicalJoin, HashSet<int>> joinOutputs;

  readonly HashSet<LogicalScan> rowRefScans = [];

  /// <summary>Scans that may leave out-of-row values as references, by the columns they may (docs/design.md §3.1).</summary>
  readonly Dictionary<LogicalScan, OutOfRowReferences> referenceScans = [];

  /// <summary>
  /// Set by a statement that hands a query's rows to the API: columns that reach the results
  /// untouched may carry references to out-of-row values, which the API reads when asked, in
  /// part for ADO.NET's streaming reads.
  /// </summary>
  public bool ResultReferences { get; init; }

  readonly Dictionary<CteDefinition, (long Execution, long OuterId, ColumnStore Rows, MemoryHold Held)> cteResults = [];

  public Planner(ZoneTreeSqlDatabase database, CatalogSnapshot catalog)
  {
    this.database = database;
    this.catalog = catalog;
    compiler = new ExpressionCompiler(this);
  }

  public VExpr Compile(BoundExpr e) => compiler.Compile(e);

  int[] listCounts;
  List<(int Slot, int Limit, bool Seek)> listChoices;

  public ExecutablePlan Build(BoundStatement statement, SqlList?[] lists = null)
  {
    listCounts = lists?.Select(l => l?.Count ?? 0).ToArray();
    if (listCounts != null)
      listChoices = [];
    ExecutablePlan plan;
    switch (statement)
    {
      case BoundQuery q:
        {
          Require(q.Plan, AllColumns(q.Plan));
          if (ResultReferences)
            LeaveResultValues(q.Plan);
          plan = new QueryPlan { Bound = q, Root = BuildQueryRoot(q.Plan), Columns = q.Columns };
          break;
        }
      case BoundInsert i:
        plan = BuildInsert(i);
        break;
      case BoundUpdate u:
        plan = BuildUpdate(u);
        break;
      case BoundDelete d:
        plan = BuildDelete(d);
        break;
      default:
        throw new InvalidOperationException("unknown statement");
    }
    var root = plan switch
    {
      QueryPlan q => q.Root,
      InsertPlan i => i.Source,
      UpdatePlan u => u.Source,
      DeletePlan d => d.Source,
      _ => null,
    };
    plan.BufferBytes = BufferBytes(root);
    plan.ListChoices = listChoices;
    // A parallel plan builds worker copies lazily. Only the original records choices.
    listChoices = null;
    return plan;
  }

  /// <summary>
  /// The memory of a column's batch: 2,048 values of its type's size (8 bytes for INTEGER and REAL, 16 for
  /// DECIMAL, UUID and a reference to TEXT or BLOB bytes) and a null flag each (Vector).
  /// </summary>
  static long ColumnBatchBytes(SqlType type) =>
      DataChunk.DefaultCapacity * ((type.Physical() is PhysicalType.Int64 or PhysicalType.Double ? 8L : 16L) + 1);

  /// <summary>The estimated memory of the batches of an operator tree once it has run (<see cref="ExecutablePlan.BufferBytes"/>).</summary>
  static long BufferBytes(Operator root)
  {
    if (root == null)
      return 0;
    long bytes = 0;
    var pending = new Stack<Operator>();
    pending.Push(root);
    while (pending.TryPop(out var op))
    {
      foreach (var type in op.Types ?? [])
        bytes += ColumnBatchBytes(type);
      foreach (var child in op.Children)
        pending.Push(child);
    }
    return bytes;
  }

  static HashSet<int> AllColumns(LogicalNode node) => [.. Enumerable.Range(0, node.Columns.Count)];

  // ───────────────────────────── Required columns ─────────────────────────────

  // Keep callbacks, volatile operations and subqueries even if their result is unused.
  static bool CanOmit(BoundExpr e) =>
      !BoundExprs.Any(e, static x => x is BoundSubquery ||
          x is BoundFunction f && (f.Function.Registered || !f.Function.Deterministic));

  /// <summary>Records which output columns of each scan the plan reads.</summary>
  void Require(LogicalNode node, HashSet<int> required)
  {
    SqlDepth.EnsureStack();
    switch (node)
    {
      case LogicalScan scan:
        {
          if (scan.Table == insertTarget)
            insertTarget = null;
          if (!needed.TryGetValue(scan, out var flags))
            needed[scan] = flags = new bool[scan.Columns.Count];
          foreach (var i in required)
          {
            if (i < flags.Length)
              flags[i] = true;
          }
          break;
        }
      case LogicalFilter f:
        {
          var r = new HashSet<int>(required);
          RequireInputs(f.Predicate, r);
          Require(f.Input, r);
          break;
        }
      case LogicalProject p:
        {
          var r = new HashSet<int>();
          bool[] unused = null;
          for (var i = 0; i < p.Expressions.Count; ++i)
          {
            var e = p.Expressions[i];
            if (required.Count < p.Expressions.Count && !required.Contains(i))
            {
              // A projection or CTE keeps its column slots even when unused.
              // Forwarding a slot through SELECT * does not require its value.
              if (e is BoundColumn && p.Input is LogicalProject or LogicalCteRef or LogicalSetOperation)
                continue;
              // A virtual slot is computed by the scan. Requesting the slot
              // here could fail a query that never reads the expression.
              if (e is BoundColumn { Source.IsVirtual: true } ||
                  e is not (BoundColumn or BoundConstant or BoundParameter) && CanOmit(e))
              {
                (unused ??= new bool[p.Expressions.Count])[i] = true;
                continue;
              }
            }
            RequireInputs(e, r);
          }
          if (unused != null)
            (unusedOutputs ??= [])[p] = unused;
          Require(p.Input, r);
          break;
        }
      case LogicalJoin j:
        {
          if (j.Kind == JoinKind.Left && j.Right is LogicalScan)
          {
            joinOutputs ??= [];
            if (!joinOutputs.TryGetValue(j, out var outputs))
              joinOutputs[j] = outputs = [];
            outputs.UnionWith(required);
          }
          var all = new HashSet<int>(required);
          RequireInputs(j.Condition, all);
          var width = j.Left.Columns.Count;
          if (IsLateral(j.Right))
            all.UnionWith(LateralReferences(j.Right));
          Require(j.Left, [.. all.Where(i => i < width)]);
          Require(j.Right, [.. all.Where(i => i >= width).Select(i => i - width)]);
          break;
        }
      case LogicalAggregate a:
        {
          var r = new HashSet<int>();
          foreach (var g in a.GroupBy)
            RequireInputs(g, r);
          foreach (var agg in a.Aggregates)
            RequireInputs(agg, r);
          Require(a.Input, r);
          break;
        }
      case LogicalSort s:
        {
          var r = new HashSet<int>(required);
          foreach (var k in s.Keys)
            RequireInputs(k.Expression, r);
          Require(s.Input, r);
          break;
        }
      case LogicalLimit l:
        RequireSubqueries(l.Limit);
        RequireSubqueries(l.Offset);
        Require(l.Input, required);
        break;
      case LogicalWindow w:
        {
          var width = w.Input.Columns.Count;
          var r = new HashSet<int>(required.Where(i => i < width));
          foreach (var window in w.Windows)
          {
            RequireInputs(window, r);
            RequireSubqueries(window.Frame.StartOffset);
            RequireSubqueries(window.Frame.EndOffset);
          }
          Require(w.Input, r);
          break;
        }
      case LogicalTrim t:
        // The sort below the trim adds the hidden ordering keys.
        Require(t.Input, required);
        break;
      case LogicalDistinct d:
        Require(d.Input, AllColumns(d.Input));
        break;
      case LogicalSetOperation s:
        // UNION ALL appends rows. Every other set operation compares the
        // entire row, including columns the consumer does not project.
        var keys = s.Operator == CompoundOperator.UnionAll ? required : AllColumns(s);
        Require(s.Left, keys);
        Require(s.Right, keys);
        break;
      case LogicalValues v:
        foreach (var row in v.Rows)
        {
          foreach (var e in row)
            RequireSubqueries(e);
        }
        break;
      case LogicalCteRef c:
        RequireCte(c, required);
        break;
      case LogicalJsonEach je:
        je.Arguments.ForEach(RequireSubqueries);
        break;
      case LogicalGenerateSeries gs:
        gs.Arguments.ForEach(RequireSubqueries);
        break;
      case LogicalHostTableFunction h:
        h.Arguments.ForEach(RequireSubqueries);
        break;
    }
  }

  /// <summary>A table function that reads columns of the FROM items before it.</summary>
  static bool IsLateral(LogicalNode node) =>
      node is LogicalJsonEach { Lateral: true } or LogicalGenerateSeries { Lateral: true } or LogicalHostTableFunction { Lateral: true };

  /// <summary>The columns of the left side a lateral table function's arguments read.</summary>
  static HashSet<int> LateralReferences(LogicalNode node)
  {
    var result = new HashSet<int>();
    var args = node switch
    {
      LogicalJsonEach j => j.Arguments,
      LogicalGenerateSeries g => g.Arguments,
      LogicalHostTableFunction h => h.Arguments,
      _ => [],
    };
    foreach (var a in args)
    {
      BoundExprs.Any(a, x =>
      {
        if (x is BoundOuterColumn { Depth: 1 } o)
          result.Add(o.Index);
        if (x is BoundSubquery s)
          OuterReferences(s.Plan, 2, result);
        return false;
      });
    }
    return result;
  }

  Dictionary<CteDefinition, (HashSet<LogicalCteRef> Readers, HashSet<int> Columns)> requiredCtes;

  void RequireCte(LogicalCteRef reference, HashSet<int> required)
  {
    var cte = reference.Cte;
    // A forwarded scan already unions its readers' masks.
    if (cte.Forwarded.Scan != null)
    {
      Require(cte.Plan, required);
      return;
    }
    requiredCtes ??= [];
    var seen = requiredCtes.TryGetValue(cte, out var pending);
    if (seen && pending.Readers == null)
      return;
    // Analyze a shared definition once, after all readers have contributed.
    // If a reader is only planned at runtime, leave the plan unpruned.
    if (!cte.Recursive && cte.Readers > 1 && required.Count < cte.Columns.Count)
    {
      if (!seen)
        requiredCtes[cte] = pending = ([], []);
      pending.Readers.Add(reference);
      pending.Columns.UnionWith(required);
      if (pending.Readers.Count < cte.Readers && pending.Columns.Count < cte.Columns.Count)
        return;
      required = pending.Columns;
    }
    requiredCtes[cte] = default;
    if (cte.Initial != null)
    {
      Require(cte.Initial, AllColumns(cte.Initial));
      RequireSubqueries(cte.RecursiveLimit);
      RequireSubqueries(cte.RecursiveOffset);
    }
    if (cte.Plan != null)
      Require(cte.Plan, cte.Recursive ? AllColumns(cte.Plan) : required);
  }

  void RequireSubqueries(BoundExpr e) => RequireInputs(e, null);

  // Collect input slots and visit nested readers in the same expression walk.
  void RequireInputs(BoundExpr e, HashSet<int> columns)
  {
    if (e == null)
      return;
    SqlDepth.EnsureStack();
    if (e is BoundColumn column)
    {
      columns?.Add(column.Index);
      return;
    }
    if (e is BoundSubquery s)
    {
      if (columns != null && s.Correlated)
        OuterReferences(s.Plan, 1, columns);
      Require(s.Plan, AllColumns(s.Plan));
    }
    foreach (var child in e.Children)
      RequireInputs(child, columns);
  }

  /// <summary>
  /// The input columns an expression reads, including those correlated subqueries inside
  /// it read as outer columns.
  /// </summary>
  static void ColumnsWithOuter(BoundExpr e, HashSet<int> result)
  {
    BoundExprs.Columns(e, result);
    BoundExprs.Any(e, x =>
    {
      if (x is BoundSubquery { Correlated: true } s)
        OuterReferences(s.Plan, 1, result);
      return false;
    });
  }

  /// <summary>
  /// Whether a plan's rows may differ between two runs in one execution of the statement
  /// that read the same data: it reads rows of enclosing queries, or calls a
  /// non-deterministic function. Node kinds not listed count as varying.
  /// </summary>
  static bool Varies(LogicalNode node, int level = 0)
  {
    SqlDepth.EnsureStack();
    bool Any(IEnumerable<BoundExpr> expressions) => expressions.Any(e => Varies(e, level));
    var own = node switch
    {
      LogicalScan or LogicalDistinct or LogicalSetOperation or LogicalTrim => false,
      LogicalFilter f => Varies(f.Predicate, level),
      LogicalProject p => Any(p.Expressions),
      LogicalJoin j => Varies(j.Condition, level),
      LogicalAggregate a => Any(a.GroupBy) || a.Aggregates.Any(x => Any(x.Arguments) || Varies(x.Filter, level) || x.OrderBy != null),
      LogicalSort s => s.Keys.Any(k => Varies(k.Expression, level)),
      LogicalLimit l => Varies(l.Limit, level) || Varies(l.Offset, level),
      LogicalValues v => v.Rows.Any(Any),
      LogicalGenerateSeries { Lateral: false } g => Any(g.Arguments),
      LogicalJsonEach { Lateral: false } je => Any(je.Arguments),
      // Without arguments it runs once per execution (HostTableFunctionOp).
      LogicalHostTableFunction { Lateral: false, Arguments.Count: 0 } => false,
      _ => true,
    };
    return own || node.Inputs.Any(i => Varies(i, level));
  }

  static bool Varies(BoundExpr e, int level) =>
      e != null && BoundExprs.Any(e, x =>
          x is BoundOuterColumn o && o.Depth > level ||
          x is BoundFunction { Function.Deterministic: false } ||
          x is BoundSubquery s && Varies(s.Plan, level + 1));

  static void OuterReferences(LogicalNode node, int depth, HashSet<int> result) =>
      BoundExprs.VisitOuterColumns(node, depth, column => result.Add(column.Index));

  bool[] NeededOf(LogicalScan scan)
  {
    if (!needed.TryGetValue(scan, out var flags))
    {
      // A scan reached without analysis (subqueries planned lazily): read every column.
      flags = new bool[scan.Columns.Count];
      Array.Fill(flags, true);
    }
    return flags;
  }

  // ───────────────────────────── Operators ─────────────────────────────

  /// <summary>How deeply the operator being built nests in its plan (<see cref="BuildOperator"/>).</summary>
  int buildDepth;

  // Only propagate a known read frequency through consumers that never
  // reopen their input. A single textual reference can run many times.
  enum CteRead { Repeated, Once, PerOuterRow }

  public Operator BuildSubquery(BoundSubquery query) =>
      BuildOperator(query.Plan, query.Correlated ? CteRead.PerOuterRow : CteRead.Once);

  Operator BuildOperator(LogicalNode node, CteRead read = CteRead.Repeated)
  {
    SqlDepth.EnsureStack();
    ++buildDepth;
    var op = BuildNode(node, read);
    if (buildDepth % Operator.StackCheckInterval == 0)
      op.ChecksStack = true;
    --buildDepth;
    return op;
  }

  ProjectOp BuildProject(LogicalProject project, Operator input)
  {
    // Keep ordinals and types stable for consumers such as joins and CTE storage.
    var unused = unusedOutputs?.GetValueOrDefault(project);
    var expressions = new VExpr[project.Expressions.Count];
    for (var i = 0; i < expressions.Length; ++i)
    {
      var e = project.Expressions[i];
      expressions[i] = unused?[i] == true ? new VConstant(SqlValue.NullOf(e.Type), e.Type) : Compile(e);
    }
    return new ProjectOp(input, expressions, project.Types);
  }

  Operator BuildNode(LogicalNode node, CteRead read)
  {
    switch (node)
    {
      case LogicalScan scan:
        return BuildAccess(scan, null, out _);
      case LogicalFilter f:
        return BuildFilter(f, read);
      case LogicalProject p:
        return BuildProject(p, BuildOperator(p.Input, read));
      case LogicalJoin j:
        return BuildJoin(j, null);
      case LogicalAggregate a:
        if (EagerAggregate(a) is { } eager)
        {
          var plan = BuildOperator(eager);
          return a.Aggregates.Exists(CheckedTotal) ? new EagerSumOp(plan, a, catalog) : plan;
        }
        if (SplitDistinct(a) is { } split)
          return BuildOperator(split);
        if (!buildingPartition && CanAggregateInParallel(a))
        {
          var shared = new List<VSubquery>();
          return new ParallelAggregateOp(() => BuildPartition(() => BuildHashAggregate(a), shared), shared);
        }
        return BuildHashAggregate(a);
      case LogicalSort s:
        return BuildSort(s, null, null);
      case LogicalLimit l:
        {
          if (l.Input is LogicalSort sort && l.Limit != null)
            return BuildSort(sort, Compile(l.Limit), l.Offset == null ? null : Compile(l.Offset));
          if (l.Input is LogicalTrim { Input: LogicalSort trimmedSort } trim && l.Limit != null)
            return new TrimOp(BuildSort(trimmedSort, Compile(l.Limit), l.Offset == null ? null : Compile(l.Offset)), trim.Count);
          return ProjectOp.WithLimit(BuildOperator(l.Input, read), l.Limit == null ? null : Compile(l.Limit), l.Offset == null ? null : Compile(l.Offset));
        }
      case LogicalDistinct d:
        return new DistinctOp(BuildOperator(d.Input, read), d.Columns.Select(c => c.Collation).ToArray());
      case LogicalValues v:
        return new ValuesOp(v.Rows.Select(r => r.Select(Compile).ToArray()).ToArray(), v.Types);
      case LogicalSetOperation s:
        return new SetOperationOp(BuildOperator(s.Left, read), BuildOperator(s.Right, read), s.Operator, s.KeyCollations);
      case LogicalTrim t:
        return new TrimOp(BuildOperator(t.Input, read), t.Count);
      case LogicalCteRef c:
        if (c.Inline is { } direct)
          return BuildOperator(direct);
        // A correlated subquery may stream a definition tied to its own
        // outer row. An older scope's result must survive repeated reads.
        if (c.Cte is { Recursive: true, Readers: 1, Materialized: false } &&
            (read == CteRead.Once || read == CteRead.PerOuterRow && c.OuterOffset == 0))
          return BuildRecursion(c.Cte);
        return new CteScanOp(c, this, c.Cte.Forwarded.Scan is { } source ? NeededOf(source) : null);
      case LogicalRecursiveRef r:
        return new WorkingTableScanOp(r.Cte, r.Types);
      case LogicalGenerateSeries g:
        return new GenerateSeriesOp(g.Arguments.Select(Compile).ToArray());
      case LogicalJsonEach je:
        return new JsonEachOp(je.Arguments.Select(Compile).ToArray(), je.Tree);
      case LogicalHostTableFunction h:
        return new HostTableFunctionOp(h.Function, h.Arguments.Select(Compile).ToArray());
      case LogicalWindow w:
        return new WindowOp(BuildOperator(w.Input), w.Windows.Select(x => new WindowSpecPlan
        {
          Name = x.Name,
          Aggregate = x.Aggregate,
          Arguments = x.Arguments.Select(Compile).ToArray(),
          Partition = x.PartitionBy.Select(Compile).ToArray(),
          PartitionCollations = x.PartitionBy.Select(e => e.Collation).ToArray(),
          Order = x.OrderBy.Select(k => Compile(k.Expression)).ToArray(),
          Descending = x.OrderBy.Select(k => k.Descending).ToArray(),
          NullsFirst = x.OrderBy.Select(k => k.NullsFirst).ToArray(),
          Collations = x.OrderBy.Select(k => k.Expression.Collation).ToArray(),
          Unit = x.Frame.Unit,
          StartKind = x.Frame.StartKind,
          StartOffset = x.Frame.StartOffset == null ? null : Compile(x.Frame.StartOffset),
          EndKind = x.Frame.EndKind,
          EndOffset = x.Frame.EndOffset == null ? null : Compile(x.Frame.EndOffset),
          Exclude = x.Frame.Exclude,
          Filter = x.Filter == null ? null : Compile(x.Filter),
          Type = x.Type,
          Collation = x.Arguments.Count == 0 ? Collation.Binary : x.Arguments[0].Collation,
        }).ToArray());
      default:
        throw new InvalidOperationException($"cannot plan {node.GetType().Name}");
    }
  }

  static readonly HashSet<string> DistinctSplittable = new(StringComparer.OrdinalIgnoreCase) { "count", "sum", "total", "avg", "min", "max" };

  /// <summary>
  /// Rewrites aggregates that are all DISTINCT over one argument x, as count(DISTINCT x)
  /// GROUP BY g, into plain aggregates over GROUP BY g, x: the distinct values become
  /// groups, which a hash table finds faster than a set of encoded values, and which
  /// aggregate in parallel over a large scan. Null when the aggregate does not qualify.
  /// </summary>
  static LogicalAggregate SplitDistinct(LogicalAggregate a)
  {
    if (a.Aggregates.Count == 0 || a.Aggregates[0].Arguments.Count != 1)
      return null;
    var argument = a.Aggregates[0].Arguments[0];
    foreach (var x in a.Aggregates)
    {
      if (!x.Distinct || x.Filter != null || x.OrderBy is { Count: > 0 } || x.Arguments.Count != 1 ||
          !DistinctSplittable.Contains(x.Function.Name) ||
          x.Arguments[0].Collation != argument.Collation || !Binder.ExprEquals(x.Arguments[0], argument))
        return null;
    }
    var groups = a.GroupBy.Count;
    var inner = new LogicalAggregate { Input = a.Input, GroupBy = [.. a.GroupBy, argument] };
    for (var i = 0; i < groups; ++i)
      inner.Columns.Add(new OutputColumn($"g{i}", a.GroupBy[i].Type, Collation: a.GroupBy[i].Collation));
    inner.Columns.Add(new OutputColumn("d", argument.Type, Collation: argument.Collation));
    return new LogicalAggregate
    {
      Input = inner,
      Columns = a.Columns,
      GroupBy = a.GroupBy.Select((e, i) => (BoundExpr)new BoundColumn { Index = i, Type = e.Type, Name = $"g{i}", Collation = e.Collation }).ToList(),
      Aggregates = a.Aggregates.Select(x => new BoundAggregate
      {
        Function = x.Function,
        Arguments = [new BoundColumn { Index = groups, Type = argument.Type, Name = "d", Collation = argument.Collation }],
        Type = x.Type,
        Collation = x.Collation,
      }).ToList(),
    };
  }

  HashAggregateOp BuildHashAggregate(LogicalAggregate a)
  {
    // COUNT(*) consumes only the number of rows. Avoid building even placeholder
    // vectors for projections that can be skipped entirely.
    var countOnly = a.GroupBy.Count == 0 &&
        a.Aggregates is [{ Function.IsCountStar: true, Distinct: false, Filter: null, OrderBy: null }];
    var node = a.Input;
    while (countOnly && node is LogicalProject p && p.Expressions.TrueForAll(CanOmit))
      node = p.Input;
    var input = BuildOperator(node);
    // Join reordering can leave a projection that restores the original column order.
    if (countOnly)
    {
      var source = input is ProjectOp project ? project.ColumnSource : input;
      if (source is IndexJoinOp join && join.TryCountOnly())
        input = join;
    }
    var specs = a.Aggregates.Select(x => new HashAggregateOp.AggregateSpec
    {
      Function = x.Function,
      // Keep keys alongside their arguments through filtering and spill partitions.
      Arguments = x.OrderBy == null ? x.Arguments.Select(Compile).ToArray() :
          [.. x.Arguments.Select(Compile), .. x.OrderBy.Select(k => Compile(k.Expression))],
      Order = x.OrderBy == null ? null : new AggregateOrder(
          x.OrderBy.Select(k => k.Descending).ToArray(),
          x.OrderBy.Select(k => k.NullsFirst).ToArray(),
          x.OrderBy.Select(k => k.Expression.Collation).ToArray()),
      Filter = x.Filter == null ? null : Compile(x.Filter),
      Distinct = x.Distinct,
      Collation = x.Arguments.Count == 0 ? Collation.Binary : x.Arguments[0].Collation,
      ArgumentCollations = x.Arguments.Select(e => e.Collation).ToArray(),
    }).ToArray();
    return new HashAggregateOp(input, a.GroupBy.Select(Compile).ToArray(), specs, a.Types, a.GroupBy.Select(g => g.Collation).ToArray());
  }

  /// <summary>
  /// Whether an aggregate may run over parallel partitions of a scan: mergeable
  /// aggregates over filters and projections of one table, with expressions that read
  /// only the row. Whether it does is decided per execution (ParallelScan.Partitions).
  /// </summary>
  static bool CanAggregateInParallel(LogicalAggregate a)
  {
    foreach (var x in a.Aggregates)
    {
      if (!x.Function.Mergeable || !Aggregates.CanMerge(x.Function.Name) || x.OrderBy is { Count: > 0 } || !RowLocal(x.Filter) || !x.Arguments.TrueForAll(RowLocal))
        return false;
    }
    return a.GroupBy.TrueForAll(RowLocal) && IsParallelPipeline(a.Input);
  }

  /// <summary>
  /// Gather a selective full scan in key order. Only plain columns over a single early
  /// filter qualify. Its comparisons read stored fields and constants or parameters, so
  /// restarting serially on a budget miss cannot repeat a function call or a subquery.
  /// </summary>
  Operator BuildQueryRoot(LogicalNode node)
  {
    var built = BuildOperator(node, CteRead.Once);
    if (database == null || node is not LogicalProject { Input: LogicalFilter { Input: LogicalScan } filter } ||
        built is not ProjectOp { ColumnSource: TableScanOp scan } ||
        !scan.Seek.IsFullScan || !scan.Forward || scan.Comparisons == null)
      return built;

    var rows = TableRows(scan.Table);
    if (rows < database.Options.FilteredScanThreshold)
      return built;
    var fraction = Selectivity(filter.Predicate, scan.Table, rows);
    if (fraction > 0.25 || rows * fraction * MemoryEstimate.RowBytes(built.Types) > ParallelGatherOp.MaxResultBytes)
      return built;
    return new ParallelGatherOp(built, () => BuildOperator(node), [], filteredResult: true);
  }

  /// <summary>
  /// A hash join's build side, read in parallel when it is a pipeline over a table large
  /// enough to split; built holds the side, already planned once. Whether it is read in
  /// parallel is decided per execution, by the session's degree (ParallelScan.Partitions).
  /// </summary>
  internal Operator GatherBuildSide(LogicalNode node, List<BoundExpr> predicates, Operator built, HashJoinOp.BuildProjection projection = null)
  {
    Operator Project(Operator input) => projection?.Apply(input) ?? input;
    built = Project(built);
    if (database == null || !predicates.TrueForAll(RowLocal) || !IsParallelPipeline(node))
      return built;
    var scan = node;
    while (scan is LogicalFilter or LogicalProject or LogicalTrim)
      scan = scan.Inputs.Single();
    if (scan is not LogicalScan s || TableRows(s.Table) < database.Options.ParallelScanThreshold)
      return built;
    var shared = new List<VSubquery>();
    return new ParallelGatherOp(built, () => BuildPartition(() => Project(BuildSide(node, predicates)), shared), shared);
  }

  /// <summary>Filters, projections and trims of one table scan, reading only the row.</summary>
  static bool IsParallelPipeline(LogicalNode node)
  {
    while (true)
    {
      switch (node)
      {
        case LogicalScan:
          return true;
        case LogicalFilter f when RowLocal(f.Predicate):
          node = f.Input;
          continue;
        case LogicalProject p when p.Expressions.TrueForAll(RowLocal):
          node = p.Input;
          continue;
        case LogicalTrim t:
          node = t.Input;
          continue;
        case LogicalJoin { Kind: JoinKind.Inner or JoinKind.Left } j when RowLocal(j.Condition):
          // The probe side is chosen when the join is built; ParallelScan.FindScan follows it.
          return IsParallelPipeline(j.Left) && IsParallelPipeline(j.Right);
        default:
          return false;
      }
    }
  }

  readonly Dictionary<int, long> rowEstimates = [];

  /// <summary>
  /// The stored records of a relation over one table, estimated over every segment, on disk
  /// and in memory (Storage.Segments); -1 for any other relation.
  /// </summary>
  long EstimateRows(LogicalNode node)
  {
    while (node is LogicalFilter or LogicalProject)
      node = node.Inputs.Single();
    if (node is not LogicalScan scan || database == null)
      return -1;
    var id = scan.Table.StorageId;
    if (rowEstimates.TryGetValue(id, out var rows))
      return rows;
    rows = -1;
    try
    {
      if (Storage.Segments.Any(database.Store))
      {
        var b = new Storage.KeyBuilder();
        b.WriteInt64(id);
        var lower = b.ToKey();
        b.AppendPrefixEnd();
        var upper = b.ToKey();
        rows = Storage.Segments.Count(database.Store, in lower, in upper);
      }
    }
    catch (Exception)
    {
      rows = -1;
    }
    rowEstimates[id] = rows;
    return rows;
  }

  /// <summary>
  /// An expression a partition pipeline can compute on another thread: it reads the
  /// current row, and its subqueries read no row beyond it. Correlated subqueries run per
  /// row on the worker, with the worker's context.
  /// </summary>
  static bool RowLocal(BoundExpr e) => !BoundExprs.Any(e, x => x is BoundOuterColumn || x is BoundSubquery s && !CanRunOnWorker(s));

  static bool CanRunOnWorker(BoundSubquery s)
  {
    // Materializing any CTE opens a shared operator and updates the planner's
    // cache. Keep subqueries that can do this out of partition workers.
    var ctes = new HashSet<CteDefinition>();
    var deeper = false;
    BoundExprs.VisitOuterColumns(s.Plan, 2, _ => deeper = true, ctes);
    return !deeper && ctes.Count == 0;
  }

  /// <summary>True while building a pipeline for one partition of a parallel scan.</summary>
  bool buildingPartition;

  /// <summary>Subqueries compiled now are planned at once, not on first use on a worker.</summary>
  public bool PlanSubqueriesNow => buildingPartition;

  /// <summary>The uncorrelated subqueries of the partition pipelines being built, with their runners.</summary>
  List<VSubquery> sharedSubqueries;

  /// <summary>
  /// Records an uncorrelated subquery of a partition pipeline. Its runner is planned as an
  /// ordinary query, parallel operators allowed, and runs before the workers start.
  /// </summary>
  public void ShareSubquery(BoundSubquery s)
  {
    if (sharedSubqueries == null || sharedSubqueries.Exists(x => ReferenceEquals(x.Bound.Plan, s.Plan) && x.Bound.Kind == s.Kind))
      return;
    var was = buildingPartition;
    buildingPartition = false;
    try
    {
      var runner = new VSubquery(s, this, null);
      runner.BuildPlan();
      sharedSubqueries.Add(runner);
    }
    finally
    {
      buildingPartition = was;
    }
  }

  /// <summary>
  /// Builds a pipeline for one partition: its subqueries planned now, on this thread,
  /// and without parallel operators of their own, which would plan on a worker.
  /// </summary>
  T BuildPartition<T>(Func<T> build, List<VSubquery> shared)
  {
    var was = buildingPartition;
    var wasShared = sharedSubqueries;
    buildingPartition = true;
    sharedSubqueries = shared;
    try
    {
      return build();
    }
    finally
    {
      buildingPartition = was;
      sharedSubqueries = wasShared;
    }
  }

  Operator BuildSort(LogicalSort s, VExpr limit, VExpr offset)
  {
    var input = TryOrderedAccess(s, out var ordered);
    if (ordered)
    {
      if (limit == null)
        return input;
      return ProjectOp.WithLimit(input, limit, offset);
    }
    if (!buildingPartition && CanSortInParallel(s))
    {
      var first = input;
      var shared = new List<VSubquery>();
      return new ParallelSortOp(() =>
      {
        if (first != null)
        {
          var pipeline = first;
          first = null;
          return NewSort(s, pipeline, limit, offset);
        }
        return BuildPartition(() => NewSort(s, TryOrderedAccess(s, out _), limit, offset), shared);
      }, shared);
    }
    return NewSort(s, input, limit, offset);
  }

  SortOp NewSort(LogicalSort s, Operator input, VExpr limit, VExpr offset) => new(
      input,
      s.Keys.Select(k => Compile(k.Expression)).ToArray(),
      s.Keys.Select(k => k.Descending).ToArray(),
      s.Keys.Select(k => k.NullsFirst).ToArray(),
      s.Keys.Select(k => k.Expression.Collation).ToArray(),
      limit,
      offset);

  /// <summary>Whether a sort may run over parallel partitions of a scan: see CanAggregateInParallel.</summary>
  static bool CanSortInParallel(LogicalSort s) =>
      s.Keys.TrueForAll(k => RowLocal(k.Expression)) && IsParallelPipeline(s.Input);

  /// <summary>
  /// Builds the sort's input; when an access path returns rows already in the sort's
  /// order (a key prefix fixed by equalities, then the sort columns), the sort is not needed.
  /// </summary>
  Operator TryOrderedAccess(LogicalSort s, out bool ordered)
  {
    ordered = false;
    // The shapes: Sort(Project(Filter?(Scan))) and Sort(Filter?(Scan)).
    var node = s.Input;
    LogicalProject project = null;
    if (node is LogicalProject p)
    {
      project = p;
      node = p.Input;
    }
    LogicalFilter filter = null;
    if (node is LogicalFilter f)
    {
      filter = f;
      node = f.Input;
    }
    if (node is not LogicalScan scan)
      return BuildOperator(s.Input);
    var wanted = new List<(int Ordinal, bool Descending, bool NullsFirst, Collation Collation)>();
    foreach (var key in s.Keys)
    {
      if (key.Expression is not BoundColumn c)
        return BuildOperator(s.Input);
      var expr = project == null ? c : project.Expressions[c.Index];
      if (expr is not BoundColumn source || source.Index >= scan.Table.Columns.Length && !(scan.Table.IsRowidTable && source.Index == scan.Table.Columns.Length))
        return BuildOperator(s.Input);
      var ordinal = source.Index == scan.Table.Columns.Length ? scan.Table.RowidColumn >= 0 ? scan.Table.RowidColumn : source.Index : source.Index;
      wanted.Add((ordinal, key.Descending, key.NullsFirst, key.Expression.Collation));
    }
    var access = BuildAccess(scan, filter?.Predicate, out var residual, wanted);
    if (access is OrderedAccess oa)
    {
      ordered = true;
      Operator op = oa.Operator;
      if (residual != null)
        op = Filter(op, residual);
      if (project != null)
        op = BuildProject(project, op);
      return op;
    }
    Operator result = access;
    if (residual != null)
      result = Filter(result, residual);
    if (project != null)
      result = BuildProject(project, result);
    return result;
  }

  /// <summary>Marks an access operator that returns rows in the wanted order.</summary>
  sealed class OrderedAccess(Operator op) : Operator
  {
    public readonly Operator Operator = op;

    protected override void OpenCore(ExecContext context) => throw new InvalidOperationException();

    protected override DataChunk NextCore(ExecContext context) => throw new InvalidOperationException();

    public override string Describe() => Operator.Describe();
  }

  /// <summary>
  /// Filters by a predicate. Its conjuncts without subqueries filter first, together;
  /// each conjunct with a subquery filters after them, uncorrelated ones first, so a
  /// subquery runs only for the rows every cheaper conjunct passed.
  /// </summary>
  Operator Filter(Operator input, BoundExpr predicate)
  {
    var conjuncts = new List<BoundExpr>();
    BoundExprs.Conjuncts(predicate, conjuncts);
    static bool HasSubquery(BoundExpr e) => BoundExprs.Any(e, x => x is BoundSubquery);
    static bool Correlated(BoundExpr e) => BoundExprs.Any(e, x => x is BoundSubquery { Correlated: true });
    var cheap = conjuncts.Where(c => !HasSubquery(c)).ToList();
    var op = input;
    if (cheap.Count > 0)
    {
      // The scan can enforce all these comparisons, including on earlier row layouts.
      // Otherwise retain the complete predicate and its usual evaluation order.
      if (input is TableScanOp { Comparisons: null } scan && scan.CanFilterBeforeKey &&
          StoredComparisons(scan.Table, cheap) is { } tests)
        scan.SetComparisons(tests);
      else
        op = new FilterOp(op, Compile(cheap.Aggregate(BoundExprs.And)));
    }
    foreach (var c in conjuncts.Where(c => HasSubquery(c) && !Correlated(c)))
      op = new FilterOp(op, Compile(c));
    foreach (var c in conjuncts.Where(Correlated))
      op = new FilterOp(op, Compile(c));
    return op;
  }

  // Only plain comparisons can run early. Skipping a row must not suppress a
  // function call, conversion error or any other observable expression.
  TableScanOp.StoredComparison[] StoredComparisons(TableDef table, List<BoundExpr> terms)
  {
    var tests = new TableScanOp.StoredComparison[terms.Count];
    for (var i = 0; i < terms.Count; ++i)
    {
      if (terms[i] is not BoundBinary b || !b.Op.IsComparison() || b.Op is BinaryOp.Is or BinaryOp.IsNot)
        return null;
      var column = b.Left as BoundColumn ?? b.Right as BoundColumn;
      var other = column == b.Left ? b.Right : b.Left;
      if (column == null || column.Index >= table.Columns.Length ||
          column.Type.Physical() != PhysicalType.Int64 || other.Type != column.Type ||
          other is not (BoundConstant or BoundParameter))
        return null;
      var slot = table.LayoutPositionOfOrdinal[column.Index];
      if (slot < 0)
        return null;
      tests[i] = new(slot, column == b.Left ? b.Op : b.Op.Flip(), Compile(other));
    }
    return tests;
  }

  static LogicalNode InlineSource(LogicalNode input)
  {
    while (input is LogicalCteRef { Inline: { } source })
      input = source;
    return input;
  }

  Operator FilteredScan(LogicalScan scan, BoundExpr predicate, bool[] inputs = null)
  {
    var access = BuildAccess(scan, predicate, out var residual, deferredInputs: inputs);
    if (access is OrderedAccess oa)
      access = oa.Operator;
    return residual == null ? access : Filter(access, residual);
  }

  Operator BuildFilter(LogicalFilter f, CteRead frequency = CteRead.Repeated)
  {
    var input = InlineSource(f.Input);
    if (input is LogicalScan scan)
      return FilteredScan(scan, f.Predicate);
    if (input is LogicalFilter inner && InlineSource(inner.Input) is LogicalScan { Table.HasVirtualColumns: true } source)
    {
      var read = new HashSet<int>();
      ColumnsWithOuter(inner.Predicate, read);
      ColumnsWithOuter(f.Predicate, read);
      var flags = NeededOf(source);
      var after = VirtualColumns.AfterPredicates(source.Table, catalog, flags, read);
      if (after != null)
      {
        var first = FilteredScan(source, inner.Predicate, after.Inputs);
        return new VirtualColumnOp(Filter(first, f.Predicate), after, flags);
      }
    }
    if (f.Input is LogicalJoin join)
      return BuildJoin(join, f.Predicate);
    return Filter(BuildOperator(f.Input, frequency), f.Predicate);
  }

  // ───────────────────────────── Access paths ─────────────────────────────

  sealed class Sargable
  {
    public BoundExpr Conjunct;
    public int Column;
    public BinaryOp Op;
    public BoundExpr Value;
    public List<BoundExpr> Values;
    public BoundSubquery Subquery;
    public int ListIndex;
    public bool IsNull;
    public Collation Collation;
  }

  static int ScanOrdinal(LogicalScan scan, int index)
  {
    if (index == scan.Table.Columns.Length && scan.Table.IsRowidTable)
      return scan.Table.RowidColumn >= 0 ? scan.Table.RowidColumn : index;
    return index;
  }

  /// <summary>
  /// The expression columns of a table's indexes, numbered below every column ordinal so a
  /// sargable conjunct names one as it names a column. Equal expressions share a number.
  /// </summary>
  sealed class ExpressionKeys
  {
    readonly List<BoundExpr> expressions = [];

    readonly Dictionary<(IndexDef, int), int> ids = [];

    public static ExpressionKeys Of(TableDef table)
    {
      ExpressionKeys keys = null;
      foreach (var index in table.Indexes)
      {
        if (!index.HasExpressions || index.Where != null)
          continue;
        var bound = index.KeyExpressions.Bound;
        for (var k = 0; k < bound.Length; ++k)
        {
          if (bound[k] == null)
            continue;
          keys ??= new ExpressionKeys();
          var found = keys.expressions.FindIndex(e => Binder.ExprEquals(e, bound[k]));
          if (found < 0)
          {
            found = keys.expressions.Count;
            keys.expressions.Add(bound[k]);
          }
          keys.ids[(index, k)] = -2 - found;
        }
      }
      return keys;
    }

    /// <summary>The number of an index expression equal to e, or null.</summary>
    public int? Find(BoundExpr e)
    {
      if (e is BoundColumn or BoundConstant or BoundParameter)
        return null;
      var found = expressions.FindIndex(x => Binder.ExprEquals(x, e));
      return found < 0 ? null : -2 - found;
    }

    public int Id(IndexDef index, int position) => ids[(index, position)];
  }

  /// <summary>What a sargable conjunct's side names: a column's ordinal, an index expression's number, or null.</summary>
  static int? KeyTerm(LogicalScan scan, BoundExpr e, ExpressionKeys keys) =>
      e is BoundColumn c ? ScanOrdinal(scan, c.Index) : keys?.Find(e);

  static List<Sargable> FindSargable(LogicalScan scan, List<BoundExpr> conjuncts, Func<BoundSubquery, bool> seekSubquery = null, ExpressionKeys keys = null)
  {
    var result = new List<Sargable>();
    foreach (var c in conjuncts)
    {
      switch (c)
      {
        case BoundBinary b when b.Op is BinaryOp.Equal or BinaryOp.Less or BinaryOp.LessOrEqual or BinaryOp.Greater or BinaryOp.GreaterOrEqual or BinaryOp.Is:
          {
            if (b.Left.Type != b.Right.Type)
              break;
            if (IsSeekValue(b.Right) && KeyTerm(scan, b.Left, keys) is { } left)
              result.Add(new Sargable { Conjunct = c, Column = left, Op = b.Op, Value = b.Right, Collation = b.Collation, IsNull = b.Op == BinaryOp.Is && IsNullConstant(b.Right) });
            else if (IsSeekValue(b.Left) && KeyTerm(scan, b.Right, keys) is { } right)
              result.Add(new Sargable { Conjunct = c, Column = right, Op = b.Op.Flip(), Value = b.Left, Collation = b.Collation, IsNull = b.Op == BinaryOp.Is && IsNullConstant(b.Left) });
            break;
          }
        case BoundInList { Not: false, ListIndex: > 0 } i when KeyTerm(scan, i.Operand, keys) is { } term:
          result.Add(new Sargable { Conjunct = c, Column = term, Op = BinaryOp.Equal, ListIndex = i.ListIndex, Collation = i.Collation });
          break;
        case BoundInList { Not: false } i when SeekList(i) && KeyTerm(scan, i.Operand, keys) is { } term:
          result.Add(new Sargable { Conjunct = c, Column = term, Op = BinaryOp.Equal, Values = i.Values, Collation = i.Collation });
          break;
        case BoundIsNull { Not: false } n when KeyTerm(scan, n.Operand, keys) is { } term:
          result.Add(new Sargable { Conjunct = c, Column = term, Op = BinaryOp.Is, IsNull = true });
          break;
        case BoundSubquery { Kind: SubqueryKind.In, Not: false, Correlated: false, NeverMatches: false, Operand: BoundColumn sc } s
            when seekSubquery != null && s.Plan.Columns.Count == 1 && s.Plan.Columns[0].Type == sc.Type && seekSubquery(s):
          result.Add(new Sargable { Conjunct = c, Column = ScanOrdinal(scan, sc.Index), Op = BinaryOp.Equal, Subquery = s, Collation = s.Collation });
          break;
      }
    }
    return result;
  }

  static bool SeekList(BoundInList list)
  {
    foreach (var value in list.Values)
      if (value.Type != list.Operand.Type || !IsSeekValue(value))
        return false;
    return true;
  }

  static bool IsNullConstant(BoundExpr e) => e is BoundConstant { Value.IsNull: true };

  /// <summary>
  /// Whether x IN (SELECT ...) should seek a key by the subquery's values: when its rows are
  /// estimated below a twentieth of the table's, a seek per value beats reading the table.
  /// </summary>
  bool SubquerySeekPays(BoundSubquery s, TableDef table)
  {
    var tableRows = TableRows(table);
    var values = EstimateLogicalRows(s.Plan);
    return tableRows >= 0 && values >= 0 && values * 20 < tableRows;
  }

  bool ListSeekPays(int slot, TableDef table)
  {
    // Use the same selectivity rule as IN (SELECT ...). Keep point results
    // and encoded ranges within one chunk even without table statistics.
    var rows = TableRows(table);
    var limit = rows <= 0 ? DataChunk.DefaultCapacity : (int)Math.Clamp(rows / 20, 1, DataChunk.DefaultCapacity);
    var seek = (listCounts?[slot] ?? 0) <= limit;
    listChoices?.Add((slot, limit, seek));
    return seek;
  }

  /// <summary>The rows a plan returns, estimated; -1 when unknown.</summary>
  double EstimateLogicalRows(LogicalNode node)
  {
    SqlDepth.EnsureStack();
    switch (node)
    {
      case LogicalScan s:
        return TableRows(s.Table);
      case LogicalFilter { Input: LogicalScan scan } f:
        {
          var rows = TableRows(scan.Table);
          return rows < 0 ? -1 : Math.Max(1, rows * Selectivity(f.Predicate, scan.Table, rows));
        }
      case LogicalFilter f:
        {
          var rows = EstimateLogicalRows(f.Input);
          return rows < 0 ? -1 : Math.Max(1, rows * 0.25);
        }
      case LogicalProject p:
        return EstimateLogicalRows(p.Input);
      case LogicalDistinct d:
        return EstimateLogicalRows(d.Input);
      case LogicalAggregate a:
        {
          var rows = EstimateLogicalRows(a.Input);
          return rows < 0 ? -1 : a.GroupBy.Count == 0 ? 1 : Math.Max(1, rows / 10);
        }
      default:
        return -1;
    }
  }

  /// <summary>
  /// A value fixed while a scan runs: constants, parameters and columns of enclosing
  /// queries (correlated subqueries and trigger rows push them before the scan opens), and
  /// functions with one value for the whole statement: the date and time functions, whose 'now'
  /// is the statement's time, so datetime('now', '-1 day') bounds a range, as in SQLite. random()
  /// is not one.
  /// </summary>
  static bool IsSeekValue(BoundExpr e) =>
      !BoundExprs.Any(e, x => x is BoundColumn or BoundSubquery or BoundAggregate or BoundWindow || x is BoundFunction { Function.Deterministic: false, Function.Stable: false });

  sealed class PathMatch
  {
    public IndexDef Index;
    public KeyColumn[] Key;
    public List<SeekColumn> Seek = [];
    public HashSet<BoundExpr> Used = [];
    public int Equalities;
    public bool HasRange;
    public bool IsPoint;
    public bool MultiPoint;
    public int ListColumn = -1;
    public bool Reverse;
    public bool ProvidesOrder;
    public int Score;
  }

  PathMatch Match(LogicalScan scan, KeyColumn[] key, IndexDef index, List<Sargable> sargables, bool unique, List<(int Ordinal, bool Descending, bool NullsFirst, Collation Collation)> order, ExpressionKeys keys = null)
  {
    var m = new PathMatch { Index = index, Key = key };
    var table = scan.Table;
    var k = 0;
    // A key column's term, as sargables name it, and its type.
    int Term(int position) => key[position].IsExpression ? keys.Id(index, position) : key[position].Ordinal;
    SqlType TypeAt(int position) => key[position].IsExpression ? index.KeyExpressions.Types[position]
        : key[position].Ordinal == table.Columns.Length ? SqlType.Integer : table.Columns[key[position].Ordinal].Type;
    for (; k < key.Length; ++k)
    {
      var column = key[k];
      var type = TypeAt(k);
      var term = Term(k);
      var eq = sargables.FirstOrDefault(s => s.Column == term && (s.Op == BinaryOp.Equal || s.Op == BinaryOp.Is) && CollationFits(s, column, type));
      if (eq == null)
        break;
      // Never multiply a runtime collection by another multi-value prefix.
      // Keep later terms as residual predicates instead.
      if (m.ListColumn >= 0 && (eq.Values is { Count: > 1 } || eq.Subquery != null))
        break;
      if (eq.ListIndex != 0)
      {
        if (m.MultiPoint || !ListSeekPays(eq.ListIndex - 1, table))
          break;
        m.Used.Add(eq.Conjunct);
        m.ListColumn = k;
        m.MultiPoint = true;
        m.Seek.Add(new SeekColumn { Type = type, Descending = column.Descending, Collation = column.Collation, ListIndex = eq.ListIndex });
      }
      else if (eq.IsNull)
      {
        // A rowid is never NULL: its IS NULL stays a residual filter, which is always false.
        if (index == null)
          break;
        m.Used.Add(eq.Conjunct);
        m.Seek.Add(new SeekColumn { Type = type, Descending = column.Descending, Collation = column.Collation, IsNull = true });
      }
      else if (eq.Op == BinaryOp.Is)
        break;
      else if (eq.Subquery != null)
      {
        m.Used.Add(eq.Conjunct);
        m.MultiPoint = true;
        var runner = compiler.CompileSubquery(eq.Subquery.WithOperand(null));
        m.Seek.Add(new SeekColumn { Type = type, Descending = column.Descending, Collation = column.Collation, ValuesFrom = runner });
      }
      else
      {
        m.Used.Add(eq.Conjunct);
        var values = eq.Values ?? [eq.Value];
        m.MultiPoint |= values.Count > 1;
        m.Seek.Add(new SeekColumn { Type = type, Descending = column.Descending, Collation = column.Collation, Values = values.Select(Compile).ToArray() });
      }
      ++m.Equalities;
    }
    if (k < key.Length)
    {
      var column = key[k];
      var type = TypeAt(k);
      var term = Term(k);
      var lows = sargables.Where(s => s.Column == term && s.Op is BinaryOp.Greater or BinaryOp.GreaterOrEqual && CollationFits(s, column, type)).ToList();
      var highs = sargables.Where(s => s.Column == term && s.Op is BinaryOp.Less or BinaryOp.LessOrEqual && CollationFits(s, column, type)).ToList();
      if (lows.Count > 0 || highs.Count > 0)
      {
        var seek = new SeekColumn { Type = type, Descending = column.Descending, Collation = column.Collation };
        if (lows.Count > 0)
        {
          seek.Low = Compile(lows[0].Value);
          seek.LowInclusive = lows[0].Op == BinaryOp.GreaterOrEqual;
          m.Used.Add(lows[0].Conjunct);
        }
        if (highs.Count > 0)
        {
          seek.High = Compile(highs[0].Value);
          seek.HighInclusive = highs[0].Op == BinaryOp.LessOrEqual;
          m.Used.Add(highs[0].Conjunct);
        }
        m.Seek.Add(seek);
        m.HasRange = true;
      }
    }
    m.IsPoint = unique && m.Equalities == key.Length && !m.HasRange;
    // Order: after the equality prefix, the key columns must match the wanted columns,
    // all in the key's direction or all reversed.
    if (order != null && !m.MultiPoint)
    {
      var ok = true;
      bool? reverse = null;
      for (var i = 0; i < order.Count; ++i)
      {
        var position = m.Equalities + i;
        if (position >= key.Length)
        {
          // Past the key: the row key makes index entries unique, so ordering is complete
          // only if the key was exhausted by unique columns. Be conservative.
          ok = false;
          break;
        }
        var column = key[position];
        var w = order[i];
        if (column.Ordinal != w.Ordinal || column.Collation != w.Collation)
        {
          ok = false;
          break;
        }
        var r = column.Descending != w.Descending;
        // Descending keys complement the NULL tag too. A reverse scan
        // switches both the value direction and the placement of NULLs.
        var nullsFirstInScan = column.Descending == r;
        if (w.NullsFirst != nullsFirstInScan)
        {
          if (!(column.Ordinal == table.RowidColumn || column.Ordinal == table.Columns.Length || table.Columns[column.Ordinal].NotNull))
          {
            ok = false;
            break;
          }
        }
        if (reverse != null && reverse != r)
        {
          ok = false;
          break;
        }
        reverse = r;
      }
      if (ok)
      {
        m.ProvidesOrder = true;
        m.Reverse = reverse ?? false;
      }
    }
    m.Score = (m.IsPoint ? 1000 : 0) + m.Equalities * 10 + (m.HasRange ? 5 : 0) + (m.ProvidesOrder ? 3 : 0) + (index == null ? 1 : 0);
    return m;
  }

  static bool CollationFits(Sargable s, KeyColumn column, SqlType type) =>
      type != SqlType.Text || s.IsNull || s.Collation == column.Collation;

  (VirtualColumns Before, VirtualColumns After) ScanVirtuals(TableDef table, bool[] flags, bool covering, BoundExpr predicate)
  {
    if (covering || !table.HasVirtualColumns)
      return default;
    if (predicate == null)
      return (null, VirtualColumns.ForRead(table, catalog, flags));
    var read = new HashSet<int>();
    ColumnsWithOuter(predicate, read);
    var after = VirtualColumns.ForFilteredScan(table, catalog, flags, read, out var before);
    return (before, after);
  }

  /// <summary>
  /// Chooses how to read a table under a predicate. Returns the operator; the residual
  /// is what the access path does not apply. An OrderedAccess wrapper means the rows come
  /// out in the wanted order.
  /// </summary>
  Operator BuildAccess(LogicalScan scan, BoundExpr predicate, out BoundExpr residual,
      List<(int Ordinal, bool Descending, bool NullsFirst, Collation Collation)> order = null, bool[] deferredInputs = null)
  {
    var table = scan.Table;
    var flags = deferredInputs ?? NeededOf(scan);
    var emitRowRefs = rowRefScans.Contains(scan);
    var references = referenceScans.GetValueOrDefault(scan);
    var conjuncts = new List<BoundExpr>();
    BoundExprs.Conjuncts(predicate, conjuncts);
    var expressionKeys = ExpressionKeys.Of(table);
    var sargables = FindSargable(scan, conjuncts, s => SubquerySeekPays(s, table), expressionKeys);
    var tableKey = table.IsRowidTable
        ? [new KeyColumn(table.RowidColumn >= 0 ? table.RowidColumn : table.Columns.Length, false, Collation.Binary)]
        : table.Key;
    var best = Match(scan, tableKey, null, sargables, true, order);
    foreach (var index in table.Indexes)
    {
      if (index.Where != null)
        continue;
      var key = index.Unique ? index.Columns : [.. index.Columns, .. tableKey];
      var m = Match(scan, key, index, sargables, index.Unique, order, expressionKeys);
      if (index.Unique && m.Equalities == index.Columns.Length && !m.HasRange && index.Columns.All(c => !c.IsExpression && c.Ordinal < table.Columns.Length && table.Columns[c.Ordinal].NotNull))
        m.IsPoint = true;
      else if (index.Unique)
        m.IsPoint = false;
      m.Score = (m.IsPoint ? 1000 : 0) + m.Equalities * 10 + (m.HasRange ? 5 : 0) + (m.ProvidesOrder ? 3 : 0);
      if (m.Score > best.Score && (!table.HasVirtualColumns || VirtualColumns.IndexCurrent(index, catalog)))
        best = m;
    }
    var remaining = conjuncts.Where(c => !best.Used.Contains(c)).ToList();
    residual = remaining.Count == 0 ? null : remaining.Aggregate((a, b) => BoundExprs.And(a, b));
    var seek = new SeekSpec(best.Index?.StorageId ?? table.StorageId, best.Seek, best.MultiPoint, best.ListColumn);
    // A covering entry already holds the indexed value. Other paths must
    // fetch the actual inputs, including any out-of-row text or blobs.
    var covering = best.Index != null && !best.IsPoint && !emitRowRefs && Covers(table, best.Index, flags);
    var (before, after) = ScanVirtuals(table, flags, covering, residual);
    var inputs = after?.Inputs ?? before?.Inputs ?? flags;
    if (after != null || before != null || deferredInputs != null)
      references = null;
    Operator op;
    if (best.Index == null)
    {
      if (best.IsPoint)
        op = new PointGetOp(table, null, seek, inputs, emitRowRefs, references);
      else
        op = new TableScanOp(table, seek, best.ProvidesOrder && best.Reverse, inputs, emitRowRefs, best.Seek.Count == 0, references);
    }
    else if (best.IsPoint && best.Index.Unique)
      op = new PointGetOp(table, best.Index, seek, inputs, emitRowRefs, references);
    else
    {
      op = new IndexScanOp(table, best.Index, seek, best.ProvidesOrder && best.Reverse, inputs, covering, emitRowRefs, references);
    }
    if (before != null)
      op = new VirtualColumnOp(op, before, flags);
    if (after != null)
    {
      if (residual != null)
      {
        op = Filter(op, residual);
        residual = null;
      }
      op = new VirtualColumnOp(op, after, flags);
    }
    if (best.ProvidesOrder || (order != null && order.Count == 0))
      return new OrderedAccess(op);
    return op;
  }

  static bool Covers(TableDef table, IndexDef index, bool[] flags)
  {
    var needsVirtual = false;
    var mayNeedRow = false;
    for (var o = 0; o < flags.Length; ++o)
    {
      if (!flags[o])
        continue;
      if (o == table.Columns.Length)
        continue;
      var column = table.Columns[o];
      needsVirtual |= column.IsVirtual;
      if (!column.IsPrimaryKey)
      {
        // A secondary key drops trailing zeros. Only a declared scale
        // lets us restore the original DECIMAL without the row.
        if (column.Type == SqlType.Decimal && column.DecimalPrecision < 0)
          return false;
        mayNeedRow |= column.Type is SqlType.Real or SqlType.Decimal;
      }
      if (index.Columns.Any(c => c.Ordinal == o && c.Collation == Collation.Binary))
        continue;
      if (table.KeyPositionOfOrdinal[o] >= 0 && table.Key[table.KeyPositionOfOrdinal[o]].Collation == Collation.Binary)
        continue;
      if (table.IsRowidTable && o == table.RowidColumn)
        continue;
      return false;
    }
    // A REAL or DECIMAL zero may require the row to recover its sign. If a virtual
    // result is needed too, plan its inputs and evaluation up front.
    return !mayNeedRow || !needsVirtual;
  }

  // ───────────────────────────── Joins ─────────────────────────────

  Operator BuildJoin(LogicalJoin join, BoundExpr wherePredicate)
  {
    if (join.Kind == JoinKind.Inner)
      return BuildInnerJoins(join, wherePredicate);
    return BuildBinaryJoin(join, wherePredicate);
  }

  sealed class Relation
  {
    public LogicalNode Node;
    public int Offset;
    public int Width;
    public readonly List<BoundExpr> Local = [];
  }

  /// <summary>
  /// Inner joins of any shape become one set of relations and predicates, joined in a
  /// greedy order: start from the most constrained relation, then add a relation that an
  /// equality connects to the joined ones, so no join is a cross product while a
  /// connected relation remains.
  /// </summary>
  Operator BuildInnerJoins(LogicalJoin join, BoundExpr wherePredicate)
  {
    var relations = new List<Relation>();
    var conjuncts = new List<BoundExpr>();
    Flatten(join, 0, relations, conjuncts);
    BoundExprs.Conjuncts(wherePredicate, conjuncts);
    // A lateral table function reads the rows before it: the joins keep their FROM order.
    if (relations.Count > 64 || relations.Exists(r => IsLateral(r.Node)))
      return BuildBinaryJoin(join, wherePredicate);
    // Which relations each conjunct reads.
    var masks = new List<ulong>();
    var pending = new List<BoundExpr>();
    foreach (var c in conjuncts)
    {
      if (HasCorrelatedSubquery(c))
      {
        pending.Add(c);
        masks.Add(ulong.MaxValue);
        continue;
      }
      var columns = new HashSet<int>();
      BoundExprs.Columns(c, columns);
      ulong mask = 0;
      foreach (var column in columns)
      {
        var r = relations.FindIndex(x => column >= x.Offset && column < x.Offset + x.Width);
        mask |= 1UL << r;
      }
      if (mask != 0 && (mask & (mask - 1)) == 0)
      {
        var r = System.Numerics.BitOperations.TrailingZeroCount(mask);
        relations[r].Local.Add(BoundExprs.MapColumns(c, x => Shift(x, relations[r].Offset)));
        continue;
      }
      pending.Add(c);
      masks.Add(mask);
      // An OR over several relations implies, for each relation every branch restricts,
      // the OR of those restrictions: a filter on that relation alone, applied early.
      if (c is BoundBinary { Op: BinaryOp.Or })
      {
        for (var r = 0; r < relations.Count; ++r)
        {
          if ((mask & (1UL << r)) != 0 && ImpliedRestriction(c, relations, r) is { } implied)
            relations[r].Local.Add(BoundExprs.MapColumns(implied, x => Shift(x, relations[r].Offset)));
        }
      }
    }
    AddJoinRanges(conjuncts, pending, relations);
    // Pending conjuncts read several relations (or none): they apply once all are joined.
    var pendingMasks = masks.Where((m, i) => true).ToList();
    var remaining = new List<int>(Enumerable.Range(0, relations.Count));
    int Score(int r) =>
        relations[r].Local.Count(c => c is BoundBinary { Op: BinaryOp.Equal } || c is BoundInList) * 4 + relations[r].Local.Count;
    // A cost-based order when every relation's size is known; else the greedy one.
    var steps = OrderJoins(relations, pending, pendingMasks);
    var stepIndex = 0;
    var first = steps?[0].Relation ?? remaining.OrderByDescending(Score).ThenBy(r => r).First();
    remaining.Remove(first);
    var joined = 1UL << first;
    var current = BuildSide(relations[first].Node, relations[first].Local);
    // The largest relation joined so far: a join of a fact table keeps about its rows.
    var currentRows = steps != null ? (long)Math.Min(steps[0].Rows, long.MaxValue / 2) : EstimateRows(relations[first].Node);
    // Where each original column now sits in the current output.
    var position = new Dictionary<int, int>();
    for (var c = 0; c < relations[first].Width; ++c)
      position[relations[first].Offset + c] = c;
    var width = relations[first].Width;
    var applied = new bool[pending.Count];
    while (remaining.Count > 0)
    {
      // Prefer a relation connected by an equality to what is joined; among them the most constrained.
      var next = -1;
      var best = int.MinValue;
      var step = steps?[++stepIndex];
      if (step != null)
        next = step.Relation;
      else
      foreach (var r in remaining)
      {
        var bit = 1UL << r;
        var connected = false;
        for (var i = 0; i < pending.Count; ++i)
        {
          if (!applied[i] && pendingMasks[i] != ulong.MaxValue && (pendingMasks[i] & bit) != 0 && (pendingMasks[i] & ~(joined | bit)) == 0 && IsEquality(pending[i]))
          {
            connected = true;
            break;
          }
        }
        var score = (connected ? 1_000_000 : 0) + Score(r);
        if (score > best)
        {
          best = score;
          next = r;
        }
      }
      remaining.Remove(next);
      var nextBit = 1UL << next;
      var rel = relations[next];
      var leftKeys = new List<BoundExpr>();
      var rightKeys = new List<BoundExpr>();
      var collations = new List<Collation>();
      var residual = new List<BoundExpr>();
      var newPosition = new Dictionary<int, int>(position);
      for (var c = 0; c < rel.Width; ++c)
        newPosition[rel.Offset + c] = width + c;
      for (var i = 0; i < pending.Count; ++i)
      {
        if (applied[i] || pendingMasks[i] == ulong.MaxValue || (pendingMasks[i] & ~(joined | nextBit)) != 0 || (pendingMasks[i] & nextBit) == 0)
          continue;
        applied[i] = true;
        var c = pending[i];
        if (c is BoundBinary { Op: BinaryOp.Equal } b)
        {
          var ls = SideOf(b.Left, rel);
          var rs = SideOf(b.Right, rel);
          if (ls == 1 && rs == 2)
          {
            leftKeys.Add(Remap(b.Left, position));
            rightKeys.Add(BoundExprs.MapColumns(b.Right, x => Shift(x, rel.Offset)));
            collations.Add(b.Collation);
            continue;
          }
          if (ls == 2 && rs == 1)
          {
            leftKeys.Add(Remap(b.Right, position));
            rightKeys.Add(BoundExprs.MapColumns(b.Left, x => Shift(x, rel.Offset)));
            collations.Add(b.Collation);
            continue;
          }
        }
        residual.Add(Remap(c, newPosition));
      }
      if (step is { Method: JoinMethod.Index } && TryIndexJoin(current, rel, step.Lookup, leftKeys, rightKeys, collations, width, out var indexed, out var unusedKeys))
      {
        residual.AddRange(unusedKeys);
        current = residual.Count == 0 ? indexed : Filter(indexed, residual.Aggregate(BoundExprs.And));
        currentRows = (long)Math.Min(step.Rows, long.MaxValue / 2);
        position = newPosition;
        width += rel.Width;
        joined |= nextBit;
        continue;
      }
      var relRows = step != null ? (long)Math.Min(step.RelationRows, long.MaxValue / 2) : EstimateRows(rel.Node);
      // A hash join builds its right side: build the smaller one, known from stored records.
      // The cost-based order already chose which side builds: the relation does.
      var swap = step == null && leftKeys.Count > 0 && relRows >= 0 && currentRows >= 0 && relRows > currentRows;
      var projection = swap || leftKeys.Count == 0 ? null : ProjectRelation(rel, rightKeys);
      var right = GatherBuildSide(rel.Node, rel.Local, BuildSide(rel.Node, rel.Local), projection);
      if (swap)
      {
        newPosition = [];
        for (var c = 0; c < rel.Width; ++c)
          newPosition[rel.Offset + c] = c;
        foreach (var (column, at) in position)
          newPosition[column] = rel.Width + at;
        residual.Clear();
        for (var i = 0; i < pending.Count; ++i)
        {
          if (applied[i] && pendingMasks[i] != ulong.MaxValue && (pendingMasks[i] & nextBit) != 0 && (pendingMasks[i] & ~(joined | nextBit)) == 0 && !IsKeyPair(pending[i], rel))
            residual.Add(Remap(pending[i], newPosition));
        }
      }
      var residualExpr = residual.Count == 0 ? null : residual.Aggregate(BoundExprs.And);
      if (swap)
        current = new HashJoinOp(right, current, CompileJoinKeys(rightKeys, leftKeys), CompileJoinKeys(leftKeys, rightKeys), [.. collations],
            residualExpr == null ? null : Compile(residualExpr), JoinKind.Inner);
      else
        current = leftKeys.Count > 0
            ? new HashJoinOp(current, right, CompileJoinKeys(leftKeys, rightKeys), CompileJoinKeys(rightKeys, leftKeys), [.. collations],
                residualExpr == null ? null : Compile(residualExpr), JoinKind.Inner, projection)
            {
              // A correlated subquery can reuse the hash table only if both
              // the rows and their computed keys stay the same across opens.
              InvariantBuild = !Varies(rel.Node) && !rel.Local.Exists(static e => Varies(e, 0)) &&
                  !rightKeys.Exists(static e => e is not BoundColumn && Varies(e, 0)),
            }
            : new NestedLoopJoinOp(current, right, residualExpr == null ? null : Compile(residualExpr), JoinKind.Inner);
      currentRows = step != null ? (long)Math.Min(step.Rows, long.MaxValue / 2) : relRows < 0 || currentRows < 0 ? -1 : Math.Max(currentRows, relRows);
      position = newPosition;
      width += rel.Width;
      joined |= nextBit;
    }
    // Put the columns back in the order the query expects.
    var total = relations.Sum(r => r.Width);
    var identity = true;
    for (var c = 0; c < total; ++c)
      identity &= position[c] == c;
    if (!identity)
    {
      var types = current.Types;
      var reorder = new VExpr[total];
      var outTypes = new SqlType[total];
      for (var c = 0; c < total; ++c)
      {
        reorder[c] = new VColumn(position[c]) { Type = types[position[c]] };
        outTypes[c] = types[position[c]];
      }
      current = new ProjectOp(current, reorder, outTypes);
    }
    // Conjuncts not yet applied: correlated ones and those reading no relation. They run
    // on rows in the query's column order: a correlated subquery reads its outer row's
    // columns by their positions in that order.
    var rest = new List<BoundExpr>();
    for (var i = 0; i < pending.Count; ++i)
    {
      if (!applied[i])
        rest.Add(pending[i]);
    }
    if (rest.Count > 0)
      current = Filter(current, rest.Aggregate(BoundExprs.And));
    return current;
  }

  static bool IsEquality(BoundExpr e) => e is BoundBinary { Op: BinaryOp.Equal };

  // For a.x = b.y AND a.x >= ? the same lower bound can start an index scan
  // on b.y. Keep the original conditions. Only copy simple bounds from the
  // original inner-join conjuncts, never re-evaluate a function or a subquery.
  static void AddJoinRanges(List<BoundExpr> conjuncts, List<BoundExpr> pending, List<Relation> relations)
  {
    foreach (var term in conjuncts)
    {
      if (term is not BoundBinary { Op: BinaryOp.Less or BinaryOp.LessOrEqual or BinaryOp.Greater or BinaryOp.GreaterOrEqual } range)
        continue;
      var source = range.Left as BoundColumn ?? range.Right as BoundColumn;
      if (source == null)
        continue;
      var bound = source == range.Left ? range.Right : range.Left;
      if (bound is not (BoundConstant or BoundParameter))
        continue;
      foreach (var condition in pending)
      {
        if (condition is not BoundBinary { Op: BinaryOp.Equal, Left: BoundColumn a, Right: BoundColumn b } join ||
            a.Type != b.Type || join.Collation != range.Collation)
          continue;
        var target = a.Index == source.Index ? b : b.Index == source.Index ? a : null;
        if (target == null)
          continue;
        var relation = relations.Find(r => target.Index >= r.Offset && target.Index < r.Offset + r.Width);
        if (relation?.Node is not LogicalScan scan)
          continue;
        var column = Shift(target, relation.Offset);
        var ordinal = ScanOrdinal(scan, column.Index);
        var table = scan.Table;
        bool Matches(KeyColumn key) => key.Ordinal == ordinal &&
            (column.Type != SqlType.Text || key.Collation == range.Collation);
        var primary = table.IsRowidTable
            ? ordinal == table.RowidColumn || ordinal == table.Columns.Length
            : Matches(table.Key[0]);
        if (!primary && !table.Indexes.Exists(i => i.Where == null && Matches(i.Columns[0])))
          continue;
        var implied = new BoundBinary
        {
          Left = column, Right = bound, Op = source == range.Left ? range.Op : range.Op.Flip(),
          Type = SqlType.Boolean, Collation = range.Collation,
        };
        if (!relation.Local.Exists(c => c.Collation == implied.Collation && Binder.ExprEquals(c, implied)))
          relation.Local.Add(implied);
      }
    }
  }

  /// <summary>
  /// The OR, over an OR's branches, of each branch's terms that read only relation r; null
  /// when some branch has none. It is implied by the OR, so it can filter r alone.
  /// </summary>
  static BoundExpr ImpliedRestriction(BoundExpr or, List<Relation> relations, int r)
  {
    var rel = relations[r];
    var branches = new List<BoundExpr>();
    BoundExprs.Disjuncts(or, branches);
    var terms = new List<BoundExpr>();
    BoundExpr result = null;
    foreach (var branch in branches)
    {
      terms.Clear();
      BoundExprs.Conjuncts(branch, terms);
      BoundExpr restriction = null;
      foreach (var term in terms)
      {
        var reads = false;
        if (CanFilterBeforeJoin(term, rel, ref reads) && reads)
          restriction = BoundExprs.And(restriction, term);
      }
      if (restriction == null)
        return null;
      result = result == null ? restriction : new BoundBinary { Op = BinaryOp.Or, Left = result, Right = restriction, Type = SqlType.Boolean };
    }
    return result;
  }

  // The original OR still runs after the join. Its extra filter must be safe
  // both to repeat and to run on unmatched rows. Check the column range in
  // the same walk, without collecting a set of ordinals for every term.
  static bool CanFilterBeforeJoin(BoundExpr e, Relation rel, ref bool reads)
  {
    SqlDepth.EnsureStack();
    if (e is BoundColumn column)
    {
      reads = true;
      return column.Index >= rel.Offset && column.Index < rel.Offset + rel.Width;
    }
    if (e is BoundOuterColumn || NeedsJoinedRow(e))
      return false;
    if (e is BoundBinary b)
      return CanFilterBeforeJoin(b.Left, rel, ref reads) && CanFilterBeforeJoin(b.Right, rel, ref reads);
    foreach (var child in e.Children)
      if (!CanFilterBeforeJoin(child, rel, ref reads))
        return false;
    return true;
  }

  /// <summary>
  /// Builds an index join of the current rows with a relation, through its key's leading
  /// columns. The join keys the lookup does not bind become conditions on the joined rows,
  /// in the joined layout: the current columns, then the relation's at width. False when
  /// a key value's type or collation would not encode as the key's does.
  /// </summary>
  bool TryIndexJoin(Operator current, Relation rel, Lookup lookup, List<BoundExpr> leftKeys, List<BoundExpr> rightKeys, List<Collation> collations,
      int width, out Operator result, out List<BoundExpr> unused)
  {
    result = null;
    unused = [];
    var scan = (LogicalScan)rel.Node;
    var table = scan.Table;
    if (lookup.Index != null && table.HasVirtualColumns && !VirtualColumns.IndexCurrent(lookup.Index, catalog))
      return false;
    var keyColumns = lookup.Index?.Columns ?? (table.IsRowidTable ? null : table.Key);
    var used = new bool[leftKeys.Count];
    var keys = new VExpr[lookup.Ordinals.Length];
    for (var k = 0; k < lookup.Ordinals.Length; ++k)
    {
      var ordinal = lookup.Ordinals[k];
      var type = ordinal < table.Columns.Length ? table.Columns[ordinal].Type : SqlType.Integer;
      var collation = keyColumns == null ? Collation.Binary : keyColumns[k].Collation;
      var j = -1;
      for (var i = 0; i < rightKeys.Count; ++i)
      {
        if (!used[i] && rightKeys[i] is BoundColumn c && c.Index == ordinal && leftKeys[i].Type == type &&
            (type != SqlType.Text || collations[i] == collation))
        {
          j = i;
          break;
        }
      }
      if (j < 0)
        return false;
      used[j] = true;
      keys[k] = Compile(leftKeys[j]);
    }
    for (var i = 0; i < leftKeys.Count; ++i)
    {
      if (used[i])
        continue;
      unused.Add(new BoundBinary
      {
        Op = BinaryOp.Equal,
        Left = leftKeys[i],
        Right = BoundExprs.MapColumns(rightKeys[i], x => Shift(x, -width)),
        Type = SqlType.Boolean,
        Collation = collations[i],
      });
    }
    var predicate = rel.Local.Count == 0 ? null : rel.Local.Aggregate(BoundExprs.And);
    var filter = predicate == null ? null : Compile(predicate);
    var flags = NeededOf(scan);
    var covering = lookup.Index != null && Covers(table, lookup.Index, flags);
    var (before, after) = ScanVirtuals(table, flags, covering, predicate);
    result = new IndexJoinOp(current, table, lookup.Index, keys, lookup.Unique, filter, flags, covering, before, after);
    return true;
  }

  VExpr[] CompileJoinKeys(List<BoundExpr> keys, List<BoundExpr> opposite)
  {
    var result = new VExpr[keys.Count];
    for (var i = 0; i < result.Length; ++i)
    {
      var key = Compile(keys[i]);
      result[i] = key.Type == SqlType.Integer && opposite[i].Type == SqlType.Real
          ? new VExactRealKey(key) { Type = SqlType.Real } : key;
    }
    return result;
  }

  /// <summary>An equality between the joined relations and rel: a hash key, not a residual.</summary>
  static bool IsKeyPair(BoundExpr e, Relation rel) =>
      e is BoundBinary { Op: BinaryOp.Equal } b && SideOf(b.Left, rel) + SideOf(b.Right, rel) == 3;

  /// <summary>1: reads joined relations only; 2: reads the given relation only; 0: both or none.</summary>
  static int SideOf(BoundExpr e, Relation rel)
  {
    var columns = new HashSet<int>();
    BoundExprs.Columns(e, columns);
    if (columns.Count == 0)
      return 0;
    var inRel = columns.Count(c => c >= rel.Offset && c < rel.Offset + rel.Width);
    if (inRel == columns.Count)
      return 2;
    return inRel == 0 ? 1 : 0;
  }

  static BoundExpr Remap(BoundExpr e, Dictionary<int, int> position) =>
      BoundExprs.MapColumns(e, x => new BoundColumn { Index = position[x.Index], Type = x.Type, Name = x.Name, Source = x.Source, Collation = x.Collation });

  static bool HasCorrelatedSubquery(BoundExpr expression) =>
      BoundExprs.Any(expression, static e => e is BoundSubquery { Correlated: true });

  static void Flatten(LogicalNode node, int offset, List<Relation> relations, List<BoundExpr> conjuncts)
  {
    SqlDepth.EnsureStack();
    // MapColumns shifts the ON expression, but outer references inside a
    // subquery still address this join's local row. Keep that row layout.
    if (node is LogicalJoin { Kind: JoinKind.Inner } j && (offset == 0 || !HasCorrelatedSubquery(j.Condition)))
    {
      Flatten(j.Left, offset, relations, conjuncts);
      Flatten(j.Right, offset + j.Left.Columns.Count, relations, conjuncts);
      var on = new List<BoundExpr>();
      BoundExprs.Conjuncts(j.Condition, on);
      foreach (var c in on)
        conjuncts.Add(offset == 0 ? c : BoundExprs.MapColumns(c, x => new BoundColumn { Index = x.Index + offset, Type = x.Type, Name = x.Name, Source = x.Source, Collation = x.Collation }));
      return;
    }
    relations.Add(new Relation { Node = node, Offset = offset, Width = node.Columns.Count });
  }

  Operator BuildBinaryJoin(LogicalJoin join, BoundExpr wherePredicate)
  {
    var leftWidth = join.Left.Columns.Count;
    var where = new List<BoundExpr>();
    BoundExprs.Conjuncts(wherePredicate, where);
    var on = new List<BoundExpr>();
    BoundExprs.Conjuncts(join.Condition, on);
    var leftOnly = new List<BoundExpr>();
    var rightOnly = new List<BoundExpr>();
    var above = new List<BoundExpr>();
    var joinConjuncts = new List<BoundExpr>();
    var kind = join.Kind;
    // WHERE conjuncts: push to a side when they read only it and the join does not null-extend it.
    foreach (var c in where)
    {
      var side = Side(c, leftWidth);
      if (side == 1 && kind is JoinKind.Inner or JoinKind.Left)
        leftOnly.Add(c);
      else if (side == 2 && kind is JoinKind.Inner or JoinKind.Right)
        rightOnly.Add(BoundExprs.MapColumns(c, x => Shift(x, leftWidth)));
      else if (kind == JoinKind.Inner && side != 0)
        joinConjuncts.Add(c);
      else
        above.Add(c);
    }
    // ON conjuncts: a side-only conjunct filters the side the join does not preserve.
    foreach (var c in on)
    {
      var side = Side(c, leftWidth);
      if (side == 1 && kind is JoinKind.Inner or JoinKind.Right)
        leftOnly.Add(c);
      else if (side == 2 && kind is JoinKind.Inner or JoinKind.Left)
        rightOnly.Add(BoundExprs.MapColumns(c, x => Shift(x, leftWidth)));
      else
        joinConjuncts.Add(c);
    }
    var left = BuildSide(join.Left, leftOnly);
    if (IsLateral(join.Right))
    {
      if (kind is not (JoinKind.Inner or JoinKind.Left))
        throw ZoneTreeSqlException.Error("a table-valued function that reads earlier tables cannot be the right side of a RIGHT or FULL join");
      var applied = new ApplyOp(left, BuildSide(join.Right, rightOnly), kind,
          joinConjuncts.Count == 0 ? null : Compile(joinConjuncts.Aggregate(BoundExprs.And)));
      return above.Count == 0 ? applied : Filter(applied, above.Aggregate(BoundExprs.And));
    }
    // Equality conjuncts with one side's columns on each side become hash keys.
    var leftKeys = new List<BoundExpr>();
    var rightKeys = new List<BoundExpr>();
    var collations = new List<Collation>();
    var residual = new List<BoundExpr>();
    foreach (var c in joinConjuncts)
    {
      if (c is BoundBinary { Op: BinaryOp.Equal } b)
      {
        var ls = Side(b.Left, leftWidth);
        var rs = Side(b.Right, leftWidth);
        if (ls == 1 && rs == 2)
        {
          leftKeys.Add(b.Left);
          rightKeys.Add(BoundExprs.MapColumns(b.Right, x => Shift(x, leftWidth)));
          collations.Add(b.Collation);
          continue;
        }
        if (ls == 2 && rs == 1)
        {
          leftKeys.Add(b.Right);
          rightKeys.Add(BoundExprs.MapColumns(b.Left, x => Shift(x, leftWidth)));
          collations.Add(b.Collation);
          continue;
        }
      }
      residual.Add(c);
    }
    var residualExpr = residual.Count == 0 ? null : residual.Aggregate(BoundExprs.And);
    var projection = ProjectBuildSide(join, rightKeys, residualExpr, above);
    var right = GatherBuildSide(join.Right, rightOnly, BuildSide(join.Right, rightOnly), projection);
    Operator op;
    if (leftKeys.Count > 0)
    {
      op = new HashJoinOp(left, right,
          CompileJoinKeys(leftKeys, rightKeys),
          CompileJoinKeys(rightKeys, leftKeys),
          [.. collations],
          residualExpr == null ? null : Compile(residualExpr),
          kind, projection);
    }
    else
      op = new NestedLoopJoinOp(left, right, residualExpr == null ? null : Compile(residualExpr), kind);
    if (above.Count > 0)
      op = Filter(op, above.Aggregate(BoundExprs.And));
    return op;
  }

  /// <summary>
  /// The columns of a build relation over one table scan that the query reads, the only ones its partitions
  /// and hash table keep, as an outer join keeps them; null to keep all. Remaps the build keys to them.
  /// </summary>
  HashJoinOp.BuildProjection ProjectRelation(Relation rel, List<BoundExpr> rightKeys)
  {
    var node = rel.Node;
    while (node is LogicalFilter)
      node = node.Inputs.Single();
    if (node is not LogicalScan scan || !needed.TryGetValue(scan, out var flags) || flags.Length != rel.Width)
      return null;
    var keep = new HashSet<int>();
    for (var c = 0; c < flags.Length; ++c)
    {
      if (flags[c])
        keep.Add(c);
    }
    foreach (var key in rightKeys)
      ColumnsWithOuter(key, keep);
    if (keep.Count == rel.Width)
      return null;
    var columns = keep.Order().ToArray();
    var position = new Dictionary<int, int>(columns.Length);
    for (var i = 0; i < columns.Length; ++i)
      position.Add(columns[i], i);
    for (var i = 0; i < rightKeys.Count; ++i)
      rightKeys[i] = Remap(rightKeys[i], position);
    return new HashJoinOp.BuildProjection(rel.Node.Types, columns);
  }

  // A right-only ON filter runs before the gather. Keep its inputs out of both
  // the partition buffers and hash table unless the join itself or a parent reads
  // them. Only the build keys read the packed row. Residuals and parents see
  // the original join ordinals, including references from correlated subqueries.
  HashJoinOp.BuildProjection ProjectBuildSide(LogicalJoin join, List<BoundExpr> rightKeys, BoundExpr residual, List<BoundExpr> above)
  {
    if (rightKeys.Count == 0 || joinOutputs == null || !joinOutputs.TryGetValue(join, out var outputs))
      return null;
    var joined = new HashSet<int>(outputs);
    ColumnsWithOuter(residual, joined);
    foreach (var filter in above)
      ColumnsWithOuter(filter, joined);
    var width = join.Left.Columns.Count;
    var keep = new HashSet<int>(joined.Where(i => i >= width).Select(i => i - width));
    foreach (var key in rightKeys)
      ColumnsWithOuter(key, keep);
    if (keep.Count == join.Right.Columns.Count)
      return null;
    var columns = keep.Order().ToArray();
    var position = new Dictionary<int, int>(columns.Length);
    for (var i = 0; i < columns.Length; ++i)
      position.Add(columns[i], i);
    for (var i = 0; i < rightKeys.Count; ++i)
      rightKeys[i] = Remap(rightKeys[i], position);
    return new HashJoinOp.BuildProjection(join.Right.Types, columns);
  }

  Operator BuildSide(LogicalNode node, List<BoundExpr> predicates)
  {
    if (predicates.Count == 0)
      return BuildOperator(node);
    var predicate = predicates.Aggregate(BoundExprs.And);
    if (node is LogicalFilter f)
      return BuildFilter(new LogicalFilter { Input = f.Input, Predicate = BoundExprs.And(f.Predicate, predicate), Columns = f.Columns });
    if (node is LogicalJoin j)
      return BuildJoin(j, predicate);
    return BuildFilter(new LogicalFilter { Input = node, Predicate = predicate, Columns = node.Columns });
  }

  static BoundColumn Shift(BoundColumn c, int offset) =>
      new BoundColumn { Index = c.Index - offset, Type = c.Type, Name = c.Name, Source = c.Source, Collation = c.Collation };

  /// <summary>0: no columns or both sides; 1: left only; 2: right only.</summary>
  static int Side(BoundExpr e, int leftWidth)
  {
    var columns = new HashSet<int>();
    BoundExprs.Columns(e, columns);
    if (HasCorrelatedSubquery(e))
      return 0;
    if (columns.Count == 0)
      return 0;
    var left = columns.Any(c => c < leftWidth);
    var right = columns.Any(c => c >= leftWidth);
    return left && right ? 0 : left ? 1 : 2;
  }

  // ───────────────────────────── CTEs ─────────────────────────────

  readonly Dictionary<CteDefinition, Operator> cteOperators = [];

  RecursiveCteOp BuildRecursion(CteDefinition cte) =>
      new(cte, BuildOperator(cte.Initial), BuildOperator(cte.Plan),
          cte.RecursiveLimit == null ? null : Compile(cte.RecursiveLimit), cte.RecursiveOffset == null ? null : Compile(cte.RecursiveOffset));

  public ColumnStore MaterializeCte(LogicalCteRef reference, ExecContext context, int[] slots)
  {
    // The CTE's plan runs inside the plan that reads it: CTEs that read CTEs recurse as deep as they nest.
    SqlDepth.EnsureStack();
    var cte = reference.Cte;
    var outerId = reference.OuterOffset is int offset ? context.OuterRowId(offset) : 0;
    if (cteResults.TryGetValue(cte, out var cached))
    {
      if (cached.Execution == context.ExecutionId && cached.OuterId == outerId)
        return cached.Rows;
      cached.Held.Release();
      cteResults.Remove(cte);
    }
    using var scope = new ExecContext.OuterScope(context, reference.OuterOffset ?? 0);
    if (!cteOperators.TryGetValue(cte, out var op))
    {
      op = cte.Recursive ? BuildRecursion(cte) : BuildOperator(cte.Plan);
      if (slots != null)
      {
        var columns = new VExpr[slots.Length];
        var types = new SqlType[slots.Length];
        for (var i = 0; i < slots.Length; ++i)
        {
          types[i] = op.Types[slots[i]];
          columns[i] = new VColumn(slots[i]) { Type = types[i] };
        }
        op = new ProjectOp(op, columns, types);
      }
      cteOperators[cte] = op;
    }
    var rows = new ColumnStore(op.Types);
    MemoryHold held = default;
    op.Open(context);
    try
    {
      DataChunk chunk;
      while ((chunk = op.Next(context)) != null)
      {
        if (chunk.Count == 0)
          continue;
        if (context.Memory != null)
          held.Add(context.Memory, MemoryEstimate.Rows(chunk.Columns, 0, chunk.Count, MemoryEstimate.RowBytes(rows.Types), MemoryEstimate.HasBytes(rows.Types)));
        rows.Append(chunk);
      }
    }
    finally
    {
      op.Close();
    }
    cteResults[cte] = (context.ExecutionId, outerId, rows, held);
    return rows;
  }

  // ───────────────────────────── DML ─────────────────────────────

  internal (VExpr[] Checks, string[] Names) CompileChecks(TableDef table, bool[] required)
  {
    if (table.Checks.Count == 0)
      return ([], []);
    var binder = new Binder(catalog, null, null, false);
    var checks = new VExpr[table.Checks.Count];
    // Collect the bound inputs. Walking the SQL names would also require
    // virtual values used only on a skipped path through the constraint.
    var read = required == null ? null : new HashSet<int>();
    for (var i = 0; i < checks.Length; ++i)
    {
      var check = binder.BindCheck(table.Checks[i].Expression, table);
      if (read != null)
        BoundExprs.Columns(check, read);
      checks[i] = Compile(check);
    }
    if (read != null)
      foreach (var ordinal in read)
        required[ordinal] = true;
    var names = table.Checks.Select(c => c.Name ?? c.Sql ?? "CHECK").ToArray();
    return (checks, names);
  }

  /// <summary>
  /// The generated columns of a table, compiled over the table row, ordered so a column
  /// is computed after the generated columns it reads.
  /// </summary>
  (ColumnDef Column, VExpr Value)[] CompileGenerated(TableDef table, HashSet<int> updated = null, bool[] required = null)
  {
    if (!Array.Exists(table.Columns, static c => c.Generated != null))
      return [];
    var ordered = BindGenerated(catalog.Functions, table, updated, required);
    return ExpressionCompiler.CompileGenerated(table, ordered);
  }

  // Backfill just the added column. Existing STORED values are inputs, even
  // if the function used to produce them has since been replaced.
  internal (ColumnDef Column, VExpr Value)[] CompileAddedColumn(TableDef table)
  {
    var required = new bool[table.ColumnCount];
    required[^1] = true;
    var bound = BindGenerated(catalog.Functions, table, required: required, added: table.Columns[^1]);
    return ExpressionCompiler.CompileGenerated(table, bound);
  }

  // Bind in dependency order. A read stops at stored columns. A write also
  // follows dependencies of stored expressions and tracks moving index keys.
  internal static BoundGenerated[] BindGenerated(FunctionRegistry functions, TableDef table,
      HashSet<int> updated = null, bool[] required = null, bool reading = false, ColumnDef added = null,
      bool[] available = null)
  {
    var binder = new Binder(functions);
    var ordered = new List<BoundGenerated>();
    const byte visiting = 1, bound = 2, eager = 3;
    var state = new byte[table.ColumnCount];
    foreach (var column in table.Columns)
      if (required == null || required[column.Ordinal])
        Bind(column);
    // Validate the entire graph, then walk it backwards from the outputs.
    // A dependency used only inside a branch must wait for the selected rows.
    if (required != null && ordered.Count > 1)
      for (var i = ordered.Count - 1; i >= 0; --i)
      {
        var item = ordered[i];
        if (required[item.Ordinal] || state[item.Ordinal] == eager || table.Columns[item.Ordinal].GeneratedStored)
          RequireInputs(item.Value);
        else
          ordered[i] = item with { Deferred = true };
      }
    return [.. ordered];

    void RequireInputs(BoundExpr expression)
    {
      SqlDepth.EnsureStack();
      if (expression is BoundCase or BoundFunction { Function: { Registered: false, Name: "iif" or "ifnull" or "coalesce" } })
        return;
      if (expression is BoundColumn c && c.Index < state.Length)
        state[c.Index] = eager;
      foreach (var child in expression.Children)
        RequireInputs(child);
    }

    // Recomputing a stored value can use a newer implementation of a function,
    // even through a virtual dependency. Check the syntax so folded calls count.
    bool CallsRegisteredFunction(Expr expression)
    {
      if (functions is { IsEmpty: false })
        foreach (var node in SqlNodes.Descendants(expression))
          if (node is FunctionExpr call && functions.HasScalar(call.Name))
            return true;
      return false;
    }

    void Bind(ColumnDef column)
    {
      var i = column.Ordinal;
      if (column.Generated == null || state[i] == bound || available?[i] == true)
        return;
      if (column.GeneratedStored && (reading || added != null && column != added))
        return;
      SqlDepth.EnsureStack();
      if (state[i] == visiting)
        throw ZoneTreeSqlException.Error($"generated column loop on \"{column.Name}\"");
      state[i] = visiting;
      var value = binder.BindOverTable(column.Generated, table, generated: true);
      if (BoundExprs.Any(value, static e => e is BoundFunction { Function.Deterministic: false }))
        throw ZoneTreeSqlException.Error("non-deterministic functions prohibited in generated columns");
      var reads = new HashSet<int>();
      BoundExprs.Columns(value, reads);
      foreach (var r in reads)
      {
        if (reading && (r >= table.ColumnCount || !table.Columns[r].IsVirtual))
          required[r] = true;
        if (r < table.ColumnCount)
          Bind(table.Columns[r]);
      }
      if (updated != null && (reads.Overlaps(updated) || CallsRegisteredFunction(column.Generated)))
        updated.Add(i);
      if (value.Type != column.Type && value.Type != SqlType.Null)
        value = new BoundCast { Operand = value, Type = column.Type, Implicit = true, Store = true };
      ordered.Add(new BoundGenerated(i, value));
      state[i] = bound;
    }
  }

  // The values needed regardless of which trigger and conflict branches run.
  internal static bool[] WriteColumns(TableDef table)
  {
    if (!table.HasVirtualColumns)
      return null;
    var required = Storage.TableCodec.IndexedOrdinalsOf(table);
    foreach (var column in table.Columns)
      if (column.GeneratedStored || column.NotNull)
        required[column.Ordinal] = true;
    foreach (var fk in table.ForeignKeys)
      foreach (var ordinal in fk.Columns)
        required[ordinal] = true;
    return required;
  }

  VirtualColumns RequireWriteSource(LogicalNode source, TableDef table, bool[] required, BoundUpdate update = null)
  {
    var columns = new HashSet<int>(source.Columns.Count);
    if (update != null)
      foreach (var set in update.Sets)
        RequireInputs(set.Value, required == null ? null : columns);
    // On a table-shaped input, virtuals used only by SET can wait for
    // the selected targets, after LIMIT and any refresh by earlier writes.
    VirtualColumns setVirtuals = null;
    if (required != null && update is { HasFrom: false })
    {
      setVirtuals = VirtualColumns.Additional(table, catalog, columns, required);
      columns.Clear();
    }
    for (var i = 0; i < source.Columns.Count; ++i)
      if (required == null || i >= table.ColumnCount || !table.Columns[i].IsVirtual || required[i])
        columns.Add(i);
    Require(source, columns);
    return setVirtuals;
  }

  ReturningPlan BuildReturning(BoundReturning returning, TableDef table, bool[] required)
  {
    if (returning == null)
      return null;
    // RETURNING sees only the final row. An old value or a rejected insert
    // candidate may not even have a valid result for the same expression.
    var read = required == null ? null : new HashSet<int>();
    foreach (var e in returning.Expressions)
      RequireInputs(e, read);
    var extra = read == null ? null : VirtualColumns.Additional(table, catalog, read, required);
    return new ReturningPlan
    {
      Virtuals = extra,
      Expressions = returning.Expressions.Select(Compile).ToArray(),
      Columns = returning.Columns,
      ReadsTarget = returning.ReadsTarget,
      Vectors = new Vector[returning.Expressions.Count],
    };
  }

  (int Ordinal, VExpr Value)[] CompileReplaceDefaults(TableDef table, ConflictAction action, VExpr[] defaults = null)
  {
    if (action is not (ConflictAction.Replace or ConflictAction.Default))
      return null;
    List<(int, VExpr)> values = null;
    Binder binder = null;
    foreach (var column in table.Columns)
    {
      if (!column.NotNull || column.Default == null || column.Generated != null || column.Ordinal == table.RowidColumn ||
          action == ConflictAction.Default && column.NotNullAction != ConflictAction.Replace)
        continue;
      var expression = defaults?[column.Ordinal];
      if (expression == null)
      {
        binder ??= new Binder(catalog, table.Sql, null, false);
        expression = Compile(binder.BindStandalone(column.Default, column.Type));
      }
      (values ??= []).Add((column.Ordinal, expression));
    }
    return values?.ToArray();
  }

  static bool IsParameterRow(BoundInsert insert, VExpr[][] values)
  {
    if (values is not [var row] || row.Length != insert.Table.Columns.Length ||
        row.Length != insert.ParameterTypes.Length)
      return false;
    for (var c = 0; c < row.Length; ++c)
      if (insert.TargetOrdinals[c] != c || row[c] is not VParameter p || p.Index != c ||
          p.Type != insert.ParameterTypes[c] || p.Type != insert.Table.Columns[c].Type)
        return false;
    return true;
  }

  InsertPlan BuildInsert(BoundInsert i)
  {
    insertTarget = i.Table;
    Require(i.Source, AllColumns(i.Source));
    var readsTarget = insertTarget == null;
    insertTarget = null;
    var required = WriteColumns(i.Table);
    var (checks, names) = CompileChecks(i.Table, required);
    var generated = CompileGenerated(i.Table, required: required);
    var returning = BuildReturning(i.Returning, i.Table, required);
    var upserts = i.Upserts == null ? null : new UpsertPlan[i.Upserts.Length];
    for (var n = 0; n < (upserts?.Length ?? 0); ++n)
    {
      var clause = i.Upserts[n];
      VirtualRowPair whereInputs = null, setInputs = null;
      if (!clause.DoNothing)
      {
        var read = required == null ? null : new HashSet<int>();
        RequireInputs(clause.Where, read);
        if (read != null)
          whereInputs = VirtualRowPair.Create(i.Table, catalog, read, required, required.Length);
        read?.Clear();
        foreach (var set in clause.Sets)
          RequireInputs(set.Value, read);
        if (read != null)
          setInputs = VirtualRowPair.Create(i.Table, catalog, read, required, required.Length);
      }
      upserts[n] = new UpsertPlan
      {
        TargetIndex = clause.TargetIndex,
        TargetIsPrimaryKey = clause.TargetIsPrimaryKey,
        DoNothing = clause.DoNothing,
        OldVirtuals = clause.DoNothing ? null : VirtualColumns.ForWrite(i.Table, catalog, required),
        WhereVirtuals = whereInputs,
        SetVirtuals = setInputs,
        Update = clause.DoNothing ? null : new UpdatePlan
        {
          Table = i.Table,
          Assignments = clause.Assignments,
          Sets = clause.Sets.Select(s => (s.Ordinal, Compile(s.Value))).ToArray(),
          Action = ConflictAction.Abort,
          Checks = checks,
          CheckNames = names,
          Generated = generated,
          Returning = returning,
        },
        Where = clause.Where == null ? null : Compile(clause.Where),
      };
    }
    var targeted = new bool[i.Table.Columns.Length + 1];
    foreach (var t in i.TargetOrdinals)
      targeted[t] = true;
    // INSERT SELECT reads the source once and buffers the chosen rows
    // before writing, even when the source also reads the target table.
    var source = BuildOperator(i.Source, CteRead.Once);
    var values = (source as ValuesOp)?.Rows;
    // A single row already evaluates every expression before its write.
    // Plain constants and bound parameters cannot see an earlier row's effects.
    var computed = values is { Length: > 1 } && Array.Exists(values,
        static row => Array.Exists(row, static e => e is not (VConstant or VParameter)));
    if (computed && (readsTarget || returning != null || i.Table.View != null))
      values = null;
    var defaults = i.Defaults.Select(d => d == null ? null : Compile(d)).ToArray();
    var parameterRow = IsParameterRow(i, values);
    var replaceDefaults = CompileReplaceDefaults(i.Table, i.Action, defaults);
    return new InsertPlan
    {
      Bound = i,
      Table = i.Table,
      Targets = i.TargetOrdinals,
      Targeted = targeted,
      ValuesRows = values,
      ParameterRow = parameterRow,
      PrivateBindings = parameterRow && i.Table.View == null && i.Action == ConflictAction.Default &&
          i.Table.PrimaryKeyAction != ConflictAction.Replace && upserts == null && returning == null &&
          checks.Length == 0 && generated.Length == 0 && replaceDefaults == null &&
          i.Table.ForeignKeys.Count == 0 && catalog.TriggersOf(i.Table.ObjectId).Length == 0 &&
          i.Table.Indexes.TrueForAll(static index => index.Where == null && !index.HasExpressions &&
              index.UniqueAction != ConflictAction.Replace),
      BufferForTriggers = computed,
      Source = source,
      Defaults = defaults,
      ReplaceDefaults = replaceDefaults,
      Action = i.Action,
      Checks = checks,
      CheckNames = names,
      Returning = returning,
      Upserts = upserts,
      Generated = generated,
    };
  }

  static bool HasSubquery(BoundExpr e) => e != null && BoundExprs.Any(e, x => x is BoundSubquery);

  /// <summary>Whether the filters, projections or joins of a plan hold a subquery.</summary>
  static bool HasSubquery(LogicalNode node) =>
      node switch
      {
        LogicalFilter f => HasSubquery(f.Predicate),
        LogicalProject p => p.Expressions.Any(HasSubquery),
        LogicalJoin j => HasSubquery(j.Condition),
        LogicalSort s => s.Keys.Any(k => HasSubquery(k.Expression)),
        _ => false,
      } || node.Inputs.Any(HasSubquery);

  static LogicalScan FindScan(LogicalNode node)
  {
    SqlDepth.EnsureStack();
    return node switch
    {
      LogicalScan s => s,
      LogicalFilter f => FindScan(f.Input),
      LogicalSort s => FindScan(s.Input),
      LogicalLimit l => FindScan(l.Input),
      _ => null,
    };
  }

  /// <summary>
  /// Lets the scan of an UPDATE or DELETE leave the out-of-row values of the columns nothing in
  /// the statement reads as references, so it does not read their chunks: an UPDATE keeps an
  /// unchanged value's chunks, and a DELETE deletes them by the stored row.
  /// </summary>
  /// <remarks>
  /// A column is read by the source's filters and limits, by SET expressions, RETURNING,
  /// CHECK constraints, generated columns, indexes (key, INCLUDE, expression and partial-index
  /// columns), this table's foreign keys, and other tables' foreign keys that reference it. A
  /// trigger on the statement's event may read any column through OLD and NEW: then none stays
  /// a reference; so with a sort (DELETE ... ORDER BY ... LIMIT), which holds its rows. The
  /// executor reads references itself before triggers and foreign-key actions it meets at run
  /// time, should the schema have changed after planning.
  /// </remarks>
  void LeaveUnreadValues(LogicalScan scan, TableDef table, LogicalNode source, IEnumerable<BoundExpr> setValues, BoundReturning returning, TriggerEvent ev)
  {
    if (catalog.TriggersOf(table.ObjectId).Any(t => t.Event == ev))
      return;
    // A sort holds its rows, and may hold them outside memory: it gets values, not references.
    if (HasSort(source))
      return;
    var read = new HashSet<int>();
    ChainColumns(source, read);
    foreach (var e in setValues)
      ColumnsWithOuter(e, read);
    if (returning != null)
    {
      foreach (var e in returning.Expressions)
        ColumnsWithOuter(e, read);
    }
    foreach (var fk in table.ForeignKeys)
      read.UnionWith(fk.Columns);
    // CHECK and generated expressions, and other tables' references, by the names they use.
    var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    void Names(Parsing.Expr e)
    {
      foreach (var node in Parsing.SqlNodes.Descendants(e))
      {
        if (node is Parsing.ColumnExpr ce)
          named.Add(ce.Column);
      }
    }
    foreach (var check in table.Checks)
      Names(check.Expression);
    foreach (var c in table.Columns)
    {
      // A generated column is computed again on every write: its old value is read to compare,
      // which keeps its chunks when it comes out the same.
      if (c.Generated != null)
      {
        Names(c.Generated);
        named.Add(c.Name);
      }
    }
    foreach (var other in catalog.Tables.Values)
    {
      foreach (var fk in other.ForeignKeys)
      {
        if (string.Equals(fk.ParentTable, table.Name, StringComparison.OrdinalIgnoreCase) && fk.ParentColumns != null)
          named.UnionWith(fk.ParentColumns);
      }
    }
    var indexed = Storage.TableCodec.IndexedOrdinalsOf(table);
    var columns = new bool[table.Columns.Length + 1];
    var any = false;
    foreach (var c in table.Columns)
    {
      if (c.Type is not (SqlType.Text or SqlType.Blob) || table.LayoutPositionOfOrdinal[c.Ordinal] < 0
          || read.Contains(c.Ordinal) || indexed[c.Ordinal] || named.Contains(c.Name))
        continue;
      columns[c.Ordinal] = true;
      any = true;
    }
    if (any)
      referenceScans[scan] = new OutOfRowReferences(columns, readOnlyOnly: false);
  }

  static bool HasSort(LogicalNode node)
  {
    SqlDepth.EnsureStack();
    return node switch
    {
      LogicalSort => true,
      LogicalFilter f => HasSort(f.Input),
      LogicalLimit l => HasSort(l.Input),
      _ => false,
    };
  }

  /// <summary>The columns the filters, sorts and limits between a DML statement's source and its scan read.</summary>
  static void ChainColumns(LogicalNode node, HashSet<int> result)
  {
    SqlDepth.EnsureStack();
    switch (node)
    {
      case LogicalFilter f:
        ColumnsWithOuter(f.Predicate, result);
        ChainColumns(f.Input, result);
        break;
      case LogicalSort sort:
        foreach (var k in sort.Keys)
          ColumnsWithOuter(k.Expression, result);
        ChainColumns(sort.Input, result);
        break;
      case LogicalLimit l:
        if (l.Limit != null)
          ColumnsWithOuter(l.Limit, result);
        if (l.Offset != null)
          ColumnsWithOuter(l.Offset, result);
        ChainColumns(l.Input, result);
        break;
    }
  }

  /// <summary>
  /// Lets a query's scan leave the out-of-row values of the columns that reach its results
  /// untouched as references, which the API reads when the application asks for the value, or
  /// streams in part (<see cref="ResultReferences"/>).
  /// </summary>
  /// <remarks>
  /// Only a plain pipeline qualifies: projections, filters, limits and the trim of hidden
  /// columns over one table scan. These move a value's reference without reading it; anything
  /// else (sorts, joins, aggregates, DISTINCT, set operations, windows) reads every value. A
  /// column a filter, or a projection other than the bare column, reads is read in the scan.
  /// </remarks>
  void LeaveResultValues(LogicalNode root)
  {
    var passing = new HashSet<int>(Enumerable.Range(0, root.Columns.Count));
    var read = new HashSet<int>();
    var node = root;
    while (true)
    {
      switch (node)
      {
        case LogicalTrim t:
          node = t.Input;
          continue;
        case LogicalLimit l:
          if (l.Limit != null)
            ColumnsWithOuter(l.Limit, read);
          if (l.Offset != null)
            ColumnsWithOuter(l.Offset, read);
          node = l.Input;
          continue;
        case LogicalFilter f:
          ColumnsWithOuter(f.Predicate, read);
          node = f.Input;
          continue;
        case LogicalProject p:
          {
            var nextPassing = new HashSet<int>();
            var nextRead = new HashSet<int>();
            var unused = unusedOutputs?.GetValueOrDefault(p);
            for (var i = 0; i < p.Expressions.Count; ++i)
            {
              var e = p.Expressions[i];
              if (e is BoundColumn column)
              {
                if (read.Contains(i))
                  nextRead.Add(column.Index);
                else if (passing.Contains(i))
                  nextPassing.Add(column.Index);
                continue;
              }
              if (unused?[i] != true)
                ColumnsWithOuter(e, nextRead);
            }
            passing = nextPassing;
            read = nextRead;
            node = p.Input;
            continue;
          }
        case LogicalScan scan:
          {
            var table = scan.Table;
            if (table.View != null)
              return;
            var columns = new bool[table.Columns.Length + 1];
            var any = false;
            foreach (var c in table.Columns)
            {
              if (c.Type is not (SqlType.Text or SqlType.Blob) || table.LayoutPositionOfOrdinal[c.Ordinal] < 0
                  || !passing.Contains(c.Ordinal) || read.Contains(c.Ordinal))
                continue;
              columns[c.Ordinal] = true;
              any = true;
            }
            // A scan the query reads more than once, through a subquery, keeps its first choice.
            if (any && !referenceScans.ContainsKey(scan))
              referenceScans[scan] = new OutOfRowReferences(columns, readOnlyOnly: true);
            return;
          }
        default:
          return;
      }
    }
  }

  static IndexDef[] IntegerIndexes(TableDef table, int ordinal)
  {
    if (!table.IsRowidTable || (uint)ordinal >= (uint)table.Columns.Length || ordinal == table.RowidColumn ||
        table.Columns[ordinal] is not { Type: SqlType.Integer, IsPrimaryKey: false } ||
        table.ForeignKeys.Count != 0 || Array.Exists(table.Columns, static c => c.Generated != null))
      return null;
    List<IndexDef> affected = null;
    foreach (var index in table.Indexes)
    {
      if (index.HasExpressions || index.Where != null || index.Include.Length != 0)
        return null;
      foreach (var c in index.Columns)
        if (c.Ordinal == ordinal)
        {
          if (index.Unique || index.Columns.Length != 1)
            return null;
          (affected ??= []).Add(index);
        }
    }
    return affected?.ToArray() ?? [];
  }

  UpdatePlan BuildUpdate(BoundUpdate u)
  {
    var table = u.Table;
    var required = WriteColumns(table);
    var setVirtuals = RequireWriteSource(u.Source, table, required, u);
    // A view's rows are not stored: the scan under its query keeps no row references.
    var scan = u.Table.View == null ? FindScan(u.Source) : null;
    if (scan != null)
      rowRefScans.Add(scan);
    // Halloween protection: when the scan's key columns change, collect the rows first.
    var updated = u.Sets.Select(s => s.Ordinal).ToHashSet();
    var keyOrdinals = new HashSet<int>(table.Key.Select(k => k.Ordinal));
    if (table.IsRowidTable)
      keyOrdinals.Add(table.Columns.Length);
    foreach (var index in table.Indexes)
    {
      foreach (var c in index.Columns)
        keyOrdinals.Add(c.Ordinal);
      // Entering a partial unique index or changing a virtual key computed only
      // for members can displace a later target or insert rows through a cascade.
      if (index.Where != null && index.Unique && u.Action == ConflictAction.Replace)
        keyOrdinals.UnionWith(index.Partial.Inputs);
      // An expression column's key changes with the columns it reads.
      if (index.HasExpressions)
      {
        foreach (var e in index.KeyExpressions.Bound)
        {
          if (e != null)
            BoundExprs.Columns(e, keyOrdinals);
        }
      }
    }
    // FROM and subquery assignments need the original statement snapshot.
    var snapshotSets = u.HasFrom || u.Sets.Any(s => HasSubquery(s.Value));
    var (checks, names) = CompileChecks(table, required);
    var generated = CompileGenerated(table, updated, required);
    var materialize = updated.Overlaps(keyOrdinals) || snapshotSets || HasSubquery(u.Source);
    // Collected rows meet the writes of the rows before them, which may move chunks: they read every value.
    if (scan != null && !materialize)
      LeaveUnreadValues(scan, table, u.Source, u.Sets.Select(s => s.Value), u.Returning, TriggerEvent.Update);
    // LIMIT counts distinct targets, not source matches. A top-N sort
    // below this step could fill the entire limit with a single target.
    var limit = u.HasFrom ? u.Source as LogicalLimit : null;
    var source = BuildOperator(limit?.Input ?? u.Source);
    if (u.HasFrom)
      source = new UpdateTargetsOp(source, table);
    if (limit != null)
      source = new LimitOp(source, limit.Limit == null ? null : Compile(limit.Limit),
          limit.Offset == null ? null : Compile(limit.Offset));
    var sets = u.Sets.Select(s => (s.Ordinal, Value: Compile(s.Value))).ToArray();
    return new UpdatePlan
    {
      Bound = u,
      Table = table,
      Source = source,
      Assignments = u.Assignments,
      Sets = sets,
      IntegerIndexes = source is PointGetOp { PrimaryWriteTarget: true } && u.Returning == null &&
          checks.Length == 0 && sets is [(_, VParameter or VConstant)]
          ? IntegerIndexes(table, sets[0].Ordinal) : null,
      Action = u.Action,
      ReplaceDefaults = CompileReplaceDefaults(table, u.Action),
      Materialize = materialize,
      RefreshSets = !snapshotSets,
      SetVirtuals = setVirtuals,
      Checks = checks,
      CheckNames = names,
      Returning = BuildReturning(u.Returning, u.Table, required),
      Generated = generated,
    };
  }

  DeletePlan BuildDelete(BoundDelete d)
  {
    var required = WriteColumns(d.Table);
    RequireWriteSource(d.Source, d.Table, required);
    var scan = d.Table.View == null ? FindScan(d.Source) : null;
    if (scan != null)
    {
      rowRefScans.Add(scan);
      LeaveUnreadValues(scan, d.Table, d.Source, [], d.Returning, TriggerEvent.Delete);
    }
    return new DeletePlan
    {
      Bound = d,
      Table = d.Table,
      Source = BuildOperator(d.Source),
      Returning = BuildReturning(d.Returning, d.Table, required),
    };
  }
}
