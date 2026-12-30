using System.Globalization;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Types;
using SortKey = ZoneTree.Sql.Planning.SortKey;

namespace ZoneTree.Sql.Binding;

// Most plans depend only on a binding's type. When a REAL comparison
// adapts an INTEGER parameter, also remember whether it would round.
internal struct ParameterHint(SqlType type, long integer = 0)
{
  public readonly SqlType Type = type;
  readonly bool rounds = type == SqlType.Integer && Comparison.IntegerReal(integer, integer) != 0;
  bool comparedToReal;

  public bool KeepInteger()
  {
    comparedToReal = true;
    return rounds;
  }

  public readonly bool Matches(SqlType type, in SqlValue value) =>
      Type == type && (!comparedToReal || rounds == (Comparison.IntegerReal(value.Int64, value.Int64) != 0));
}

internal abstract class BoundStatement
{
  /// <summary>The type each parameter slot is converted to before execution; Null keeps the value's type.</summary>
  public SqlType[] ParameterTypes { get; set; } = [];

  /// <summary>The tables and views the statement uses, for schema-change checks.</summary>
  public List<RelationDef> Relations { get; set; } = [];
}

internal sealed class BoundQuery : BoundStatement
{
  public LogicalNode Plan { get; set; }

  public List<OutputColumn> Columns { get; set; }
}

internal sealed class BoundReturning
{
  public bool ReadsTarget { get; set; }

  /// <summary>Expressions over the table row: column ordinals, then the rowid.</summary>
  public List<BoundExpr> Expressions { get; set; }

  public List<OutputColumn> Columns { get; set; }
}

internal sealed class BoundInsert : BoundStatement
{
  public TableDef Table { get; set; }

  /// <summary>The ordinals the source columns go to.</summary>
  public int[] TargetOrdinals { get; set; }

  public LogicalNode Source { get; set; }

  public ConflictAction Action { get; set; }

  /// <summary>Per ordinal: the default for a column the source does not provide, or null for NULL.</summary>
  public BoundExpr[] Defaults { get; set; }

  public BoundReturning Returning { get; set; }

  public BoundUpsert[] Upserts { get; set; }
}

internal sealed class BoundUpsert
{
  /// <summary>The unique index the conflict target names, or null for any.</summary>
  public IndexDef TargetIndex { get; set; }

  /// <summary>True when the target is the primary key.</summary>
  public bool TargetIsPrimaryKey { get; set; }

  public bool DoNothing { get; set; }

  /// <summary>SET expressions over the existing row, then the excluded row (ordinals offset by the column count + 1).</summary>
  public List<(int Ordinal, BoundExpr Value)> Sets { get; set; }
  public List<SetClause> Assignments { get; set; }

  public BoundExpr Where { get; set; }
}

internal sealed class BoundUpdate : BoundStatement
{
  public TableDef Table { get; set; }

  /// <summary>Produces the rows to update: table columns by ordinal, then the rowid.</summary>
  public LogicalNode Source { get; set; }

  public List<(int Ordinal, BoundExpr Value)> Sets { get; set; }
  public List<SetClause> Assignments { get; set; }

  public ConflictAction Action { get; set; }

  public BoundReturning Returning { get; set; }

  /// <summary>UPDATE ... FROM: the source holds joined rows; update each target row once.</summary>
  public bool HasFrom { get; set; }
}

internal sealed class BoundDelete : BoundStatement
{
  public TableDef Table { get; set; }

  public LogicalNode Source { get; set; }

  public BoundReturning Returning { get; set; }
}

/// <summary>
/// Resolves names and types: syntax tree to logical plan.
/// </summary>
internal sealed class Binder
{
  CatalogSnapshot catalog;

  readonly string sql;

  readonly ParameterHint[] parameterHints;

  readonly bool caseSensitiveLike;

  readonly FunctionRegistry rowFunctions;
  readonly bool indexKey;

  /// <summary>
  /// By parameter slot: the type the parameter has so far in this binding, the last a context gave it, or its
  /// value's that a result column took before any context gave it one; NULL while it has none.
  /// </summary>
  SqlType[] parameterTypes = new SqlType[8];

  /// <summary>By parameter slot: the type the first context gave the parameter in this binding, or NULL.</summary>
  SqlType[] contextTypes = new SqlType[8];

  int parameterCount;

  /// <summary>
  /// By parameter slot: the type a binding again fixed for a parameter whose occurrences took different
  /// types (<see cref="Bind"/>), or NULL; null while none is fixed.
  /// </summary>
  SqlType[] fixedTypes;

  /// <summary>The parameters whose contexts gave them different types in this binding, or null.</summary>
  List<int> conflicts;

  /// <summary>
  /// The parameters with an occurrence that took another type than a context gave them in this binding, or
  /// null: the statement binds again with their types fixed (<see cref="FixTypes"/>).
  /// </summary>
  List<int> retyped;

  /// <summary>
  /// The occurrences that took their value's type (<see cref="Settle"/>) and that no context typed since: each
  /// gives its parameter that type when the binding ends (<see cref="EndOccurrences"/>). Null when there are none.
  /// </summary>
  List<BoundParameter> valueTyped;

  internal readonly HashSet<RelationDef> Relations = [];
  TableDef returningTarget;
  int returningTargetReads;

  // Nested plans bypass the outer statement's schema check. A newer index
  // can appear empty when read through the enclosing transaction's snapshot.
  public void RequireVisibleRelations(Transactions.Transaction tx)
  {
    foreach (var relation in Relations)
    {
      relation.RequireVisible(tx.SnapshotTimestamp);
      if (relation is ViewDef view)
        tx.TrackSerializableRead(view);
    }
  }

  sealed class CteScope(WithClause with, Scope outer)
      : Dictionary<string, (CommonTableExpression Source, CteDefinition Definition)>(with.Tables.Count, StringComparer.OrdinalIgnoreCase)
  {
    public readonly Scope Outer = outer;
    public readonly bool Recursive = with.Recursive;
    public CteDefinition Binding;
  }

  readonly List<CteScope> cteScopes = [];
  Dictionary<CteDefinition, Scope> correlatedCtes;

  /// <summary>
  /// By recursive CTE: the types of its columns over both its parts, where an earlier binding found them wider
  /// than its initial part's (<see cref="BindCte"/>); null while there are none.
  /// </summary>
  Dictionary<CommonTableExpression, SqlType[]> recursiveTypes;

  /// <summary>Set when this binding widened a recursive CTE's types: the statement binds again with them.</summary>
  bool recursiveTypesWidened;

  bool deferFolding;

  /// <summary>How deeply the binding nests: expressions, queries, compound terms, joins and views (<see cref="Enter"/>).</summary>
  int depth;

  /// <summary>The deepest <see cref="depth"/> reached, the depth of the CTEs read there included (<see cref="BindCte"/>).</summary>
  int deepest;

  /// <summary>
  /// The levels a query or a join counts toward <see cref="SqlDepth.Max"/>, which an expression counts one of:
  /// binding one takes about twice the stack.
  /// </summary>
  const int QueryLevels = 2;

  /// <summary>
  /// Enters a nested part of the statement. Past <see cref="SqlDepth.Max"/> levels, or with the thread's stack low,
  /// the statement is too deep to bind; the caller leaves by taking the levels off <see cref="depth"/>.
  /// </summary>
  void Enter(int levels = 1)
  {
    depth += levels;
    if (depth > SqlDepth.Max)
      throw SqlDepth.TooDeep();
    SqlDepth.EnsureStack();
    if (depth > deepest)
      deepest = depth;
  }

  /// <summary>The scope enclosing every statement: the OLD and NEW rows of a trigger, or null.</summary>
  TriggerScope rootScope;

  sealed class TriggerScope(HashSet<int> virtualReads) : Scope(null)
  {
    public readonly HashSet<int> VirtualReads = virtualReads;
  }

  /// <summary>Binds a trigger body: OLD.* and NEW.* name the row that fired it.</summary>
  public void UseTriggerScope(TableDef table, TriggerEvent ev, HashSet<int> virtualReads = null)
  {
    rootScope = new TriggerScope(virtualReads);
    if (ev != TriggerEvent.Insert)
      AddTableToScope(rootScope, table, "old", 0);
    // The trigger frame reserves the OLD slots even for INSERT.
    if (ev != TriggerEvent.Delete)
      AddTableToScope(rootScope, table, "new", table.Columns.Length + (table.IsRowidTable ? 1 : 0));
    foreach (var column in rootScope.Columns)
      column.QualifiedOnly = true;
  }

  public Binder(CatalogSnapshot catalog, string sql, ParameterHint[] parameterHints, bool caseSensitiveLike)
  {
    this.catalog = catalog;
    this.sql = sql;
    this.parameterHints = parameterHints ?? [];
    this.caseSensitiveLike = caseSensitiveLike;
  }

  // Row expressions need no schema lookup. An index key binds built-ins
  // only, but the virtual columns it reads use the database's functions.
  internal Binder(FunctionRegistry functions, bool indexKey = false) : this(null, null, null, false)
  {
    rowFunctions = functions;
    this.indexKey = indexKey;
  }

  /// <summary>
  /// Binds a statement. A parameter has one type in it, which its value is converted to before execution. Each
  /// occurrence binds as it would alone: its context types it, or its value does (<see cref="Settle"/>). When the
  /// occurrences took different types, the statement binds again with the parameter's type fixed
  /// (<see cref="FixTypes"/>), and an occurrence that needs another type converts the value. Each binding again
  /// fixes another parameter, and a fixed one keeps its type, so it ends. It also binds again when a recursive
  /// CTE's columns took wider types (<see cref="BindCte"/>), which happens a bounded number of times as well.
  /// </summary>
  public BoundStatement Bind(Statement statement)
  {
    while (true)
    {
      // WITH on a write scopes its sources, predicates, assignments and RETURNING.
      // The target itself always resolves to a writable schema object.
      var with = statement switch
      {
        InsertStatement insert => insert.With,
        UpdateStatement update => update.With,
        DeleteStatement delete => delete.With,
        _ => null,
      };
      if (with != null)
        PushCtes(with, rootScope);
      BoundStatement result = statement switch
      {
        SelectStatement s => BindSelect(s.Query),
        InsertStatement i => BindInsert(i),
        UpdateStatement u => BindUpdate(u),
        DeleteStatement d => BindDelete(d),
        _ => throw ZoneTreeSqlException.Error($"cannot bind {statement.GetType().Name}"),
      };
      if (with != null)
        cteScopes.RemoveAt(cteScopes.Count - 1);
      EndOccurrences();
      if (retyped != null || recursiveTypesWidened)
      {
        recursiveTypesWidened = false;
        FixTypes();
        continue;
      }
      result.ParameterTypes = parameterTypes[..parameterCount];
      result.Relations = [.. Relations];
      return result;
    }
  }

  /// <summary>Binds an expression with no columns in scope: DEFAULT, LIMIT, PRAGMA values.</summary>
  public BoundExpr BindStandalone(Expr expr, SqlType target = SqlType.Null)
  {
    var e = BindExpr(expr, new Scope(null), ExprMode.Plain);
    return target == SqlType.Null ? e : Coerce(e, target);
  }

  /// <summary>Binds an expression whose names resolve to the root scope: a trigger's WHEN.</summary>
  public BoundExpr BindStandaloneOuter(Expr expr) => ToCondition(BindExpr(expr, new Scope(rootScope), ExprMode.Plain));

  /// <summary>Binds a row-local expression for an index, constraint or generated column.</summary>
  public BoundExpr BindOverTable(Expr expr, TableDef table, string alias = null, bool generated = false)
  {
    var scope = new Scope(null);
    AddTableToScope(scope, table, alias, 0, generated);
    return BindExpr(expr, scope, ExprMode.Plain);
  }

  public BoundExpr BindCheck(Expr expression, TableDef table) => ToCondition(BindOverTable(expression, table));

  public BoundExpr BindPartialIndex(IndexDef index)
  {
    var predicate = ToCondition(BindOverTable(index.Where, index.Table));
    if (BoundExprs.Any(predicate, static x => x is BoundFunction { Function.Deterministic: false }))
      throw ZoneTreeSqlException.Error("non-deterministic functions prohibited in partial index predicates");
    return predicate;
  }

  public SqlType[] ParameterTypesSoFar => parameterTypes[..parameterCount];

  /// <summary>True when the statement has a LIKE, whose case rule came from PRAGMA case_sensitive_like.</summary>
  public bool ReadsCaseSensitiveLike { get; private set; }

  /// <summary>
  /// The catalog sqlite_schema lists: an explicit transaction's own (ZoneTreeSqlSession.SchemaCatalog). Null
  /// lists the catalog the statement binds against.
  /// </summary>
  public CatalogSnapshot SchemaCatalog { get; init; }

  /// <summary>True when the statement lists the schema, so its plan holds the catalog it listed.</summary>
  public bool ReadsSchema { get; private set; }

  readonly HashSet<int> hinted = [];

  /// <summary>The parameters whose type came from their first value rather than from their context.</summary>
  public int[] HintedParameters => hinted.Count == 0 ? null : [.. hinted];

  // ───────────────────────────── Scopes ─────────────────────────────

  class ScopeColumn
  {
    public string Table;
    /// <summary>The table a FROM item reads, for a column of one: what a grouped primary key belongs to.</summary>
    public TableDef Owner;
    public string Name;
    public int Index;
    public SqlType Type;
    public ColumnDef Source;
    public Collation Collation;
    public bool Hidden;
    public bool QualifiedOnly;
    public bool RenameQualifier;
    // Derived rows without a schema object (for example a CTE) have no schema qualifier.
    public bool? Temporary;
    /// <summary>Hidden from * because a USING/NATURAL join merged it with a left column.</summary>
    public bool MergedAway;
    /// <summary>Value of an unqualified USING key. Qualified references still read this table's slot.</summary>
    public BoundExpr Merged;
    /// <summary>A column of a derived table or view, not of a table itself.</summary>
    public bool Derived;

    // Hidden rowid aliases share a slot but use the INTEGER PRIMARY KEY's
    // declared label, or rowid when the key is implicit.
    public string Label => Hidden ? Source?.Name ?? "rowid" : Name;

    public BoundExpr Read(bool qualified)
    {
      if (!qualified && Merged != null)
        return Merged;
      return new BoundColumn { Index = Index, Type = Type, Name = Label, Source = Hidden ? null : Source, Collation = Collation };
    }
  }

  sealed class VirtualScopeColumn : ScopeColumn
  {
    public VirtualScopeColumn(TableDef owner) => Owner = owner;
  }

  class Scope(Scope parent)
  {
    public readonly Scope Parent = parent;
    public readonly List<ScopeColumn> Columns = [];
    public readonly List<(string Alias, int Start, int Count)> Tables = [];
    /// <summary>How many names of nested queries resolved to this scope.</summary>
    public int OuterHits;
    /// <summary>Set when this scope's query read a column of an enclosing scope.</summary>
    public bool ReadsOuter;
    public bool CanAggregate;
    public List<SelectItem> ResultAliases;
    public List<(BoundAggregate Aggregate, BoundOuterColumn Reference)> OuterAggregates;
  }

  sealed class ReturningScope() : Scope(null);

  enum ExprMode
  {
    Plain,
    AllowAggregates,
    AllowAggregatesAndWindows,
  }

  void AddTableToScope(Scope scope, TableDef table, string alias, int offset, bool generated = false)
  {
    var start = scope.Columns.Count;
    var unaliased = alias == null;
    alias ??= table.Name;
    foreach (var c in table.Columns)
    {
      // Dependencies inside generated columns are scheduled by BindGenerated.
      ScopeColumn slot = c.IsVirtual && !generated ? new VirtualScopeColumn(table) : new ScopeColumn();
      slot.Table = alias;
      slot.Temporary = table.Temporary;
      slot.Name = c.Name;
      slot.Index = offset + c.Ordinal;
      slot.Type = c.Type;
      slot.Source = c;
      slot.Owner = table;
      slot.Collation = c.Collation;
      scope.Columns.Add(slot);
    }
    if (table.IsRowidTable)
    {
      var rowidIndex = offset + table.Columns.Length;
      foreach (var name in new[] { "rowid", "oid", "_rowid_" })
      {
        if (table.FindColumn(name) != null)
          continue;
        scope.Columns.Add(new ScopeColumn
        {
          Table = alias, Owner = table, Temporary = table.Temporary, Name = name, Index = rowidIndex, Type = SqlType.Integer, Hidden = true,
          Source = table.RowidColumn >= 0 ? table.Columns[table.RowidColumn] : null,
        });
      }
    }
    if (Renaming?.Target == table && unaliased && currentView == null)
      for (var i = start; i < scope.Columns.Count; ++i)
        scope.Columns[i].RenameQualifier = true;
    scope.Tables.Add((alias, start, scope.Columns.Count - start));
  }

  static ScopeColumn FindLocalColumn(Scope scope, string table, string name, bool? temporary, out bool ambiguous)
  {
    ambiguous = false;
    ScopeColumn found = null;
    foreach (var c in scope.Columns)
    {
      if (!string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
        continue;
      if (table == null ? c.QualifiedOnly : !string.Equals(c.Table, table, StringComparison.OrdinalIgnoreCase))
        continue;
      if (temporary.HasValue && c.Temporary != temporary)
        continue;
      if (found != null && found.Index != c.Index)
      {
        if (table == null && (c.MergedAway || found.MergedAway))
        {
          if (found.MergedAway)
            found = c;
          continue;
        }
        ambiguous = true;
        return null;
      }
      found ??= c;
    }
    return found;
  }

  // Keep the generated expression inside the branch. Reading its normal scan
  // slot would evaluate it even on rows excluded by CASE or COALESCE.
  BoundExpr ConditionalVirtual(VirtualScopeColumn slot, int depth)
  {
    var table = slot.Owner;
    var offset = slot.Index - slot.Source.Ordinal;
    var needed = new bool[table.ColumnCount + (table.IsRowidTable ? 1 : 0)];
    needed[slot.Source.Ordinal] = true;
    var definitions = Planner.BindGenerated(catalog?.Functions ?? rowFunctions, table, required: needed, reading: true);
    foreach (var (ordinal, _) in definitions)
      needed[ordinal] = false;
    var ordinals = Enumerable.Range(0, needed.Length).Where(i => needed[i]).ToArray();
    // Outer joins and empty aggregates can supply a missing row. Its virtual
    // values must also be NULL, even if the expression is a constant.
    var key = table.IsRowidTable && table.RowidColumn < 0 ? table.ColumnCount : table.Key[0].Ordinal;
    return new BoundVirtual
    {
      Table = table, Definitions = definitions, Ordinals = ordinals, Inputs = ordinals.Select(Input).ToList(),
      Key = Input(key), Type = slot.Type, Collation = slot.Collation,
    };

    BoundExpr Input(int ordinal)
    {
      var source = ordinal < table.ColumnCount ? table.Columns[ordinal] : null;
      var type = source?.Type ?? SqlType.Integer;
      var name = source?.Name ?? "rowid";
      var collation = source?.Collation ?? Collation.Binary;
      return depth > 0
          ? new BoundOuterColumn { Depth = depth, Index = offset + ordinal, Type = type, Name = name, Collation = collation }
          : new BoundColumn { Index = offset + ordinal, Type = type, Name = name, Collation = collation, Source = source };
    }
  }

  BoundExpr ResolveColumn(Scope scope, string table, string name, bool? temporary = null, int depth = 0)
  {
    SqlDepth.EnsureStack();
    var found = FindLocalColumn(scope, table, name, temporary, out var ambiguous);
    // RETURNING exposes just the target. Its alias and declared name both
    // qualify the same row, as for alias.* and table.*. Inner scopes win first.
    if (found == null && table != null && scope is ReturningScope &&
        table.Equals(returningTarget.Name, StringComparison.OrdinalIgnoreCase))
    {
      found = FindLocalColumn(scope, null, name, temporary, out ambiguous);
      if (found != null && Renaming?.Target == returningTarget && currentView == null && resolving != null)
        Renaming.Nodes.Add(resolving);
    }
    if (ambiguous)
      throw ZoneTreeSqlException.Error($"ambiguous column name: {(table == null ? name : table + "." + name)}");
    if (found != null)
    {
      if (OnColumn != null && resolving != null && found.Source != null && !found.Hidden && !found.Derived && currentView == null)
        OnColumn(resolving, found.Source);
      if (found.RenameQualifier && resolving?.Table != null)
        Renaming.Nodes.Add(resolving);
      if (depth > 0)
        ++scope.OuterHits;
      if (deferFolding && found is VirtualScopeColumn slot && (table != null || found.Merged == null))
        return ConditionalVirtual(slot, depth);
      if (depth > 0)
      {
        if (scope == rootScope && found.Source?.IsVirtual == true)
          rootScope.VirtualReads?.Add(found.Index);
        if (table == null && found.Merged != null)
          return BoundExprs.MapColumns(found.Merged, c => new BoundOuterColumn
          {
            Depth = depth, Index = c.Index, Type = c.Type, Name = c.Name, Collation = c.Collation,
          });
        return new BoundOuterColumn { Depth = depth, Index = found.Index, Type = found.Type, Name = found.Label, Collation = found.Collation };
      }
      return found.Read(table != null);
    }
    if (scope.Parent != null)
    {
      var outer = ResolveColumn(scope.Parent, table, name, temporary, depth + 1);
      if (outer != null)
        MarkReadsOuter(scope, depth);
      return outer;
    }
    return null;
  }

  static void MarkReadsOuter(Scope scope, int depth)
  {
    scope.ReadsOuter = true;
  }

  /// <summary>
  /// Called for each column reference that resolves to a column of a table, directly or
  /// through derived tables and views: ALTER TABLE RENAME COLUMN finds references with it.
  /// </summary>
  public Action<ColumnExpr, ColumnDef> OnColumn { get; init; }

  // ALTER TABLE collects references at their point of resolution. An alias
  // with the same spelling in another query block is a different name.
  internal sealed class TableReferences(TableDef target)
  {
    public readonly TableDef Target = target;
    public readonly HashSet<SqlNode> Nodes = [];
  }

  internal TableReferences Renaming { get; init; }

  public Action<ObjectName, TableDef, string> OnTable { get; init; }

  void RecordTable(ObjectName name, TableDef table, string alias)
  {
    if (currentView != null)
      return;
    OnTable?.Invoke(name, table, alias);
    if (Renaming?.Target == table)
      Renaming.Nodes.Add(name);
  }

  /// <summary>The reference being resolved, for OnColumn.</summary>
  ColumnExpr resolving;

  /// <summary>The stored query that owns the current name scope and syntax spans.</summary>
  ViewDef currentView;

  BoundExpr Resolve(Scope scope, ColumnExpr c, ExprMode mode)
  {
    resolving = c;
    BoundExpr r;
    try
    {
      r = ResolveColumn(scope, c.Table, c.Column, c.Schema == null ? null : CatalogSnapshot.IsTemporarySchema(c.Schema));
    }
    finally
    {
      resolving = null;
    }
    if (r != null)
      return r;
    if (c.Table == null && scope.ResultAliases != null)
    {
      foreach (var item in scope.ResultAliases)
      {
        if (!item.Aliased || !string.Equals(item.Name, c.Column, StringComparison.OrdinalIgnoreCase))
          continue;
        if (mode == ExprMode.Plain && HasAggregate(item.Expr))
          throw ZoneTreeSqlException.Error($"misuse of aliased aggregate {c.Column}");
        if (mode != ExprMode.AllowAggregatesAndWindows && HasWindow(item.Expr))
          throw ZoneTreeSqlException.Error($"misuse of aliased window function {c.Column}");
        return item.Expr;
      }
    }
    if (c.Table == null && c.Column.Equals("true", StringComparison.OrdinalIgnoreCase))
      return BoundExprs.Constant(SqlValue.Boolean(true));
    if (c.Table == null && c.Column.Equals("false", StringComparison.OrdinalIgnoreCase))
      return BoundExprs.Constant(SqlValue.Boolean(false));
    throw ZoneTreeSqlException.Error($"no such column: {(c.Table == null ? c.Column : c.Table + "." + c.Column)}");
  }

  // ───────────────────────────── Queries ─────────────────────────────

  BoundQuery BindSelect(SelectQuery query)
  {
    var (plan, columns) = BindQuery(query, rootScope);
    return new BoundQuery { Plan = plan, Columns = columns };
  }

  (LogicalNode Plan, List<OutputColumn> Columns) BindQuery(SelectQuery query, Scope outer)
  {
    Enter(QueryLevels);
    if (query.With != null)
      PushCtes(query.With, outer);
    try
    {
      LogicalNode plan;
      if (query.Body is SelectCore core)
        plan = BindSelectCore(core, outer, query.OrderBy);
      else
      {
        var order = query.OrderBy is { Count: > 0 } ? new CompoundOrder(query.OrderBy) : null;
        plan = BindBody(query.Body, outer, order);
        if (order != null)
          plan = BindCompoundOrderBy(plan, order);
      }
      plan = BindLimit(plan, query.Limit, query.Offset);
      return (plan, plan.Columns);
    }
    finally
    {
      depth -= QueryLevels;
      if (query.With != null)
        cteScopes.RemoveAt(cteScopes.Count - 1);
    }
  }

  void PushCtes(WithClause with, Scope outer)
  {
    // A name shadows schema objects throughout its WITH, including in earlier definitions.
    var scope = new CteScope(with, outer);
    cteScopes.Add(scope);
    foreach (var cte in with.Tables)
      if (!scope.TryAdd(cte.Name, (cte, null)))
        throw ZoneTreeSqlException.Error($"duplicate WITH table name: {cte.Name}");
    foreach (var cte in with.Tables)
      if (scope[cte.Name].Definition == null)
        BindCte(cte, scope);
  }

  CteDefinition BindCte(CommonTableExpression cte, CteScope scope)
  {
    var outer = scope.Outer;
    var previous = scope.Binding;
    var definition = scope.Binding = new CteDefinition { Name = cte.Name, Materialized = cte.Materialized == true };
    scope[cte.Name] = (cte, definition);
    // How deeply the CTE's binding nested, the CTEs it reads included: a query that reads it nests as deeply.
    var outerDeepest = deepest;
    deepest = depth;
    var before = OuterHits(outer);
    var reads = returningTargetReads;
    BindCteQuery(cte, definition, scope.Recursive, outer);
    // Attribute target reads to the CTE's consumers, including nested subqueries.
    // An unused definition must not force its enclosing query to run for every write.
    definition.ReadsReturningTarget = returningTargetReads != reads;
    returningTargetReads = reads;
    scope.Binding = previous;
    if (OuterHits(outer) != before)
      (correlatedCtes ??= [])[definition] = outer;
    definition.Depth = deepest - depth;
    deepest = Math.Max(outerDeepest, deepest);
    return definition;
  }

  void BindCteQuery(CommonTableExpression cte, CteDefinition definition, bool recursiveAllowed, Scope outer)
  {
    var isRecursive = recursiveAllowed && cte.Query.Body is CompoundBody compound &&
        compound.Operator is CompoundOperator.Union or CompoundOperator.UnionAll &&
        ReferencesName(compound.Right, cte.Name);
    if (isRecursive)
    {
      // The columns have the common type of both parts, as UNION ALL types its columns. The recursive part's
      // types depend on the columns' own, so they start as the initial part's: when the recursive part widens
      // them, the statement binds again with the wider types. A type only widens, so that ends.
      var compoundBody = (CompoundBody)cte.Query.Body;
      var initial = BindBody(compoundBody.Left, outer);
      var typed = RenameColumns(initial.Columns, cte.Columns, cte.Name);
      if (recursiveTypes != null && recursiveTypes.TryGetValue(cte, out var wider))
        typed = typed.Select((c, i) => c with { Type = wider[i] }).ToList();
      definition.Columns = typed;
      definition.Initial = CastColumns(initial, typed);
      definition.Recursive = true;
      var recursive = BindBody(compoundBody.Right, outer);
      if (recursive.Columns.Count != definition.Columns.Count)
        throw ZoneTreeSqlException.Error($"SELECTs to the left and right of UNION do not have the same number of result columns");
      if (compoundBody.Operator == CompoundOperator.Union)
        definition.RecursiveCollations = CompoundCollations(initial, recursive, compare: true);
      for (var i = 0; i < typed.Count; ++i)
      {
        var type = typed[i].Type;
        var common = Functions.CommonType([type, recursive.Columns[i].Type]);
        if (common == SqlType.Null || common == type)
          continue;
        recursiveTypes ??= [];
        if (!recursiveTypes.TryGetValue(cte, out wider))
          recursiveTypes[cte] = wider = typed.Select(c => c.Type).ToArray();
        wider[i] = common;
        recursiveTypesWidened = true;
      }
      definition.Plan = CastColumns(recursive, typed);
      // SQLite's ORDER BY picks the queued row the recursion takes next, one row at a time; the recursion here
      // takes each step's rows at once, so it refuses one rather than give another order.
      if (cte.Query.OrderBy != null)
        throw ZoneTreeSqlException.Error($"ORDER BY in the recursive CTE {cte.Name} is not supported");
      // LIMIT bounds the rows the CTE produces, which stops the recursion; OFFSET skips rows that still recur.
      if (cte.Query.Limit != null)
        definition.RecursiveLimit = Coerce(BindExpr(cte.Query.Limit, new Scope(null), ExprMode.Plain), SqlType.Integer);
      if (cte.Query.Offset != null)
        definition.RecursiveOffset = Coerce(BindExpr(cte.Query.Offset, new Scope(null), ExprMode.Plain), SqlType.Integer);
      return;
    }
    var (plan, columns) = BindQuery(cte.Query, outer);
    definition.Columns = RenameColumns(columns, cte.Columns, cte.Name);
    definition.Plan = plan;
    // Expose the same slots as a derived table. Keep the reference until all
    // readers are known, so a shared definition still executes only once.
    if (!definition.Materialized && plan is LogicalProject project && ForwardedScan(project) is { } scan &&
        (project.Input is not LogicalFilter filter || !BoundExprs.Any(filter.Predicate, static e =>
            e is BoundOuterColumn or BoundSubquery or BoundFunction { Function.Deterministic: false } or
                BoundFunction { Function.Registered: true })))
    {
      definition.Forwarded = (scan, project.Expressions);
      definition.Plan = project.Input;
    }
  }

  static List<OutputColumn> RenameColumns(List<OutputColumn> columns, List<string> names, string table)
  {
    var visible = columns.Where(c => !c.Hidden).ToList();
    if (names != null && names.Count != visible.Count)
      throw ZoneTreeSqlException.Error($"table {table} has {visible.Count} values for {names.Count} columns");
    for (var i = 0; i < visible.Count; ++i)
      visible[i] = visible[i] with { Name = names?[i] ?? visible[i].Name, Table = table };
    return OutputColumn.UniqueNames(visible);
  }

  static bool ReferencesName(QueryBody body, string name)
  {
    SqlDepth.EnsureStack();
    switch (body)
    {
      case SelectCore core:
        return core.From != null && SourceReferences(core.From, name);
      case CompoundBody c:
        return ReferencesName(c.Left, name) || ReferencesName(c.Right, name);
      default:
        return false;
    }
  }

  static bool SourceReferences(TableSource source, string name)
  {
    SqlDepth.EnsureStack();
    return source switch
    {
      TableReference t => t.Name.Schema == null && string.Equals(t.Name.Name, name, StringComparison.OrdinalIgnoreCase),
      JoinSource j => SourceReferences(j.Left, name) || SourceReferences(j.Right, name),
      SubqueryReference s => ReferencesName(s.Query.Body, name),
      _ => false,
    };
  }

  CteDefinition FindCte(string name)
  {
    for (var i = cteScopes.Count - 1; i >= 0; --i)
    {
      var scope = cteScopes[i];
      if (!scope.TryGetValue(name, out var entry))
        continue;
      if (entry.Definition is { } cte)
      {
        if (cte.Plan == null && !(cte.Recursive && cte == scope.Binding))
          throw ZoneTreeSqlException.Error($"circular reference: {name}");
        return cte;
      }
      // Bind a forward reference in its declaring scope, outside any nested WITH at the use site.
      if (i == cteScopes.Count - 1)
        return BindCte(entry.Source, scope);
      var nested = cteScopes.GetRange(i + 1, cteScopes.Count - i - 1);
      cteScopes.RemoveRange(i + 1, nested.Count);
      try
      {
        return BindCte(entry.Source, scope);
      }
      finally
      {
        cteScopes.AddRange(nested);
      }
    }
    return null;
  }

  LogicalNode BindBody(QueryBody body, Scope outer, CompoundOrder order = null)
  {
    switch (body)
    {
      case SelectCore core:
        return BindSelectCore(core, outer, null, order);
      case ValuesBody values:
        return BindValues(values.Rows, outer, null);
      case CompoundBody compound:
        {
          // Each term nests the terms before it one level deeper.
          Enter();
          var left = BindBody(compound.Left, outer, order);
          var right = BindBody(compound.Right, outer, order);
          --depth;
          if (left.Columns.Count != right.Columns.Count)
            throw ZoneTreeSqlException.Error($"SELECTs to the left and right of {OperatorName(compound.Operator)} do not have the same number of result columns");
          var keyCollations = CompoundCollations(left, right, compound.Operator != CompoundOperator.UnionAll);
          // Unify the column types.
          var columns = new List<OutputColumn>();
          var leftExprs = new List<BoundExpr>();
          var rightExprs = new List<BoundExpr>();
          var needCast = false;
          for (var i = 0; i < left.Columns.Count; ++i)
          {
            var lt = left.Columns[i].Type;
            var rt = right.Columns[i].Type;
            // A parameter may have taken its value's type before another occurrence
            // supplied a context. Its provisional type will be replaced on rebind.
            var t = Functions.CommonType([lt, rt], provisional: retyped != null);
            needCast |= lt != t || rt != t;
            columns.Add(left.Columns[i] with
            {
              Type = t,
              KeyCollation = left.Columns[i].KeyCollation ?? right.Columns[i].KeyCollation,
            });
            leftExprs.Add(CastColumn(i, lt, t));
            rightExprs.Add(CastColumn(i, rt, t));
          }
          if (needCast)
          {
            left = new LogicalProject { Input = left, Expressions = leftExprs, Columns = columns };
            right = new LogicalProject { Input = right, Expressions = rightExprs, Columns = columns };
          }
          return new LogicalSetOperation
          {
            Left = left, Right = right, Operator = compound.Operator, Columns = columns,
            KeyCollations = keyCollations,
          };
        }
      default:
        throw ZoneTreeSqlException.Error("unsupported query body");
    }
  }

  // All terms of a compound SELECT compare each key with the first collation
  // supplied anywhere in the chain. A derived table still exposes the left
  // result's own collation. Share one array even across inserted type casts.
  static Collation[] CompoundCollations(LogicalNode left, LogicalNode right, bool compare)
  {
    var keys = (left as LogicalSetOperation)?.KeyCollations ?? new Collation[left.Columns.Count];
    // A trailing UNION ALL appends rows without comparing them. Its right
    // side can supply an ordering key but cannot change earlier set sizes.
    if (compare)
      for (var i = 0; i < keys.Length; ++i)
        keys[i] = left.Columns[i].KeyCollation ?? right.Columns[i].KeyCollation ?? Collation.Binary;
    return keys;
  }

  static Collation? CompoundKey(BoundExpr value) =>
      value.HasColumnCollation || value.ExplicitCollation || value.Collation != Collation.Binary
          ? value.Collation : null;

  /// <summary>A plan whose columns are cast to the types of others, as a set operation's sides are.</summary>
  static LogicalNode CastColumns(LogicalNode plan, List<OutputColumn> columns)
  {
    var cast = false;
    for (var i = 0; i < columns.Count; ++i)
      cast |= plan.Columns[i].Type != columns[i].Type;
    if (!cast)
      return plan;
    var expressions = new List<BoundExpr>(columns.Count);
    for (var i = 0; i < columns.Count; ++i)
      expressions.Add(CastColumn(i, plan.Columns[i].Type, columns[i].Type));
    return new LogicalProject { Input = plan, Expressions = expressions, Columns = plan.Columns.Select((c, i) => c with { Type = columns[i].Type }).ToList() };
  }

  static BoundExpr CastColumn(int index, SqlType from, SqlType to)
  {
    var column = new BoundColumn { Index = index, Type = from };
    if (from == to)
      return column;
    if (from == SqlType.Null)
      return BoundExprs.Constant(SqlValue.NullOf(to));
    return new BoundCast { Operand = column, Type = to };
  }

  static string OperatorName(CompoundOperator op) => op switch
  {
    CompoundOperator.Union => "UNION",
    CompoundOperator.UnionAll => "UNION ALL",
    CompoundOperator.Intersect => "INTERSECT",
    _ => "EXCEPT",
  };

  LogicalNode BindValues(List<List<Expr>> rows, Scope outer, SqlType[] targetTypes)
  {
    var width = rows[0].Count;
    var bound = new List<List<BoundExpr>>();
    var scope = new Scope(outer);
    foreach (var row in rows)
    {
      if (row.Count != width)
        throw ZoneTreeSqlException.Error("all VALUES must have the same number of terms");
      bound.Add(row.Select(e => BindExpr(e, scope, ExprMode.Plain)).ToList());
    }
    var columns = new List<OutputColumn>();
    for (var c = 0; c < width; ++c)
    {
      SqlType t;
      var results = false;
      if (targetTypes != null)
        t = targetTypes[c];
      else
      {
        t = Functions.CommonType(bound.Select(r => r[c].Type).ToArray());
        // A column of parameters and NULLs alone: the parameters take their values' types, as in a select list.
        if (t == SqlType.Null)
        {
          foreach (var r in bound)
            r[c] = SettleResult(r[c]);
          t = Functions.CommonType(bound.Select(r => r[c].Type).ToArray());
          results = true;
        }
      }
      foreach (var r in bound)
      {
        // A parameter of such a column that has the column's type keeps it, as a result column does.
        if (t != SqlType.Null && !(results && r[c].Type == t))
          r[c] = Coerce(r[c], t);
      }
      var first = bound[0][c];
      columns.Add(new OutputColumn("column" + (c + 1), t, Collation: first.Collation)
      {
        ExplicitCollation = first.ExplicitCollation,
        KeyCollation = CompoundKey(first),
      });
    }
    return new LogicalValues { Rows = bound, Columns = columns };
  }

  // Resolve each sort term in the first SELECT that can supply it. Only
  // result positions survive the individual FROM scopes and type casts.
  sealed class CompoundOrder(List<OrderingTerm> terms)
  {
    public readonly List<OrderingTerm> Terms = terms;
    public readonly int[] Positions = new int[terms.Count];
  }

  void MatchCompoundOrder(CompoundOrder order, Scope scope, List<SelectItem> items)
  {
    for (var k = 0; k < order.Terms.Count; ++k)
    {
      if (order.Positions[k] > 0)
        continue;
      var expr = order.Terms[k].Expression;
      if (expr is CollateExpr collate)
        expr = collate.Operand;
      if (TryOrdinal(expr, out _))
        continue;
      // A projected literal can have its SQL text as its output label.
      // Matching that label must not turn a literal sort key into a position.
      RejectConstantOrder(expr, k + 1, items.Count);
      if (expr is not ColumnExpr { Table: not null })
      {
        var name = expr is ColumnExpr c ? c.Column : Text(expr);
        for (var i = 0; i < items.Count; ++i)
          if ((expr is not ColumnExpr || items[i].Aliased) &&
              string.Equals(name, items[i].Name, StringComparison.OrdinalIgnoreCase))
          {
            order.Positions[k] = i + 1;
            break;
          }
      }
      if (order.Positions[k] > 0 || expr is not ColumnExpr column)
        continue;
      var source = FindLocalColumn(scope, column.Table, column.Column,
          column.Schema == null ? null : CatalogSnapshot.IsTemporarySchema(column.Schema), out var ambiguous);
      // A later SELECT may resolve an ambiguous name. Never fall back to
      // the first output label when two inputs could have supplied it.
      if (ambiguous)
        order.Positions[k] = -1;
      if (source == null)
        continue;
      var merged = column.Table == null ? source.Merged : null;
      for (var i = 0; i < items.Count; ++i)
        if (merged != null ? ExprEquals(merged, items[i].Expr)
            : items[i].Expr is BoundColumn projected && projected.Index == source.Index && projected.Collation == source.Collation)
        {
          order.Positions[k] = i + 1;
          break;
        }
    }
  }

  LogicalNode BindCompoundOrderBy(LogicalNode plan, CompoundOrder order)
  {
    var keys = new List<SortKey>(order.Terms.Count);
    for (var i = 0; i < order.Terms.Count; ++i)
    {
      var term = order.Terms[i];
      var index = order.Positions[i] - 1;
      if (order.Positions[i] == 0)
        index = ResolveOrderTermAgainstOutput(term.Expression, plan.Columns, i + 1);
      if (index < 0)
        throw ZoneTreeSqlException.Error($"{OrdinalWord(i + 1)} ORDER BY term does not match any column in the result set");
      var col = plan.Columns[index];
      var collation = col.KeyCollation ?? col.Collation;
      BoundExpr e = new BoundColumn { Index = index, Type = col.Type, Name = col.Name, Collation = collation };
      if (term.Expression is CollateExpr ce)
        e.Collation = ParseCollation(ce.Collation);
      keys.Add(new SortKey { Expression = e, Descending = term.Descending, Nulls = term.Nulls });
    }
    return new LogicalSort { Input = plan, Keys = keys, Columns = plan.Columns };
  }

  // SQLite recognizes a positional reference only for a 32-bit integer.
  // Larger literals are constant expressions and must never wrap into a slot.
  static bool TryOrdinal(Expr expr, out int position)
  {
    var negate = false;
    while (expr is UnaryExpr { Operator: UnaryOperator.Plus or UnaryOperator.Negate } unary)
    {
      negate ^= unary.Operator == UnaryOperator.Negate;
      expr = unary.Operand;
    }
    if (expr is LiteralExpr { Kind: LiteralKind.Integer, Integer: > int.MinValue and <= int.MaxValue } literal)
    {
      position = negate ? -(int)literal.Integer : (int)literal.Integer;
      return true;
    }
    position = 0;
    return false;
  }

  /// <summary>
  /// An ORDER BY constant other than a position sorts nothing, so it is an error, as in PostgreSQL and SQL Server:
  /// 'name' in single quotes is a string, not the column, and an integer too wide for a position is out of range.
  /// </summary>
  static void RejectConstantOrder(Expr expr, int term, int columns)
  {
    while (expr is UnaryExpr { Operator: UnaryOperator.Plus or UnaryOperator.Negate } unary)
      expr = unary.Operand;
    if (expr is not LiteralExpr literal)
      return;
    if (literal.Kind == LiteralKind.Integer)
    {
      if (columns == 0)
        throw ZoneTreeSqlException.Error("ORDER BY on UPDATE or DELETE requires a column or expression instead of a position");
      throw ZoneTreeSqlException.Error($"{OrdinalWord(term)} ORDER BY term out of range - should be between 1 and {columns}");
    }
    if (literal.Kind is LiteralKind.String or LiteralKind.Real or LiteralKind.Null or LiteralKind.Blob or LiteralKind.True or LiteralKind.False)
      throw ZoneTreeSqlException.Error(literal.Kind == LiteralKind.String
          ? "non-integer constant in ORDER BY: a column name takes no quotes, or double quotes"
          : "non-integer constant in ORDER BY");
  }

  int ResolveOrderTermAgainstOutput(Expr expr, List<OutputColumn> columns, int term = 1)
  {
    if (expr is CollateExpr c)
      expr = c.Operand;
    if (TryOrdinal(expr, out var k))
    {
      if (k < 1 || k > columns.Count(x => !x.Hidden))
        throw ZoneTreeSqlException.Error($"ORDER BY term out of range - should be between 1 and {columns.Count(x => !x.Hidden)}");
      return k - 1;
    }
    RejectConstantOrder(expr, term, columns.Count(x => !x.Hidden));
    if (expr is ColumnExpr col && col.Table == null)
    {
      for (var i = 0; i < columns.Count; ++i)
      {
        if (!columns[i].Hidden && string.Equals(columns[i].Name, col.Column, StringComparison.OrdinalIgnoreCase))
          return i;
      }
    }
    var text = Text(expr);
    for (var i = 0; i < columns.Count; ++i)
    {
      if (!columns[i].Hidden && string.Equals(columns[i].Name, text, StringComparison.OrdinalIgnoreCase))
        return i;
    }
    return -1;
  }

  LogicalNode BindLimit(LogicalNode plan, Expr limit, Expr offset)
  {
    if (limit == null && offset == null)
      return plan;
    var l = limit == null ? null : Coerce(BindExpr(limit, new Scope(null), ExprMode.Plain), SqlType.Integer);
    var o = offset == null ? null : Coerce(BindExpr(offset, new Scope(null), ExprMode.Plain), SqlType.Integer);
    return new LogicalLimit { Input = plan, Limit = l, Offset = o, Columns = plan.Columns };
  }

  string Text(SqlNode node)
  {
    var text = currentView?.Sql ?? sql;
    if (text == null || node.End <= node.Start || node.End > text.Length)
      return "?";
    return text[node.Start..node.End];
  }

  string ResultName(ResultColumn column, BoundExpr value)
  {
    if (column.Alias != null)
      return column.Alias;
    if (column.Expression is not ColumnExpr name)
      return Text(column.Expression);
    return value switch
    {
      BoundColumn c => c.Name ?? name.Column,
      BoundOuterColumn c => c.Name ?? name.Column,
      _ => name.Column,
    };
  }

  sealed class SelectItem
  {
    public BoundExpr Expr;
    public bool Aliased;
    public Collation? KeyCollation;
    public string Name;
    public string Table;
    public ColumnDef Source;
  }

  LogicalNode BindSelectCore(SelectCore core, Scope outer, List<OrderingTerm> orderBy, CompoundOrder compoundOrder = null)
  {
    var savedWindows = namedWindows;
    namedWindows = core.Windows == null ? null : ResolveDefinitions(core.Windows);
    try
    {
      return BindSelectCoreInner(core, outer, orderBy, compoundOrder);
    }
    finally
    {
      namedWindows = savedWindows;
    }
  }

  LogicalNode BindSelectCoreInner(SelectCore core, Scope outer, List<OrderingTerm> orderBy, CompoundOrder compoundOrder)
  {
    var scope = new Scope(outer);
    LogicalNode input = core.From == null
        ? new LogicalValues { Rows = [[]], Columns = [] }
        : BindFrom(core.From, scope);

    if (core.Where != null)
    {
      var predicate = ToCondition(BindExpr(core.Where, scope, ExprMode.Plain));
      input = new LogicalFilter { Input = input, Predicate = predicate, Columns = input.Columns };
    }

    scope.CanAggregate = true;
    // The select list, with * expanded.
    var items = new List<SelectItem>();
    foreach (var rc in core.Columns)
    {
      if (rc.IsStar)
      {
        var any = false;
        foreach (var (alias, start, count) in scope.Tables)
        {
          if (rc.StarTable != null && !string.Equals(alias, rc.StarTable, StringComparison.OrdinalIgnoreCase))
            continue;
          if (rc.StarTable != null && count > 0 && scope.Columns[start].RenameQualifier)
            Renaming.Nodes.Add(rc);
          for (var i = start; i < start + count; ++i)
          {
            var c = scope.Columns[i];
            if (c.Hidden || (rc.StarTable == null && c.MergedAway))
              continue;
            var value = c.Read(rc.StarTable != null);
            items.Add(new SelectItem
            {
              Expr = value,
              KeyCollation = value.Collation,
              Name = c.Name,
              Table = c.Table,
              Source = (value as BoundColumn)?.Source,
            });
            any = true;
          }
        }
        if (!any)
        {
          if (rc.StarTable != null)
            throw ZoneTreeSqlException.Error($"no such table: {rc.StarTable}");
          if (core.From == null)
            throw ZoneTreeSqlException.Error("no tables specified");
        }
        continue;
      }
      // A result column gives a parameter no type: it takes a context's, or its value's, as in SQLite.
      var e = SettleResult(BindExpr(rc.Expression, scope, ExprMode.AllowAggregatesAndWindows));
      var name = ResultName(rc, e);
      items.Add(new SelectItem
      {
        Expr = e, Name = name, Aliased = rc.Alias != null, Source = (e as BoundColumn)?.Source,
        KeyCollation = CompoundKey(e),
      });
    }

    if (compoundOrder != null)
      MatchCompoundOrder(compoundOrder, scope, items);

    // ORDER BY terms: positions and aliases refer to the select list; anything else is an expression over FROM.
    var orderItems = new List<(int SelectIndex, BoundExpr Expr, OrderingTerm Term)>();
    if (orderBy != null)
    {
      foreach (var term in orderBy)
      {
        var inner = term.Expression is CollateExpr collate ? collate.Operand : term.Expression;
        if (TryOrdinal(inner, out var k))
        {
          if (k < 1 || k > items.Count)
            throw ZoneTreeSqlException.Error($"{OrdinalWord(orderItems.Count + 1)} ORDER BY term out of range - should be between 1 and {items.Count}");
          orderItems.Add((k - 1, null, term));
          continue;
        }
        RejectConstantOrder(inner, orderItems.Count + 1, items.Count);
        if (inner is ColumnExpr { Table: null } aliasRef)
        {
          var index = items.FindIndex(x => string.Equals(x.Name, aliasRef.Column, StringComparison.OrdinalIgnoreCase));
          // A qualified column or a table.* item can share its name with
          // a different, merged USING key. Only an explicit alias shadows it.
          BoundExpr direct = null;
          if (index >= 0 && !items[index].Aliased)
          {
            resolving = aliasRef;
            try { direct = ResolveColumn(scope, null, aliasRef.Column); }
            finally { resolving = null; }
          }
          if (index >= 0 && (direct == null || ExprEquals(direct, items[index].Expr)))
          {
            orderItems.Add((index, null, term));
            continue;
          }
        }
        // Inside a sort expression a FROM column takes precedence over an alias.
        scope.ResultAliases = items;
        var expression = BindExpr(inner, scope, ExprMode.AllowAggregatesAndWindows);
        scope.ResultAliases = null;
        if (core.Distinct && term.Expression is CollateExpr ordered)
        {
          // Match the complete expression before lifting aggregates. The
          // sort can also override the collation of an unadorned output.
          var collated = expression.WithCollation(ParseCollation(ordered.Collation));
          var index = items.FindIndex(item => ExprEquals(item.Expr, collated));
          if (index >= 0)
          {
            orderItems.Add((index, null, term));
            continue;
          }
        }
        orderItems.Add((-1, expression, term));
      }
    }

    scope.CanAggregate = false;
    var isAggregate = scope.OuterAggregates != null || core.GroupBy != null && core.GroupBy.Count > 0 ||
        items.Any(i => HasAggregate(i.Expr));
    if (!isAggregate)
    {
      if (core.Having != null)
        throw ZoneTreeSqlException.Error("HAVING clause on a non-aggregate query");
      // A sort expression must not silently turn a row query into one group.
      foreach (var order in orderItems)
        if (order.Expr != null)
          BoundExprs.Any(order.Expr, static e => e is BoundAggregate a
              ? throw ZoneTreeSqlException.Error($"misuse of aggregate: {a.Function.Name}()") : false);
    }

    BoundExpr having = null;
    if (isAggregate)
    {
      var groupExprs = new List<BoundExpr>();
      if (core.GroupBy != null)
      {
        foreach (var g in core.GroupBy)
        {
          if (TryOrdinal(g, out var k))
          {
            if (k < 1 || k > items.Count)
              throw ZoneTreeSqlException.Error($"{OrdinalWord(groupExprs.Count + 1)} GROUP BY term out of range - should be between 1 and {items.Count}");
            groupExprs.Add(GroupKey(items[k - 1].Expr));
            continue;
          }
          if (g is ColumnExpr { Table: null } aliasRef && ResolveColumn(scope, null, aliasRef.Column) == null)
          {
            var index = items.FindIndex(x => string.Equals(x.Name, aliasRef.Column, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
              groupExprs.Add(GroupKey(items[index].Expr));
              continue;
            }
          }
          // A parameter gives a group key no type: it takes its value's, as the key's values have it.
          var ge = Settle(BindExpr(g, scope, ExprMode.Plain));
          groupExprs.Add(ge);
        }
      }
      var aggregates = new List<BoundAggregate>();
      if (core.Having != null)
      {
        scope.CanAggregate = true;
        scope.ResultAliases = items;
        having = BindExpr(core.Having, scope, ExprMode.AllowAggregates);
        scope.ResultAliases = null;
        scope.CanAggregate = false;
      }
      if (scope.OuterAggregates != null)
        foreach (var (aggregate, reference) in scope.OuterAggregates)
          reference.Index = ((BoundColumn)Lift(aggregate, groupExprs, aggregates)).Index;
      var aggregateNode = new LogicalAggregate { Input = input, GroupBy = groupExprs };
      foreach (var item in items)
        item.Expr = Lift(item.Expr, groupExprs, aggregates);
      if (having != null)
        having = ToCondition(Lift(having, groupExprs, aggregates));
      for (var i = 0; i < orderItems.Count; ++i)
      {
        var (index, expression, term) = orderItems[i];
        if (expression == null)
          continue;
        // ORDER BY stores the outer COLLATE on the term, separately from
        // the expression. It can match a GROUP BY with that same collation.
        Collation? ordering = term.Expression is CollateExpr ce ? ParseCollation(ce.Collation) : null;
        orderItems[i] = (index, Lift(expression, groupExprs, aggregates, ordering), term);
      }
      CheckBareColumns(groupExprs, aggregates, scope);
      aggregateNode.Aggregates = aggregates;
      var columns = new List<OutputColumn>();
      for (var i = 0; i < groupExprs.Count; ++i)
        columns.Add(new OutputColumn("group" + i, groupExprs[i].Type, Collation: groupExprs[i].Collation));
      for (var i = 0; i < aggregates.Count; ++i)
        columns.Add(new OutputColumn(aggregates[i].Function.Name, aggregates[i].Type, Collation: aggregates[i].Collation));
      aggregateNode.Columns = columns;
      input = aggregateNode;
      if (having != null)
        input = new LogicalFilter { Input = input, Predicate = having, Columns = input.Columns };
    }

    // Window functions run after GROUP BY and HAVING, before DISTINCT and ORDER BY.
    if (items.Any(i => HasWindow(i.Expr)) || orderItems.Any(o => o.Expr != null && HasWindow(o.Expr)))
    {
      var windows = new List<BoundWindow>();
      var offset = input.Columns.Count;
      foreach (var item in items)
        item.Expr = ExtractWindows(item.Expr, windows, offset);
      for (var i = 0; i < orderItems.Count; ++i)
      {
        if (orderItems[i].Expr != null)
          orderItems[i] = (orderItems[i].SelectIndex, ExtractWindows(orderItems[i].Expr, windows, offset), orderItems[i].Term);
      }
      var windowNode = new LogicalWindow { Input = input, Windows = windows, Columns = [.. input.Columns] };
      foreach (var w in windows)
        windowNode.Columns.Add(new OutputColumn(w.Name, w.Type, Collation: w.Collation));
      input = windowNode;
    }

    // The projection: select items, then ORDER BY expressions not in the select list.
    var projection = new LogicalProject { Input = input };
    foreach (var item in items)
    {
      projection.Expressions.Add(item.Expr);
      projection.Columns.Add(new OutputColumn(item.Name, item.Expr.Type, item.Table, item.Source, item.Expr.Collation)
      {
        ExplicitCollation = item.Expr.ExplicitCollation,
        KeyCollation = item.KeyCollation,
      });
    }
    var visibleCount = items.Count;
    var sortKeys = new List<SortKey>();
    foreach (var (selectIndex, expr, term) in orderItems)
    {
      int index;
      BoundExpr keyExpr;
      if (selectIndex >= 0)
        index = selectIndex;
      else
      {
        index = projection.Expressions.FindIndex(x => ExprEquals(x, expr));
        if (index < 0)
        {
          if (core.Distinct)
            throw ZoneTreeSqlException.Error("ORDER BY term does not match any column in the result set");
          index = projection.Expressions.Count;
          projection.Expressions.Add(expr);
          projection.Columns.Add(new OutputColumn("order" + index, expr.Type, Collation: expr.Collation) { Hidden = true });
        }
      }
      var col = projection.Columns[index];
      keyExpr = new BoundColumn { Index = index, Type = col.Type, Name = col.Name, Collation = col.Collation };
      if (term.Expression is CollateExpr ce)
        keyExpr.Collation = ParseCollation(ce.Collation);
      sortKeys.Add(new SortKey { Expression = keyExpr, Descending = term.Descending, Nulls = term.Nulls });
    }

    LogicalNode plan = projection;
    if (core.Distinct)
      plan = new LogicalDistinct { Input = plan, Columns = plan.Columns };
    if (sortKeys.Count > 0)
      plan = new LogicalSort { Input = plan, Keys = sortKeys, Columns = plan.Columns };
    if (projection.Expressions.Count > visibleCount)
      plan = new LogicalTrim { Input = plan, Count = visibleCount, Columns = plan.Columns.Take(visibleCount).ToList() };
    return plan;
  }

  static string OrdinalWord(int n) => n switch
  {
    1 => "1st",
    2 => "2nd",
    3 => "3rd",
    _ => n + "th",
  };

  // Aliases and positions bypass normal binding in plain expression mode.
  static BoundExpr GroupKey(BoundExpr expression)
  {
    if (HasWindow(expression))
      throw ZoneTreeSqlException.Error("window functions are not allowed in the GROUP BY clause");
    if (HasAggregate(expression))
      throw ZoneTreeSqlException.Error("aggregate functions are not allowed in the GROUP BY clause");
    return expression;
  }

  static bool HasAggregate(BoundExpr e) => BoundExprs.Any(e, x => x is BoundAggregate);

  /// <summary>
  /// Rewrites an expression over FROM into one over the aggregate's output: group
  /// expressions and aggregates become column references. A bare column becomes
  /// any_value(column), as SQLite allows bare columns in aggregate queries.
  /// </summary>
  BoundExpr Lift(BoundExpr e, List<BoundExpr> groups, List<BoundAggregate> aggregates, Collation? ordering = null)
  {
    SqlDepth.EnsureStack();
    if (e == null)
      return null;
    for (var i = 0; i < groups.Count; ++i)
    {
      // Binary grouping preserves the exact spelling. A later comparison
      // can apply another collation to that value without changing the groups.
      var key = groups[i];
      var reuseText = key.Type == SqlType.Text && (key.Collation == Collation.Binary || key.Collation == ordering);
      if (ExprEquals(e, key, ignoreResultCollation: reuseText))
        return new BoundColumn { Index = i, Type = e.Type, Name = (e as BoundColumn)?.Name, Collation = e.Collation, ExplicitCollation = e.ExplicitCollation, Source = (e as BoundColumn)?.Source };
    }
    switch (e)
    {
      case BoundAggregate a:
        {
          // A COLLATE on the result leaves the aggregate's inputs unchanged.
          var index = aggregates.FindIndex(x => ExprEquals(x, a, ignoreResultCollation: true));
          if (index < 0)
          {
            index = aggregates.Count;
            aggregates.Add(a);
          }
          return new BoundColumn
          {
            Index = groups.Count + index, Type = a.Type, Collation = a.Collation,
            ExplicitCollation = a.ExplicitCollation, IsJson = a.Function.WithJsonArguments != null,
          };
        }
      case BoundColumn c:
        {
          var any = new BoundAggregate
          {
            Function = Aggregates.BareColumn(c.Type),
            Arguments = [c],
            Type = c.Type,
            Collation = c.Collation,
            ExplicitCollation = c.ExplicitCollation,
          };
          return Lift(any, groups, aggregates);
        }
      case BoundConstant or BoundParameter or BoundOuterColumn:
        return e;
      case BoundSubquery s:
        if (s.Correlated)
          LiftOuterColumns(s.Plan, groups, aggregates);
        return s.WithOperand(Lift(s.Operand, groups, aggregates));
      case BoundWindow w:
        return new BoundWindow
        {
          Name = w.Name,
          Aggregate = w.Aggregate,
          Arguments = w.Arguments.Select(x => Lift(x, groups, aggregates)).ToList(),
          PartitionBy = w.PartitionBy.Select(x => Lift(x, groups, aggregates)).ToList(),
          OrderBy = w.OrderBy.Select(k => new SortKey { Expression = Lift(k.Expression, groups, aggregates), Descending = k.Descending, Nulls = k.Nulls }).ToList(),
          Frame = w.Frame,
          Filter = w.Filter == null ? null : Lift(w.Filter, groups, aggregates),
          Type = w.Type,
          Collation = w.Collation,
          ExplicitCollation = w.ExplicitCollation,
        };
      default:
        return MapChildren(e, x => Lift(x, groups, aggregates));
    }
  }

  /// <summary>
  /// A column of an aggregate query must be grouped or aggregated, as PostgreSQL and SQL Server require, so a group
  /// never shows an arbitrary row's value. Two forms name the row: a query with a single min() or max() takes its
  /// other columns from the row that aggregate picks (SQLite's bare columns), and a GROUP BY that holds a table's
  /// whole primary key has one row of that table per group (PostgreSQL's functional dependency).
  /// </summary>
  static void CheckBareColumns(List<BoundExpr> groups, List<BoundAggregate> aggregates, Scope scope)
  {
    var extrema = 0;
    var bare = false;
    foreach (var a in aggregates)
    {
      if (a.Function.IsExtremum)
        ++extrema;
      else if (a.Function.IsBareColumn)
        bare = true;
    }
    // Most aggregate queries have no bare column, and a single min() or max() names the row of every one.
    if (!bare || extrema == 1)
      return;
    foreach (var a in aggregates)
    {
      if (a.Function.IsBareColumn && a.Arguments[0] is BoundColumn c && !KeyGrouped(c, groups, scope))
        throw ZoneTreeSqlException.Error($"column \"{c.Name}\" must appear in the GROUP BY clause or be used in an aggregate function");
    }
  }

  /// <summary>Whether the GROUP BY holds every primary key column of the table a column reads, in the same FROM item.</summary>
  static bool KeyGrouped(BoundColumn column, List<BoundExpr> groups, Scope scope)
  {
    // A reference lifted from a correlated subquery carries the outer
    // slot index but may have no Source. Resolve it in the grouping scope.
    ScopeColumn input = null;
    foreach (var slot in scope.Columns)
    {
      if (slot.Index == column.Index && (column.Source == null || ReferenceEquals(slot.Source, column.Source)))
      {
        input = slot;
        break;
      }
    }
    if (input?.Owner is not { } table || input.Derived)
      return false;
    // A FROM item's columns sit in order from its first: the same start tells a self-join's two items apart.
    var start = input.Index - (input.Hidden ? table.ColumnCount : input.Source.Ordinal);
    return BoundExprs.GroupsPrimaryKey(groups, table, start);
  }

  // Subqueries in the projection, HAVING and ORDER BY see the grouped row.
  // References in WHERE and aggregate arguments still see the original input.
  void LiftOuterColumns(LogicalNode plan, List<BoundExpr> groups, List<BoundAggregate> aggregates)
  {
    BoundExprs.VisitOuterColumns(plan, 1, outer =>
    {
      if (outer.Lifted)
        return;
      var column = new BoundColumn { Index = outer.Index, Name = outer.Name, Type = outer.Type, Collation = outer.Collation };
      outer.Index = ((BoundColumn)Lift(column, groups, aggregates)).Index;
      outer.Lifted = true;
    });
  }

  static BoundExpr MapChildren(BoundExpr e, Func<BoundExpr, BoundExpr> map)
  {
    SqlDepth.EnsureStack();
    switch (e)
    {
      case BoundVirtual v:
        return v.Map(map);
      case BoundUnary u:
        return new BoundUnary { Op = u.Op, Operand = map(u.Operand), Type = u.Type, Collation = u.Collation, ExplicitCollation = u.ExplicitCollation };
      case BoundBinary b:
        return new BoundBinary { Op = b.Op, Left = map(b.Left), Right = map(b.Right), Type = b.Type, Collation = b.Collation, ExplicitCollation = b.ExplicitCollation };
      case BoundIsNull n:
        return new BoundIsNull { Operand = map(n.Operand), Not = n.Not, Type = n.Type };
      case BoundCast c:
        return new BoundCast { Operand = map(c.Operand), Type = c.Type, Collation = c.Collation, ExplicitCollation = c.ExplicitCollation, Implicit = c.Implicit, Truth = c.Truth, Store = c.Store, DecimalPrecision = c.DecimalPrecision, DecimalScale = c.DecimalScale, MaxLength = c.MaxLength };
      case BoundCase c:
        return new BoundCase
        {
          WhenCollations = c.WhenCollations,
          ExplicitCollation = c.ExplicitCollation,
          Operand = c.Operand == null ? null : map(c.Operand),
          Whens = c.Whens.Select(map).ToList(),
          Thens = c.Thens.Select(map).ToList(),
          Else = c.Else == null ? null : map(c.Else),
          Type = c.Type,
          Collation = c.Collation,
        };
      case BoundInList i:
        return new BoundInList { ListIndex = i.ListIndex, Collation = i.Collation, Operand = map(i.Operand), Values = i.Values.Select(map).ToList(), Not = i.Not, Type = i.Type };
      case BoundBetween b:
        return new BoundBetween(map(b.Operand), map(b.Test)) { Type = b.Type };
      case BoundLike l:
        return new BoundLike { Kind = l.Kind, Operand = map(l.Operand), Pattern = map(l.Pattern), Escape = l.Escape == null ? null : map(l.Escape), Not = l.Not, CaseSensitive = l.CaseSensitive, Type = l.Type };
      case BoundFunction f:
        return new BoundFunction { Function = f.Function, Arguments = f.Arguments.Select(map).ToList(), Type = f.Type, Collation = f.Collation, ExplicitCollation = f.ExplicitCollation };
      default:
        return e;
    }
  }

  /// <summary>Structural equality of bound expressions.</summary>
  public static bool ExprEquals(BoundExpr a, BoundExpr b) => ExprEquals(a, b, ignoreResultCollation: false);

  // Only the result may be re-collated. Child comparisons, function inputs,
  // DISTINCT arguments and ordering keys always keep their own collations.
  static bool ExprEquals(BoundExpr a, BoundExpr b, bool ignoreResultCollation)
  {
    SqlDepth.EnsureStack();
    if (ReferenceEquals(a, b))
      return true;
    if (a == null || b == null || a.GetType() != b.GetType() || a.Type != b.Type ||
        a.Collation != b.Collation && !ignoreResultCollation)
      return false;
    switch (a)
    {
      case BoundColumn x:
        return x.Index == ((BoundColumn)b).Index;
      case BoundVirtual x:
        {
          var y = (BoundVirtual)b;
          return x.Table == y.Table && x.Definitions[^1].Ordinal == y.Definitions[^1].Ordinal &&
              ExprEquals(x.Key, y.Key) && ListEquals(x.Inputs, y.Inputs);
        }
      case BoundOuterColumn x:
        return x.Index == ((BoundOuterColumn)b).Index && x.Depth == ((BoundOuterColumn)b).Depth;
      case BoundConstant x:
        {
          var y = (BoundConstant)b;
          return x.IsJson == y.IsJson && x.Value.IsNull == y.Value.IsNull &&
              (x.Value.IsNull || Comparison.Compare(x.Value, y.Value, Collation.Binary) == 0 &&
                  !Comparison.DifferentNumericRepresentation(x.Value, y.Value));
        }
      case BoundParameter x:
        return x.Index == ((BoundParameter)b).Index;
      case BoundUnary x:
        return x.Op == ((BoundUnary)b).Op && ExprEquals(x.Operand, ((BoundUnary)b).Operand);
      case BoundBinary x:
        {
          var y = (BoundBinary)b;
          return x.Op == y.Op && ExprEquals(x.Left, y.Left) && ExprEquals(x.Right, y.Right);
        }
      case BoundIsNull x:
        return x.Not == ((BoundIsNull)b).Not && ExprEquals(x.Operand, ((BoundIsNull)b).Operand);
      case BoundCast x:
        {
          var y = (BoundCast)b;
          // A text condition reads a numeric prefix. An explicit BOOLEAN cast parses the whole value.
          return (x.Truth == y.Truth || x.Operand.Type != SqlType.Text) &&
              x.DecimalPrecision == y.DecimalPrecision && x.DecimalScale == y.DecimalScale && x.MaxLength == y.MaxLength &&
              ExprEquals(x.Operand, y.Operand);
        }
      case BoundFunction x:
        {
          var y = (BoundFunction)b;
          // A stored expression index binds built-ins independently of session overrides.
          return x.Function.Name == y.Function.Name && x.Function.Deterministic && y.Function.Deterministic &&
              (!(x.Function.Registered || y.Function.Registered) || x.Function == y.Function) &&
              x.Function.InputCollation == y.Function.InputCollation && ListEquals(x.Arguments, y.Arguments);
        }
      case BoundAggregate x:
        {
          var y = (BoundAggregate)b;
          return x.Function.Name == y.Function.Name && x.Distinct == y.Distinct && x.Function.IsCountStar == y.Function.IsCountStar &&
              x.Function.IsBareColumn == y.Function.IsBareColumn &&
              ListEquals(x.Arguments, y.Arguments) && ExprEquals(x.Filter, y.Filter) && OrderEquals(x.OrderBy, y.OrderBy);
        }
      case BoundWindow x:
        {
          var y = (BoundWindow)b;
          return x.Name == y.Name && x.Aggregate?.Registered != true && y.Aggregate?.Registered != true &&
              ListEquals(x.Arguments, y.Arguments) && ExprEquals(x.Filter, y.Filter) &&
              ListEquals(x.PartitionBy, y.PartitionBy) && OrderEquals(x.OrderBy, y.OrderBy) && FrameEquals(x.Frame, y.Frame);
        }
      case BoundCase x:
        {
          var y = (BoundCase)b;
          return x.WhenCollations.AsSpan().SequenceEqual(y.WhenCollations) &&
              ExprEquals(x.Operand, y.Operand) && ListEquals(x.Whens, y.Whens) && ListEquals(x.Thens, y.Thens) && ExprEquals(x.Else, y.Else);
        }
      case BoundInList x:
        {
          var y = (BoundInList)b;
          return x.ListIndex == y.ListIndex && x.Not == y.Not && ExprEquals(x.Operand, y.Operand) && ListEquals(x.Values, y.Values);
        }
      case BoundLike x:
        {
          var y = (BoundLike)b;
          return x.Kind == y.Kind && x.Not == y.Not && x.CaseSensitive == y.CaseSensitive &&
              ExprEquals(x.Operand, y.Operand) && ExprEquals(x.Pattern, y.Pattern) && ExprEquals(x.Escape, y.Escape);
        }
      default:
        return false;
    }
  }

  static bool FrameEquals(BoundFrame a, BoundFrame b) =>
      a.Unit == b.Unit && a.StartKind == b.StartKind && a.EndKind == b.EndKind && a.Exclude == b.Exclude &&
      ExprEquals(a.StartOffset, b.StartOffset) && ExprEquals(a.EndOffset, b.EndOffset);

  static bool OrderEquals(List<SortKey> a, List<SortKey> b)
  {
    if (a == null || b == null)
      return a == b;
    if (a.Count != b.Count)
      return false;
    for (var i = 0; i < a.Count; ++i)
      if (a[i].Descending != b[i].Descending || a[i].NullsFirst != b[i].NullsFirst ||
          !ExprEquals(a[i].Expression, b[i].Expression))
        return false;
    return true;
  }

  static bool ListEquals(List<BoundExpr> a, List<BoundExpr> b)
  {
    if (a.Count != b.Count)
      return false;
    for (var i = 0; i < a.Count; ++i)
    {
      if (!ExprEquals(a[i], b[i]))
        return false;
    }
    return true;
  }

  // ───────────────────────────── FROM ─────────────────────────────

  LogicalNode BindFrom(TableSource source, Scope scope)
  {
    switch (source)
    {
      case TableReference t:
        return BindTableReference(t, scope);
      case SubqueryReference s:
        {
          var (plan, columns) = BindQuery(s.Query, scope.Parent);
          return AddDerived(plan, OutputColumn.UniqueNames(columns), s.Alias, scope);
        }
      case JoinSource j:
        return BindJoin(j, scope);
      case TableFunctionReference f:
        return BindTableFunction(f, scope);
      default:
        throw ZoneTreeSqlException.Error("unsupported FROM item");
    }
  }

  // A projection that only names table columns can expose those slots directly.
  // Otherwise it would compute every requested virtual before an outer CASE or
  // WHERE can select its rows. Keep result names and visibility in the scope.
  static LogicalScan ForwardedScan(LogicalProject project)
  {
    var input = project.Input is LogicalFilter filter ? filter.Input : project.Input;
    var scan = input as LogicalScan ?? (input as LogicalCteRef)?.Cte.Forwarded.Scan;
    return scan is { Table.HasVirtualColumns: true } &&
        project.Expressions.TrueForAll(static e => e is BoundColumn) &&
        project.Expressions.Exists(static e => e is BoundColumn { Source.IsVirtual: true })
        ? scan : null;
  }

  LogicalNode AddDerived(LogicalNode plan, List<OutputColumn> columns, string alias, Scope scope, bool? temporary = null)
  {
    var project = plan as LogicalProject;
    var (scan, expressions) = project == null
        ? (plan as LogicalCteRef)?.Cte.Forwarded ?? default : (ForwardedScan(project), project.Expressions);
    var offset = scope.Columns.Count == 0 ? 0 : scope.Columns.Max(c => c.Index) + 1;
    var start = scope.Columns.Count;
    var visible = 0;
    for (var i = 0; i < columns.Count; ++i)
    {
      var c = columns[i];
      if (c.Hidden)
        continue;
      ScopeColumn slot = scan != null && c.Source?.IsVirtual == true ? new VirtualScopeColumn(scan.Table) : new ScopeColumn();
      slot.Table = alias;
      slot.Temporary = temporary;
      slot.Name = c.Name;
      slot.Index = offset + (scan == null ? i : ((BoundColumn)expressions[i]).Index);
      slot.Type = c.Type;
      slot.Collation = c.Collation;
      slot.Source = c.Source;
      slot.Derived = true;
      scope.Columns.Add(slot);
      ++visible;
    }
    scope.Tables.Add((alias, start, visible));
    return scan != null && project != null ? project.Input : plan;
  }

  LogicalNode BindTableReference(TableReference t, Scope scope)
  {
    var name = t.Name.Name;
    var alias = t.Alias ?? name;
    if (t.Name.Schema == null)
    {
      var cte = FindCte(name);
      if (cte != null)
      {
        // The CTE's plan nests here as deeply as it did where it was bound.
        var reached = depth + cte.Depth;
        if (reached > SqlDepth.Max)
          throw SqlDepth.TooDeep();
        if (reached > deepest)
          deepest = reached;
        if (cte.Recursive && cte.Plan == null)
          return AddDerived(new LogicalRecursiveRef { Cte = cte, Columns = cte.Columns }, cte.Columns, alias, scope);
        if (cte.ReadsReturningTarget)
          ++returningTargetReads;
        cte.RegisterReader(cteScopes.FindLast(static s => s.Binding != null)?.Binding);
        var node = new LogicalCteRef { Cte = cte, Columns = cte.Forwarded.Scan?.Columns ?? cte.Columns };
        if (correlatedCtes != null && correlatedCtes.TryGetValue(cte, out var owner))
        {
          // A nested reader depends on the same row as the WITH definition.
          ++owner.OuterHits;
          var offset = 0;
          for (var s = scope.Parent; s != owner; s = s.Parent)
          {
            if (s == null)
              throw ZoneTreeSqlException.Error($"correlated CTE {name} is outside its defining scope");
            ++offset;
          }
          node.OuterOffset = offset;
        }
        return AddDerived(node, cte.Columns, alias, scope);
      }
    }
    var schema = t.Name.Schema;
    var source = catalog.ForSchema(schema);
    if (CatalogSnapshot.IsSchemaTable(name))
    {
      var temp = name.Contains("temp", StringComparison.OrdinalIgnoreCase) || schema != null && CatalogSnapshot.IsTemporarySchema(schema);
      return AddDerived(SchemaTable(temp), SchemaColumns(alias), alias, scope, temp);
    }
    var table = source.FindTable(name);
    if (table != null)
    {
      Relations.Add(table);
      if (table == returningTarget)
        ++returningTargetReads;
      RecordTable(t.Name, table, t.Alias);
      var offset = scope.Columns.Count == 0 ? 0 : scope.Columns.Max(c => c.Index) + 1;
      AddTableToScope(scope, table, t.Alias, offset);
      var scan = new LogicalScan { Table = table, Alias = alias };
      foreach (var c in table.Columns)
        scan.Columns.Add(new OutputColumn(c.Name, c.Type, alias, c, c.Collation));
      if (table.IsRowidTable)
        scan.Columns.Add(new OutputColumn("rowid", SqlType.Integer, alias) { Hidden = true });
      return scan;
    }
    var view = source.FindView(name);
    if (view != null)
    {
      var (plan, columns) = BindViewQuery(view);
      var renamed = view.Columns == null ? OutputColumn.UniqueNames(columns) : RenameColumns(columns, view.Columns, alias);
      return AddDerived(plan, renamed, alias, scope, view.Temporary);
    }
    // Only fall back to the diagnostic after ordinary CTE, table and view lookup.
    if (name.Equals("pragma_foreign_key_check", StringComparison.OrdinalIgnoreCase))
      return BindTableFunction(new TableFunctionReference { Name = t.Name, Alias = t.Alias }, scope);
    if (schema == null && currentView is { Temporary: false })
      throw ZoneTreeSqlException.Error($"no such table: main.{name}");
    throw ZoneTreeSqlException.Error($"no such table: {t.Name}");
  }

  static List<OutputColumn> SchemaColumns(string alias) =>
  [
    new("type", SqlType.Text, alias),
    new("name", SqlType.Text, alias),
    new("tbl_name", SqlType.Text, alias),
    new("rootpage", SqlType.Integer, alias),
    new("sql", SqlType.Text, alias),
  ];

  /// <summary>sqlite_schema: one row per table, index, view and trigger, as SQLite lists them.</summary>
  LogicalNode SchemaTable(bool temp)
  {
    ReadsSchema = true;
    var catalog = (SchemaCatalog ?? this.catalog).ForSchema(temp ? "temp" : "main");
    var rows = new List<List<BoundExpr>>();
    void Add(string type, string name, string table, long root, string sql) => rows.Add(
    [
      BoundExprs.Constant(SqlValue.Text(type)),
      BoundExprs.Constant(SqlValue.Text(name)),
      BoundExprs.Constant(SqlValue.Text(table)),
      BoundExprs.Constant(SqlValue.Integer(root)),
      sql == null ? BoundExprs.Constant(SqlValue.NullOf(SqlType.Text)) : BoundExprs.Constant(SqlValue.Text(sql)),
    ]);
    // sqlite_schema lists the stored objects; sqlite_temp_schema the session's TEMP ones.
    foreach (var t in catalog.Tables.Values.Where(t => t.Temporary == temp).OrderBy(t => t.ObjectId))
    {
      Add("table", t.Name, t.Name, t.StorageId, t.Sql);
      foreach (var i in t.Indexes)
        Add("index", i.Name, t.Name, i.StorageId, i.Sql);
    }
    foreach (var v in catalog.Views.Values.Where(v => v.Temporary == temp).OrderBy(v => v.ObjectId))
      Add("view", v.Name, v.Name, 0, v.Sql);
    foreach (var tr in catalog.Triggers.Values.Where(t => t.Temporary == temp).OrderBy(t => t.ObjectId))
      Add("trigger", tr.Name, tr.Table, 0, tr.Sql);
    var columns = SchemaColumns("sqlite_schema");
    if (rows.Count == 0)
    {
      // No rows: an empty VALUES of the right shape.
      return new LogicalFilter
      {
        Input = new LogicalValues { Rows = [[.. columns.Select(c => (BoundExpr)BoundExprs.Constant(SqlValue.NullOf(c.Type)))]], Columns = columns },
        Predicate = BoundExprs.Constant(SqlValue.Boolean(false)),
        Columns = columns,
      };
    }
    return new LogicalValues { Rows = rows, Columns = columns };
  }

  /// <summary>
  /// Binds a table-valued function's arguments. After other FROM items they may read
  /// those items' columns, as outer columns of depth 1: the function then runs once per
  /// row of them (lateral). Arguments that read none bind as before, against the
  /// enclosing query only.
  /// </summary>
  List<BoundExpr> BindTableFunctionArguments(TableFunctionReference f, Scope scope, Scope lateralSource, Func<BoundExpr, BoundExpr> convert, out bool lateral)
  {
    lateral = false;
    if (lateralSource is { Columns.Count: > 0 })
    {
      var args = f.Arguments.Select(a => convert(BindExpr(a, new Scope(lateralSource), ExprMode.Plain))).ToList();
      if (args.Exists(a => BoundExprs.Any(a, x => x is BoundOuterColumn { Depth: 1 } || x is BoundSubquery { Correlated: true })))
      {
        lateral = true;
        return args;
      }
    }
    return f.Arguments.Select(a => convert(BindExpr(a, new Scope(scope.Parent), ExprMode.Plain))).ToList();
  }

  /// <param name="f">The table-valued function.</param>
  /// <param name="scope">The scope the function's FROM item belongs to.</param>
  /// <param name="lateralSource">The scope of the FROM items before the function, whose columns its arguments may read.</param>
  LogicalNode BindTableFunction(TableFunctionReference f, Scope scope, Scope lateralSource = null)
  {
    lateralSource ??= scope;
    var name = f.Name.Name.ToLowerInvariant();
    if (name == "pragma_foreign_key_check")
    {
      if (f.Arguments.Count > 1)
        throw ZoneTreeSqlException.Error("pragma_foreign_key_check() takes 0 or 1 arguments");
      var checkArgs = BindTableFunctionArguments(f, scope, lateralSource, ToText, out var checkLateral);
      var alias = f.Alias ?? name;
      var schema = f.Name.Schema ?? "main";
      // The target may be a child or parent of a checked key, even with a table argument.
      if (returningTarget != null)
        ++returningTargetReads;
      var check = new LogicalForeignKeyCheck
      {
        Catalog = catalog.ForSchema(schema),
        Arguments = checkArgs,
        Lateral = checkLateral,
        Columns = Execution.Pragmas.ForeignKeyCheckColumns.Select(c => new OutputColumn(c.Name, c.Type, alias)).ToList(),
      };
      return AddDerived(check, check.Columns, alias, scope, CatalogSnapshot.IsTemporarySchema(schema));
    }
    if (name is "json_each" or "json_tree")
    {
      var jsonArgs = BindTableFunctionArguments(f, scope, lateralSource, a => ToText(a), out var jsonLateral);
      if (jsonArgs.Count is < 1 or > 2)
        throw ZoneTreeSqlException.Error($"{name}() takes 1 or 2 arguments");
      var alias = f.Alias ?? name;
      var json = new LogicalJsonEach
      {
        Arguments = jsonArgs,
        Tree = name == "json_tree",
        Lateral = jsonLateral,
        Columns =
        [
          new OutputColumn("key", SqlType.Text, alias),
          new OutputColumn("value", SqlType.Text, alias),
          new OutputColumn("type", SqlType.Text, alias),
          new OutputColumn("atom", SqlType.Text, alias),
          new OutputColumn("id", SqlType.Integer, alias),
          new OutputColumn("parent", SqlType.Integer, alias),
          new OutputColumn("fullkey", SqlType.Text, alias),
          new OutputColumn("path", SqlType.Text, alias),
        ],
      };
      return AddDerived(json, json.Columns, alias, scope);
    }
    if (name != "generate_series")
    {
      var registered = catalog.Functions?.Table(f.Name.Name, f.Arguments.Count)
          ?? throw ZoneTreeSqlException.Error($"no such table-valued function: {f.Name.Name}");
      // An untyped parameter takes its value's type, as a registered scalar function's argument does.
      var hostArgs = BindTableFunctionArguments(f, scope, lateralSource, a => Settle(a), out var hostLateral);
      var hostAlias = f.Alias ?? registered.Name;
      var host = new LogicalHostTableFunction { Function = registered, Arguments = hostArgs, Lateral = hostLateral };
      for (var i = 0; i < registered.Names.Length; ++i)
        host.Columns.Add(new OutputColumn(registered.Names[i], registered.Types[i], hostAlias));
      return AddDerived(host, host.Columns, hostAlias, scope);
    }
    var args = BindTableFunctionArguments(f, scope, lateralSource, a => Coerce(a, SqlType.Integer), out var lateral);
    if (args.Count is < 1 or > 3)
      throw ZoneTreeSqlException.Error("generate_series() takes 1 to 3 arguments");
    var node = new LogicalGenerateSeries { Arguments = args, Lateral = lateral, Columns = [new OutputColumn("value", SqlType.Integer, f.Alias ?? "generate_series")] };
    return AddDerived(node, node.Columns, f.Alias ?? "generate_series", scope);
  }

  static void AppendJoinScope(Scope scope, Scope rightScope, int leftWidth)
  {
    // Shift the right side's column indexes after the left side's columns.
    var rightStart = scope.Columns.Count;
    foreach (var c in rightScope.Columns)
    {
      c.Index += leftWidth;
      if (c.Merged != null)
        c.Merged = Shift(c.Merged, leftWidth);
      scope.Columns.Add(c);
    }
    foreach (var (alias, start, count) in rightScope.Tables)
      scope.Tables.Add((alias, rightStart + start, count));
    scope.ReadsOuter |= rightScope.ReadsOuter;

    static BoundExpr Shift(BoundExpr merged, int width) => BoundExprs.MapColumns(merged, x => new BoundColumn
        {
          Index = x.Index + width, Type = x.Type, Name = x.Name, Source = x.Source, Collation = x.Collation,
        });
  }

  static ScopeColumn UsingColumn(Scope scope, int count, string name, JoinKind kind, bool right)
  {
    ScopeColumn found = null;
    for (var i = 0; i < count; ++i)
    {
      var column = scope.Columns[i];
      if (column.Hidden || column.MergedAway || !string.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase))
        continue;
      // INNER and LEFT use the first match. A merged key that can take
      // its value from the right must identify one visible pair.
      if (kind is not (JoinKind.Right or JoinKind.Full))
        return column;
      if (found != null)
        throw ZoneTreeSqlException.Error(right ? $"ambiguous column name: {name}" : $"ambiguous reference to {name} in USING()");
      found = column;
    }
    return found ?? throw ZoneTreeSqlException.Error($"cannot join using column {name} - column not present in both tables");
  }

  LogicalNode BindJoin(JoinSource j, Scope scope)
  {
    // Each join nests the tables before it one level deeper.
    Enter(QueryLevels);
    var left = BindFrom(j.Left, scope);
    var leftCount = scope.Columns.Count;
    var leftWidth = left.Columns.Count;
    var rightScope = new Scope(scope.Parent);
    // A table function on the right may read the left side's columns (lateral).
    var right = j.Right is TableFunctionReference tf ? BindTableFunction(tf, rightScope, scope) : BindFrom(j.Right, rightScope);
    AppendJoinScope(scope, rightScope, leftWidth);

    var kind = j.Kind;
    BoundExpr condition = null;
    var usingColumns = j.Using;
    if (j.Natural)
    {
      usingColumns = [];
      var leftNames = scope.Columns.Take(leftCount).Where(c => !c.Hidden).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
      foreach (var c in rightScope.Columns)
      {
        if (!c.Hidden && leftNames.Contains(c.Name) && !usingColumns.Contains(c.Name, StringComparer.OrdinalIgnoreCase))
          usingColumns.Add(c.Name);
      }
    }
    if (usingColumns != null)
    {
      for (var i = 0; i < usingColumns.Count; ++i)
      {
        var name = usingColumns[i];
        if (!j.Natural)
          for (var prior = 0; prior < i; ++prior)
            if (string.Equals(name, usingColumns[prior], StringComparison.OrdinalIgnoreCase))
              throw ZoneTreeSqlException.Error($"column {name} specified more than once in USING");
        var l = UsingColumn(scope, leftCount, name, kind, right: false);
        var r = UsingColumn(rightScope, rightScope.Columns.Count, name, kind, right: true);
        var lhs = l.Read(false);
        var rhs = r.Read(false);
        condition = BoundExprs.And(condition, Compare(BinaryOp.Equal, lhs, rhs));
        r.MergedAway = true;
        if (kind == JoinKind.Right)
          l.Merged = rhs;
        else if (kind == JoinKind.Full)
        {
          var type = ComparisonType(lhs, rhs);
          l.Merged = new BoundFunction
          {
            Function = Functions.Resolve("coalesce", [type, type]),
            Arguments = [Coerce(lhs, type), Coerce(rhs, type)],
            Type = type,
            Collation = lhs.Collation,
          };
        }
      }
    }
    if (j.On != null)
      condition = BoundExprs.And(condition, ToCondition(BindExpr(j.On, scope, ExprMode.Plain)));
    if (kind == JoinKind.Cross)
      kind = JoinKind.Inner;
    var columns = new List<OutputColumn>(left.Columns);
    columns.AddRange(right.Columns);
    depth -= QueryLevels;
    return new LogicalJoin { Left = left, Right = right, Kind = kind, Condition = condition, Columns = columns };
  }

  // ───────────────────────────── Expressions ─────────────────────────────

  BoundExpr BindExpr(Expr expr, Scope scope, ExprMode mode)
  {
    Enter();
    var bound = BindNested(expr, scope, mode);
    --depth;
    return bound;
  }

  // A child stored with enforcement disabled may have no value in the
  // parent type. Such a value matches no key, even if a SQL CAST would
  // truncate it or turn it into zero.
  static BoundExpr ForeignKeyValue(BoundExpr operand, SqlType target) => new BoundFunction
  {
    Type = target,
    Arguments = [operand],
    Function = new ScalarFunction
    {
      Name = "foreign_key_value",
      ArgumentTypes = [operand.Type],
      ReturnType = target,
      Invoke = (args, _) => Comparison.TryEqualityKey(args[0], target, out var converted)
          ? converted : SqlValue.NullOf(target),
    },
  };

  BoundExpr BindNested(Expr expr, Scope scope, ExprMode mode)
  {
    switch (expr)
    {
      case LiteralExpr lit:
        return BindLiteral(lit);
      case ColumnExpr c:
        return Resolve(scope, c, mode);
      case ParameterExpr p:
        return BindParameter(p);
      case UnaryExpr u:
        return BindUnary(u, scope, mode);
      case BinaryExpr b:
        return BindBinary(b, scope, mode);
      case BetweenExpr b:
        return BindBetween(b, scope, mode);
      case InExpr i:
        return BindIn(i, scope, mode);
      case LikeExpr l:
        {
          var operand = ToText(BindExpr(l.Operand, scope, mode));
          var pattern = ToText(BindExpr(l.Pattern, scope, mode));
          var escape = l.Escape == null ? null : ToText(BindExpr(l.Escape, scope, mode));
          if (l.Kind == LikeKind.Like)
            ReadsCaseSensitiveLike = true;
          return new BoundLike { Kind = l.Kind, Operand = operand, Pattern = pattern, Escape = escape, Not = l.Not, CaseSensitive = l.Kind != LikeKind.Like || caseSensitiveLike, Type = SqlType.Boolean };
        }
      case IsNullExpr n:
        return new BoundIsNull { Operand = BindExpr(n.Operand, scope, mode), Not = n.Not, Type = SqlType.Boolean };
      case CaseExpr c:
        return BindCase(c, scope, mode);
      case CastExpr c:
        {
          var operand = BindExpr(c.Operand, scope, mode);
          var target = ParseType(c.Type, out var precision, out var scale);
          if (c.ForeignKeyComparison)
            return ForeignKeyValue(operand, target);
          // DECIMAL(p, s) rounds and checks every value, as a column of that type does.
          var sized = target == SqlType.Decimal && precision >= 0;
          // VARCHAR(n) and VARBINARY(n) cut longer values, as PostgreSQL and SQL Server cut an explicit cast.
          var maxLength = DeclaredLength.Of(c.Type, target);
          // A numeric literal becomes an exact DECIMAL, as in PostgreSQL, rather than its nearest double.
          if (target == SqlType.Decimal && operand is BoundConstant { NumericText: { } digits }
              && TryDecimalLiteral(digits, out var exact))
            operand = BoundExprs.Constant(SqlValue.Decimal(exact));
          // CAST applies its own conversion to the bound value. Typing a parameter as
          // the target here would first force it through lossless storage conversion.
          operand = Settle(operand);
          if (operand.Type == target && !sized && maxLength < 0)
            return operand;
          if (operand.Type == SqlType.Null && operand is BoundConstant)
            return BoundExprs.Constant(SqlValue.NullOf(target));
          var cast = new BoundCast
          {
            Operand = operand, Type = target, DecimalPrecision = sized ? precision : -1, DecimalScale = sized ? scale : -1,
            MaxLength = maxLength,
          };
          if (target == SqlType.Text)
          {
            cast.Collation = operand.Collation;
            cast.ExplicitCollation = operand.ExplicitCollation;
          }
          return Fold(cast);
        }
      case CollateExpr c:
        return BindExpr(c.Operand, scope, mode).WithCollation(ParseCollation(c.Collation));
      case FunctionExpr f:
        return BindFunction(f, scope, mode);
      case ExistsExpr e:
        {
          var sub = BindSubquery(e.Query, scope, SubqueryKind.Exists);
          sub.Plan = ForExists(sub.Plan);
          sub.Not = e.Not;
          sub.Type = SqlType.Boolean;
          return sub;
        }
      case SubqueryExpr s:
        {
          var sub = BindSubquery(s.Query, scope, SubqueryKind.Scalar);
          var output = SingleOutput(sub.Plan);
          sub.Type = output.Type;
          sub.Collation = output.Collation;
          return sub;
        }
      case RaiseExpr raise:
        {
          var message = raise.Message == null ? BoundExprs.Constant(SqlValue.Text("")) : ToText(BindExpr(raise.Message, scope, mode));
          var action = raise.Action;
          return new BoundFunction
          {
            Function = new ScalarFunction
            {
              Name = "raise",
              ReturnType = SqlType.Null,
              ArgumentTypes = [SqlType.Text],
              PropagatesNull = false,
              Deterministic = false,
              Invoke = (a, _) => throw new Execution.TriggerRaiseException(action, a[0].IsNull ? "" : a[0].TextValue),
            },
            Arguments = [message],
            Type = SqlType.Null,
          };
        }
      case RowValueExpr r:
        if (r.Items.Count == 1)
          return BindExpr(r.Items[0], scope, mode);
        throw ZoneTreeSqlException.Error("row value misused");
      default:
        throw ZoneTreeSqlException.Error($"unsupported expression: {expr.GetType().Name}");
    }
  }

  // EXISTS observes only whether a row remains after LIMIT and OFFSET.
  // Keep the keys of operations whose comparisons can affect that answer.
  static LogicalNode ForExists(LogicalNode node, bool countMatters = false)
  {
    SqlDepth.EnsureStack();
    switch (node)
    {
      case LogicalLimit limit:
        var skips = limit.Offset != null && limit.Offset is not BoundConstant { Value.IsNull: false, Value.Int64: <= 0 };
        limit.Input = ForExists(limit.Input, countMatters || skips);
        limit.Columns = limit.Input.Columns;
        return limit;
      case LogicalSort sort:
        return ForExists(sort.Input, countMatters);
      case LogicalTrim trim:
        return ForExists(trim.Input, countMatters);
      case LogicalDistinct distinct when !countMatters:
        return ForExists(distinct.Input);
      case LogicalSetOperation { Operator: CompoundOperator.UnionAll } set:
        set.Left = ForExists(set.Left, countMatters);
        set.Right = ForExists(set.Right, countMatters);
        set.Columns = set.Left.Columns;
        return set;
      case LogicalValues values:
        // A VALUES arm of a compound SELECT has no projection of its own.
        foreach (var row in values.Rows)
          row.Clear();
        values.Columns = [];
        break;
      case LogicalProject project:
        // Includes the conversion projection used to unify UNION ALL arms.
        return ForExists(project.Input, countMatters);
    }
    return new LogicalProject
    {
      Input = node,
      Expressions = [BoundExprs.Constant(SqlValue.Integer(1))],
      Columns = [new OutputColumn("1", SqlType.Integer)],
    };
  }

  BoundSubquery BindSubquery(SelectQuery query, Scope scope, SubqueryKind kind)
  {
    var before = OuterHits(scope);
    var reads = returningTargetReads;
    var (plan, _) = BindQuery(query, scope);
    return new BoundSubquery
    {
      Kind = kind,
      Plan = plan,
      Correlated = OuterHits(scope) != before,
      ReadsReturningTarget = returningTargetReads != reads,
    };
  }

  static int OuterHits(Scope scope)
  {
    var total = 0;
    for (var s = scope; s != null; s = s.Parent)
      total += s.OuterHits;
    return total;
  }

  static BoundExpr BindLiteral(LiteralExpr lit)
  {
    switch (lit.Kind)
    {
      case LiteralKind.Null:
        return BoundExprs.Constant(SqlValue.Null);
      case LiteralKind.Integer:
        return BoundExprs.Constant(SqlValue.Integer(lit.Integer));
      case LiteralKind.Real:
        return new BoundConstant { Value = SqlValue.Real(lit.Real), Type = SqlType.Real, NumericText = lit.Text };
      case LiteralKind.String:
        return new BoundConstant { Value = SqlValue.Text(lit.Text), Type = SqlType.Text, IsLiteral = true };
      case LiteralKind.Blob:
        return new BoundConstant { Value = SqlValue.Blob(lit.Blob), Type = SqlType.Blob, IsLiteral = true };
      case LiteralKind.True:
        return BoundExprs.Constant(SqlValue.Boolean(true));
      case LiteralKind.False:
        return BoundExprs.Constant(SqlValue.Boolean(false));
      case LiteralKind.CurrentDate:
        return new BoundFunction { Function = Functions.Resolve("date", []), Type = SqlType.Text };
      case LiteralKind.CurrentTime:
        return new BoundFunction { Function = Functions.Resolve("time", []), Type = SqlType.Text };
      case LiteralKind.CurrentTimestamp:
        return new BoundFunction { Function = Functions.Resolve("datetime", []), Type = SqlType.Text };
      default:
        throw ZoneTreeSqlException.Error("unsupported literal");
    }
  }

  BoundParameter BindParameter(ParameterExpr p)
  {
    var index = p.Index - 1;
    if (index < 0)
      throw ZoneTreeSqlException.Error("invalid parameter index");
    if (index >= parameterTypes.Length)
    {
      var length = Math.Max(index + 1, parameterTypes.Length * 2);
      Array.Resize(ref parameterTypes, length);
      Array.Resize(ref contextTypes, length);
    }
    parameterCount = Math.Max(parameterCount, index + 1);
    // Each occurrence binds as it would alone: its context types it, or its value does.
    return new BoundParameter { Index = index };
  }

  /// <summary>The type of the value bound to a parameter slot when the statement was planned, or NULL.</summary>
  SqlType Hint(int slot) => slot < parameterHints.Length ? parameterHints[slot].Type : SqlType.Null;

  /// <summary>The type a binding again fixed for a parameter slot (<see cref="FixTypes"/>), or NULL.</summary>
  SqlType Fixed(int slot) => fixedTypes != null && slot < fixedTypes.Length ? fixedTypes[slot] : SqlType.Null;

  /// <summary>
  /// An untyped parameter occurrence takes the type of its value, as a literal of that type would have it. It
  /// counts as hinted even without a value, which leaves it untyped: a statement planned so plans again when a
  /// value comes.
  /// </summary>
  /// <param name="e">The expression.</param>
  /// <param name="context">
  /// The caller types the expression right after (<see cref="Coerce"/>): the value's type only guides the
  /// type it picks. Otherwise the occurrence keeps its value's type, which it gives the parameter when the
  /// binding ends, unless a context types it first (<see cref="EndOccurrences"/>).
  /// </param>
  BoundExpr Settle(BoundExpr e, bool context = false)
  {
    if (e is not BoundParameter { Type: SqlType.Null } p)
      return e;
    var slot = p.Index;
    hinted.Add(slot);
    var hint = Hint(slot);
    if (hint == SqlType.Null)
      return e;
    if (context)
      return p.WithType(hint);
    // Binding again, the occurrence has the parameter's fixed type, so no occurrence reads the value as another:
    // its value's type, or the type its contexts agreed on, this occurrence's own context included.
    var fixedType = Fixed(slot);
    var typed = p.WithType(fixedType != SqlType.Null ? fixedType : hint);
    if (fixedType == SqlType.Null)
      (valueTyped ??= []).Add(typed);
    return typed;
  }

  /// <summary>
  /// A result column, or a VALUES column of parameters and NULLs alone, gives a parameter no type: it takes the
  /// type a context gives another occurrence, and while none has, the type of its value, as in SQLite.
  /// </summary>
  BoundExpr SettleResult(BoundExpr e)
  {
    if (e is not BoundParameter { Type: SqlType.Null } p)
      return e;
    var slot = p.Index;
    var type = parameterTypes[slot];
    if (type == SqlType.Null)
    {
      hinted.Add(slot);
      type = Hint(slot);
      if (type == SqlType.Null)
        return e;
      parameterTypes[slot] = type;
    }
    return p.WithType(type);
  }

  /// <summary>
  /// Gives a parameter's occurrence the type its context needs. A parameter whose type a binding again fixed
  /// (<see cref="FixTypes"/>) keeps it: the occurrence converts it to the context's type, as the value
  /// converts when the parameter has that type.
  /// </summary>
  BoundExpr TypeParameter(BoundParameter p, SqlType target)
  {
    var slot = p.Index;
    var fixedType = Fixed(slot);
    if (fixedType != SqlType.Null)
    {
      BoundExpr typed = p.Type == fixedType ? p : p.WithType(fixedType);
      return fixedType == target ? typed : new BoundCast { Operand = typed, Type = target, Implicit = true, Collation = p.Collation, ExplicitCollation = p.ExplicitCollation };
    }
    // An occurrence that took its value's type takes its context's instead.
    valueTyped?.Remove(p);
    GiveType(slot, target);
    return p.Type == target ? p : p.WithType(target);
  }

  /// <summary>
  /// A context gives a parameter a type. When another context gave it another type, or a result column took
  /// another, the statement binds again (<see cref="FixTypes"/>).
  /// </summary>
  void GiveType(int slot, SqlType type)
  {
    var first = contextTypes[slot];
    if (first == SqlType.Null)
      contextTypes[slot] = type;
    else if (first != type)
      (conflicts ??= []).Add(slot);
    var taken = parameterTypes[slot];
    if (taken != SqlType.Null && taken != type)
      (retyped ??= []).Add(slot);
    parameterTypes[slot] = type;
  }

  /// <summary>Each occurrence that kept its value's type gives its parameter that type, as a context does.</summary>
  void EndOccurrences()
  {
    if (valueTyped == null)
      return;
    foreach (var p in valueTyped)
      GiveType(p.Index, p.Type);
    valueTyped = null;
  }

  /// <summary>
  /// Fixes the types of the parameters whose occurrences took different types, for the binding again; the
  /// others bind again as before. Where a parameter's contexts agree, it has their type, and a result column
  /// takes it too. Where they disagree, it keeps its value's type and each occurrence converts the value to
  /// its context's, as it would convert alone; a statement planned so plans again for a value of another
  /// type. Without a value, which is NULL then, it has the first context's type. With none to fix, as when only
  /// a recursive CTE's types widened, every parameter binds again as before.
  /// </summary>
  void FixTypes()
  {
    if (fixedTypes == null || fixedTypes.Length < parameterTypes.Length)
      Array.Resize(ref fixedTypes, parameterTypes.Length);
    if (retyped != null)
    {
      foreach (var slot in retyped)
      {
        var type = contextTypes[slot];
        if (conflicts != null && conflicts.Contains(slot))
        {
          hinted.Add(slot);
          var hint = Hint(slot);
          if (hint != SqlType.Null)
            type = hint;
        }
        fixedTypes[slot] = type;
      }
    }
    fixedTypes.CopyTo(parameterTypes, 0);
    Array.Clear(contextTypes);
    conflicts = null;
    retyped = null;
    parameterCount = 0;
  }

  BoundExpr BindUnary(UnaryExpr u, Scope scope, ExprMode mode)
  {
    var operand = BindExpr(u.Operand, scope, mode);
    switch (u.Operator)
    {
      case UnaryOperator.Plus:
        return Settle(operand);
      case UnaryOperator.Negate:
        {
          operand = Settle(operand);
          if (operand is BoundConstant { IsLiteral: true } lit && lit.Type == SqlType.Text)
            operand = Coerce(operand, SqlType.Real);
          if (operand.Type == SqlType.Boolean)
            operand = Coerce(operand, SqlType.Integer);
          if (operand.Type == SqlType.Null)
            return operand is BoundParameter ? new BoundUnary { Op = UnaryOp.Negate, Operand = Coerce(operand, SqlType.Integer), Type = SqlType.Integer } : operand;
          if (!operand.Type.IsNumeric())
            throw ZoneTreeSqlException.Error($"cannot negate a {operand.Type.DeclaredName()} value");
          var negated = Fold(new BoundUnary { Op = UnaryOp.Negate, Operand = operand, Type = operand.Type });
          // -1.5 stays an exact literal for DECIMAL.
          if (operand is BoundConstant { NumericText: { } digits } && negated is BoundConstant folded)
            folded.NumericText = digits.StartsWith('-') ? digits[1..] : "-" + digits;
          return negated;
        }
      case UnaryOperator.Not:
        return Not(ToCondition(operand));
      case UnaryOperator.BitwiseNot:
        return Fold(new BoundUnary { Op = UnaryOp.BitwiseNot, Operand = Coerce(operand, SqlType.Integer), Type = SqlType.Integer });
      default:
        throw ZoneTreeSqlException.Error("unsupported unary operator");
    }
  }

  BoundExpr Not(BoundExpr e) => Fold(new BoundUnary { Op = UnaryOp.Not, Operand = ToCondition(e), Type = SqlType.Boolean });

  BoundExpr BindBinary(BinaryExpr b, Scope scope, ExprMode mode)
  {
    var left = BindExpr(b.Left, scope, mode);
    var right = BindExpr(b.Right, scope, mode);
    switch (b.Operator)
    {
      case BinaryOperator.And:
        return Fold(new BoundBinary { Op = BinaryOp.And, Left = ToCondition(left), Right = ToCondition(right), Type = SqlType.Boolean });
      case BinaryOperator.Or:
        return Fold(new BoundBinary { Op = BinaryOp.Or, Left = ToCondition(left), Right = ToCondition(right), Type = SqlType.Boolean });
      case BinaryOperator.Concat:
        return Concatenate(Settle(left), Settle(right));
      case BinaryOperator.Add:
        return Arithmetic(BinaryOp.Add, left, right);
      case BinaryOperator.Subtract:
        return Arithmetic(BinaryOp.Subtract, left, right);
      case BinaryOperator.Multiply:
        return Arithmetic(BinaryOp.Multiply, left, right);
      case BinaryOperator.Divide:
        return Arithmetic(BinaryOp.Divide, left, right);
      case BinaryOperator.Modulo:
        return Arithmetic(BinaryOp.Modulo, left, right);
      case BinaryOperator.BitwiseAnd:
        return Fold(new BoundBinary { Op = BinaryOp.BitwiseAnd, Left = Coerce(left, SqlType.Integer), Right = Coerce(right, SqlType.Integer), Type = SqlType.Integer });
      case BinaryOperator.BitwiseOr:
        return Fold(new BoundBinary { Op = BinaryOp.BitwiseOr, Left = Coerce(left, SqlType.Integer), Right = Coerce(right, SqlType.Integer), Type = SqlType.Integer });
      case BinaryOperator.ShiftLeft:
        return Fold(new BoundBinary { Op = BinaryOp.ShiftLeft, Left = Coerce(left, SqlType.Integer), Right = Coerce(right, SqlType.Integer), Type = SqlType.Integer });
      case BinaryOperator.ShiftRight:
        return Fold(new BoundBinary { Op = BinaryOp.ShiftRight, Left = Coerce(left, SqlType.Integer), Right = Coerce(right, SqlType.Integer), Type = SqlType.Integer });
      case BinaryOperator.Equal:
        return Compare(BinaryOp.Equal, left, right);
      case BinaryOperator.NotEqual:
        return Compare(BinaryOp.NotEqual, left, right);
      case BinaryOperator.Less:
        return Compare(BinaryOp.Less, left, right);
      case BinaryOperator.LessOrEqual:
        return Compare(BinaryOp.LessOrEqual, left, right);
      case BinaryOperator.Greater:
        return Compare(BinaryOp.Greater, left, right);
      case BinaryOperator.GreaterOrEqual:
        return Compare(BinaryOp.GreaterOrEqual, left, right);
      case BinaryOperator.Is:
      case BinaryOperator.IsNot:
        // Only a literal TRUE or FALSE on the right selects the truth test.
        // Retain IS comparison for its two-valued NULL semantics.
        var rhs = b.Right;
        while (rhs is CollateExpr collate)
          rhs = collate.Operand;
        if (rhs is LiteralExpr { Kind: LiteralKind.True or LiteralKind.False })
          left = ToCondition(left);
        return Compare(b.Operator == BinaryOperator.Is ? BinaryOp.Is : BinaryOp.IsNot, left, right);
      case BinaryOperator.JsonExtract:
        return JsonOperator("->", left, right);
      case BinaryOperator.JsonExtractText:
        return JsonOperator("->>", left, right);
      default:
        throw ZoneTreeSqlException.Error("unsupported binary operator");
    }
  }

  BoundExpr Concatenate(BoundExpr left, BoundExpr right)
  {
    if (left.Type == SqlType.Blob && right.Type == SqlType.Blob)
      return Fold(new BoundBinary { Op = BinaryOp.Concat, Left = left, Right = right, Type = SqlType.Blob });
    var concat = new BoundBinary { Op = BinaryOp.Concat, Left = ToText(left), Right = ToText(right), Type = SqlType.Text };
    concat.InheritCollation(left);
    concat.InheritCollation(right);
    return Fold(concat);
  }

  BoundExpr Arithmetic(BinaryOp op, BoundExpr left, BoundExpr right)
  {
    left = Settle(left, context: true);
    right = Settle(right, context: true);
    // As in SQL Server, the types decide: + joins two texts, which no other arithmetic operator applies to.
    if (left.Type is SqlType.Text or SqlType.Null && right.Type is SqlType.Text or SqlType.Null &&
        (left.Type == SqlType.Text || right.Type == SqlType.Text))
    {
      if (op != BinaryOp.Add)
        throw ZoneTreeSqlException.Error($"cannot apply {op.Symbol()} to {left.Type.DeclaredName()} and {right.Type.DeclaredName()}");
      return Concatenate(left, right);
    }
    // A text literal beside a number adapts to it, as an untyped literal.
    left = NumericLiteral(left, right);
    right = NumericLiteral(right, left);
    var lt = left.Type == SqlType.Boolean ? SqlType.Integer : left.Type;
    var rt = right.Type == SqlType.Boolean ? SqlType.Integer : right.Type;
    SqlType type;
    if (lt == SqlType.Null && rt == SqlType.Null)
      type = SqlType.Integer;
    else if (lt == SqlType.Null)
      type = rt;
    else if (rt == SqlType.Null)
      type = lt;
    else
      type = Conversions.CommonNumericType(lt, rt);
    if (!type.IsNumeric())
      throw ZoneTreeSqlException.Error($"cannot apply {op.Symbol()} to {left.Type.DeclaredName()} and {right.Type.DeclaredName()}");
    return Fold(new BoundBinary { Op = op, Left = Coerce(left, type), Right = Coerce(right, type), Type = type });
  }

  static BoundExpr NumericLiteral(BoundExpr e, BoundExpr other)
  {
    if (e is BoundConstant { IsLiteral: true } c && c.Type == SqlType.Text)
    {
      if (TryNumber(c, out var number))
        return number;
      if (other.Type.IsNumeric())
        throw ZoneTreeSqlException.Error($"cannot convert '{c.Value.TextValue}' to a number");
    }
    return e;
  }

  /// <summary>A text literal that reads as a number, as that number. Parses the UTF-8 in place.</summary>
  static bool TryNumber(BoundConstant c, out BoundExpr number)
  {
    var text = c.Value.Bytes.Span;
    if (long.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
        CultureInfo.InvariantCulture, out var l))
      number = BoundExprs.Constant(SqlValue.Integer(l));
    else if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
      number = BoundExprs.Constant(SqlValue.Real(d));
    else
      number = null;
    return number != null;
  }

  /// <summary>CASE's function forms: the index of their first result argument, or -1 for any other function.</summary>
  static int ConditionalResults(string name) =>
      name.Length switch
      {
        3 when name.Equals("iif", StringComparison.OrdinalIgnoreCase) => 1,
        6 when name.Equals("ifnull", StringComparison.OrdinalIgnoreCase) => 0,
        8 when name.Equals("coalesce", StringComparison.OrdinalIgnoreCase) => 0,
        _ => -1,
      };

  /// <summary>
  /// Conditional results (CASE, COALESCE, IFNULL, IIF) that mix numbers with text literals reading as numbers take
  /// the number type, as in PostgreSQL, SQL Server and strict SQLite: CASE ... THEN n ELSE '7' END is an integer.
  /// Any other text among the results, a label or a text column, keeps them text.
  /// </summary>
  static bool NumericTextLiterals(List<BoundExpr> results, int start)
  {
    // Types only: results of one kind, all-text CASE labels most of all, parse nothing.
    var numeric = false;
    var literals = false;
    for (var i = start; i < results.Count; ++i)
    {
      var result = results[i];
      if (result.Type.IsNumeric())
        numeric = true;
      else if (result.Type == SqlType.Text)
      {
        if (result is not BoundConstant { IsLiteral: true })
          return false;
        literals = true;
      }
    }
    if (!numeric || !literals)
      return false;
    // Each literal is parsed once. One that reads as no number keeps the results text, so none changes.
    var numbers = new BoundExpr[results.Count];
    for (var i = start; i < results.Count; ++i)
    {
      if (results[i] is BoundConstant { IsLiteral: true, Type: SqlType.Text } literal && !TryNumber(literal, out numbers[i]))
        return false;
    }
    for (var i = start; i < results.Count; ++i)
    {
      if (numbers[i] != null)
        results[i] = numbers[i];
    }
    return true;
  }

  BoundExpr BindBetween(BetweenExpr b, Scope scope, ExprMode mode)
  {
    var operand = BindExpr(b.Operand, scope, mode);
    var low = BindExpr(b.Low, scope, mode);
    var high = BindExpr(b.High, scope, mode);
    // Keep ordinary ranges as independent terms for seeks and range kernels.
    var value = operand;
    if (operand is not (BoundColumn or BoundConstant or BoundParameter or BoundOuterColumn) &&
        BoundExprs.Any(operand, static x => x is BoundSubquery or BoundFunction { Function.Deterministic: false, Function.Stable: false }))
      value = new BoundBetweenValue
      {
        Type = operand.Type,
        Collation = operand.Collation,
        ExplicitCollation = operand.ExplicitCollation,
        Spells = Spelled(operand),
      };
    var both = BoundExprs.And(Compare(BinaryOp.GreaterOrEqual, value, low), Compare(BinaryOp.LessOrEqual, value, high));
    if (value != operand)
      both = new BoundBetween(operand, both) { Type = SqlType.Boolean };
    return b.Not ? Not(both) : both;
  }

  /// <summary>Binds a comparison without rounding an integer to the precision of a REAL.</summary>
  BoundExpr Compare(BinaryOp op, BoundExpr left, BoundExpr right)
  {
    left = Settle(left, context: true);
    right = Settle(right, context: true);
    if (Unmatchable(left, right) is { } outcome)
      return MismatchedComparison(op, left, right, outcome);
    if (Unmatchable(right, left) is { } flipped)
      return MismatchedComparison(op, right, left, -flipped);
    var type = ComparisonType(left, right);
    var collation = PickCollation(left, right);
    var leftType = type;
    var rightType = type;
    if ((left.Type, right.Type) is (SqlType.Integer, SqlType.Real) or (SqlType.Real, SqlType.Integer))
    {
      var real = left.Type == SqlType.Real ? left : right;
      var integer = left.Type == SqlType.Integer ? left : right;
      // An exactly representable parameter can still use a REAL seek.
      if (integer is not BoundParameter p || real is BoundParameter || parameterHints[p.Index].KeepInteger())
      {
        if (real is BoundConstant { Value.IsNull: false } r &&
            r.Value.Double is >= long.MinValue and < 9223372036854775808.0 &&
            Math.Truncate(r.Value.Double) == r.Value.Double)
        {
          var bound = BoundExprs.Constant(SqlValue.Integer((long)r.Value.Double));
          if (left.Type == SqlType.Real)
            left = bound;
          else
            right = bound;
          leftType = rightType = SqlType.Integer;
        }
        else if (integer is not BoundConstant i || !i.Value.IsNull && Comparison.IntegerReal(i.Value.Int64, i.Value.Int64) != 0)
        {
          leftType = left.Type;
          rightType = right.Type;
        }
      }
    }
    left = Coerce(left, leftType);
    right = Coerce(right, rightType);
    return Fold(new BoundBinary { Op = op, Left = left, Right = right, Type = SqlType.Boolean, Collation = collation });
  }

  /// <summary>
  /// A literal that cannot become the other side's type compares as SQLite compares values
  /// of different storage classes: numbers before text, text before blobs. Returns the sign
  /// of literal against other, or null when the literal converts.
  /// </summary>
  static int? Unmatchable(BoundExpr literal, BoundExpr other)
  {
    if (literal is not BoundConstant { IsLiteral: true } c || c.Value.IsNull)
      return null;
    var target = other.Type;
    if (target == SqlType.Null || target == c.Type || IsUntyped(other))
      return null;
    if (Conversions.TryConvertImplicit(c.Value, target, out _))
      return null;
    if (c.Type == SqlType.Text && target is SqlType.Integer or SqlType.Real or SqlType.Decimal or SqlType.Boolean or SqlType.Blob)
      return target == SqlType.Blob ? -1 : 1;
    if (c.Type == SqlType.Blob)
      return 1;
    return null;
  }

  /// <summary>The comparison of a value of another storage class: NULL when the other side is NULL, otherwise fixed.</summary>
  BoundExpr MismatchedComparison(BinaryOp op, BoundExpr literal, BoundExpr other, int sign)
  {
    var outcome = op switch
    {
      BinaryOp.Equal or BinaryOp.Is => false,
      BinaryOp.NotEqual or BinaryOp.IsNot => true,
      BinaryOp.Less => sign < 0,
      BinaryOp.LessOrEqual => sign <= 0,
      BinaryOp.Greater => sign > 0,
      _ => sign >= 0,
    };
    var constant = BoundExprs.Constant(SqlValue.Boolean(outcome));
    if (op is BinaryOp.Is or BinaryOp.IsNot)
      return constant;
    return new BoundCase
    {
      Whens = [new BoundIsNull { Operand = other, Type = SqlType.Boolean }],
      Thens = [BoundExprs.Constant(SqlValue.NullOf(SqlType.Boolean))],
      Else = constant,
      Type = SqlType.Boolean,
    };
  }

  static Collation PickCollation(BoundExpr left, BoundExpr right)
  {
    // An explicit COLLATE wins, then a column's collation (left first), then BINARY.
    if (left.ExplicitCollation)
      return left.Collation;
    if (right.ExplicitCollation)
      return right.Collation;
    if (left.HasColumnCollation || left.Collation != Collation.Binary)
      return left.Collation;
    return right.Collation;
  }

  SqlType ComparisonType(BoundExpr left, BoundExpr right)
  {
    var lt = left.Type;
    var rt = right.Type;
    if (lt == rt)
      return lt == SqlType.Null ? SqlType.Integer : lt;
    if (lt == SqlType.Null)
      return rt;
    if (rt == SqlType.Null)
      return lt;
    // Beside a date or time type, the text of date(), time() and datetime() compares as the type it spells.
    if (IsTemporal(lt) && Spelled(right) is var rightSpells && rightSpells != SqlType.Null)
      rt = rightSpells;
    else if (IsTemporal(rt) && Spelled(left) is var leftSpells && leftSpells != SqlType.Null)
      lt = leftSpells;
    if (lt == rt)
      return lt;
    var leftAdapts = IsUntyped(left);
    var rightAdapts = IsUntyped(right);
    var numeric = Conversions.CommonNumericType(lt, rt);
    if (numeric != SqlType.Null)
      return numeric;
    if (leftAdapts && !rightAdapts)
      return rt;
    if (rightAdapts && !leftAdapts)
      return lt;
    if (leftAdapts && rightAdapts)
      return lt == SqlType.Text ? rt : lt;
    if (lt is SqlType.Date or SqlType.Timestamp && rt is SqlType.Date or SqlType.Timestamp)
      return SqlType.Timestamp;
    throw ZoneTreeSqlException.Error($"cannot compare {lt.DeclaredName()} with {rt.DeclaredName()}; use CAST");
  }

  static bool IsUntyped(BoundExpr e) => e is BoundConstant { IsLiteral: true } || e is BoundParameter;

  static bool IsTemporal(SqlType t) => t is SqlType.Date or SqlType.Time or SqlType.Timestamp;

  /// <summary>
  /// The type the TEXT of date(), time() and datetime() spells (CURRENT_DATE, CURRENT_TIME and
  /// CURRENT_TIMESTAMP included): DATE, TIME or TIMESTAMP; Null for any other expression.
  /// </summary>
  static SqlType Spelled(BoundExpr e) => e switch
  {
    BoundFunction { Type: SqlType.Text } f => f.Function.Spells,
    BoundBetweenValue b => b.Spells,
    _ => SqlType.Null,
  };

  /// <summary>
  /// The types of expressions that take one type together, such as CASE results or COALESCE
  /// arguments: beside a date or time type, the text of date(), time() and datetime() counts as the
  /// type it spells.
  /// </summary>
  static SqlType[] TogetherTypes(IReadOnlyList<BoundExpr> e)
  {
    var types = new SqlType[e.Count];
    var temporal = false;
    for (var i = 0; i < e.Count; ++i)
    {
      types[i] = e[i].Type;
      temporal |= IsTemporal(types[i]);
    }
    if (temporal)
    {
      for (var i = 0; i < e.Count; ++i)
      {
        var spelled = Spelled(e[i]);
        if (spelled != SqlType.Null)
          types[i] = spelled;
      }
    }
    return types;
  }

  static OutputColumn SingleOutput(LogicalNode sub)
  {
    OutputColumn output = null;
    var count = 0;
    foreach (var column in sub.Columns)
    {
      if (column.Hidden)
        continue;
      output = column;
      ++count;
    }
    if (count != 1)
      throw ZoneTreeSqlException.Error($"sub-select returns {count} columns - expected 1");
    return output;
  }

  BoundExpr BindIn(InExpr i, Scope scope, ExprMode mode)
  {
    var operand = Settle(BindExpr(i.Operand, scope, mode));
    if (i.Subquery != null || i.Table != null)
    {
      var query = i.Subquery ?? new SelectQuery
      {
        Body = new SelectCore { Columns = [new ResultColumn { IsStar = true }], From = new TableReference { Name = i.Table } },
      };
      var sub = BindSubquery(query, scope, SubqueryKind.In);
      sub.Type = SqlType.Boolean;
      sub.Not = i.Not;
      var output = SingleOutput(sub.Plan);
      var projected = new BoundColumn
      {
        Type = output.Type, Collation = output.Collation, ExplicitCollation = output.ExplicitCollation,
      };
      if (Unmatchable(operand, projected) != null)
      {
        // The operand never equals a value of the subquery: IN is false, or NULL when the result holds a NULL.
        sub.Operand = BoundExprs.Constant(SqlValue.NullOf(output.Type));
        sub.NeverMatches = true;
        return sub;
      }
      var collation = PickCollation(operand, projected);
      var type = operand.Type == SqlType.Null ? projected.Type : projected.Type == SqlType.Null ? operand.Type : ComparisonType(operand, projected);
      operand = EqualityOperand(operand, type);
      if (output.Type != type && output.Type != SqlType.Null &&
          !(type == SqlType.Real && output.Type == SqlType.Integer))
      {
        sub.Plan = new LogicalProject
        {
          Input = sub.Plan,
          Expressions = [new BoundCast { Operand = new BoundColumn { Index = 0, Type = output.Type }, Type = type }],
          Columns = [output with { Type = type }],
        };
      }
      sub.Operand = operand;
      sub.Collation = collation;
      return sub;
    }
    if (i.Values is [ParameterExpr { IsList: true } list])
    {
      var parameter = BindParameter(list);
      hinted.Add(parameter.Index);
      var element = Hint(parameter.Index);
      if (element == SqlType.Null)
        element = operand.Type == SqlType.Null ? SqlType.Integer : operand.Type;
      if (operand.Type != SqlType.Null && operand.Type != element)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Mismatch,
            $"IN parameter {list.Index} contains {element.DeclaredName()} values, expected {operand.Type.DeclaredName()}. Use an explicit CAST.");
      operand = Coerce(operand, element);
      parameter.Type = element;
      return new BoundInList { Operand = operand, Values = [parameter], ListIndex = list.Index, Not = i.Not, Type = SqlType.Boolean, Collation = operand.Collation };
    }
    if (i.Values.Count == 0)
      return BoundExprs.Constant(SqlValue.Boolean(i.Not));
    // Choose one comparison for the whole list before pruning any literals.
    var values = new List<BoundExpr>(i.Values.Count);
    var listCollation = operand.Collation;
    var explicitItem = false;
    foreach (var item in i.Values)
    {
      var value = Settle(BindExpr(item, scope, mode));
      values.Add(value);
      if (!value.ExplicitCollation || operand.ExplicitCollation)
        continue;
      if (explicitItem && listCollation != value.Collation)
        throw ZoneTreeSqlException.Error("Conflicting collations in IN list. Specify COLLATE on the left operand.");
      listCollation = value.Collation;
      explicitItem = true;
    }
    // Values of another storage class never match: x IN (...) is then false, or NULL if a value is NULL.
    if (values.All(v => v.Type == SqlType.Null || Unmatchable(operand, v) != null || Unmatchable(v, operand) != null))
    {
      BoundExpr anyNull = null;
      foreach (var v in values)
        anyNull = anyNull == null ? new BoundIsNull { Operand = v, Type = SqlType.Boolean } : new BoundBinary { Op = BinaryOp.Or, Left = anyNull, Right = new BoundIsNull { Operand = v, Type = SqlType.Boolean }, Type = SqlType.Boolean };
      return Fold(new BoundCase
      {
        Whens = [new BoundIsNull { Operand = operand, Type = SqlType.Boolean }, anyNull],
        Thens = [BoundExprs.Constant(SqlValue.NullOf(SqlType.Boolean)), BoundExprs.Constant(SqlValue.NullOf(SqlType.Boolean))],
        Else = BoundExprs.Constant(SqlValue.Boolean(i.Not)),
        Type = SqlType.Boolean,
      });
    }
    // A non-matching literal is safe to drop. A non-matching expression
    // may still be NULL, which turns a miss (but never a hit) into NULL.
    BoundExpr nullableMiss = null;
    var combine = i.Not ? BinaryOp.And : BinaryOp.Or;
    values.RemoveAll(v =>
    {
      if (Unmatchable(v, operand) != null)
        return true;
      if (Unmatchable(operand, v) is not { } sign)
        return false;
      var test = MismatchedComparison(i.Not ? BinaryOp.NotEqual : BinaryOp.Equal, operand, v, sign);
      nullableMiss = nullableMiss == null ? test :
          new BoundBinary { Op = combine, Left = nullableMiss, Right = test, Type = SqlType.Boolean };
      return true;
    });
    var common = operand.Type;
    var typed = operand;
    foreach (var v in values)
    {
      if (common == SqlType.Null)
        (common, typed) = (v.Type, v);
      else if (v.Type != SqlType.Null && v.Type != common)
      {
        common = ComparisonType(typed, v);
        typed = new BoundColumn { Type = common };
      }
    }
    if (common == SqlType.Null)
      common = SqlType.Integer;
    var keepDecimals = NeedsExactDecimals(operand, values, common);
    operand = EqualityOperand(operand, common, keepDecimals);
    for (var index = 0; index < values.Count; ++index)
    {
      var element = EqualityOperand(values[index], common, keepDecimals);
      // One REAL can compare equal to several decimals, so it cannot
      // become a single DECIMAL seek key.
      if (element.Type != operand.Type && element is BoundConstant literal &&
          !(operand.Type == SqlType.Decimal && element.Type == SqlType.Real) &&
          Comparison.TryEqualityKey(literal.Value, operand.Type, out var key))
        element = BoundExprs.Constant(key);
      values[index] = element;
    }
    var matches = new BoundInList { Operand = operand, Values = values, Not = i.Not, Type = SqlType.Boolean, Collation = listCollation };
    return Fold(nullableMiss == null ? matches :
        new BoundBinary { Op = combine, Left = matches, Right = nullableMiss, Type = SqlType.Boolean });
  }

  // IN and simple CASE compare each alternative independently. Keep exact
  // pairs exact even when another arm is REAL. An all-REAL list can still
  // widen a decimal operand once and use the REAL set lookup.
  static bool NeedsExactDecimals(BoundExpr operand, List<BoundExpr> alternatives, SqlType common) =>
      common == SqlType.Real &&
      (operand.Type == SqlType.Integer && alternatives.Exists(static e => e.Type == SqlType.Decimal) ||
       operand.Type == SqlType.Decimal && alternatives.Exists(static e => e.Type is SqlType.Integer or SqlType.Decimal));

  BoundExpr EqualityOperand(BoundExpr value, SqlType common, bool keepDecimals = false)
  {
    // Both sides of an exact pair must keep their type, even if an
    // INTEGER parameter alone would fit in a REAL without rounding.
    if (keepDecimals && value.Type is SqlType.Integer or SqlType.Decimal)
      return Coerce(value, value.Type);
    if (common == SqlType.Real && value.Type == SqlType.Integer &&
        (value is not BoundParameter p || parameterHints[p.Index].KeepInteger()))
      return Coerce(value, SqlType.Integer);
    return Coerce(value, common);
  }

  BoundExpr BindCase(CaseExpr c, Scope scope, ExprMode mode)
  {
    // Folding a branch before its condition can execute an unused function.
    var previous = deferFolding;
    deferFolding = true;
    BoundExpr result;
    try
    {
      result = BindCaseBranches(c, scope, mode);
    }
    finally
    {
      deferFolding = previous;
    }
    return Fold(result);
  }

  BoundExpr BindCaseBranches(CaseExpr c, Scope scope, ExprMode mode)
  {
    var operand = c.Operand == null ? null : Settle(BindExpr(c.Operand, scope, mode));
    var whens = new List<BoundExpr>();
    var thens = new List<BoundExpr>();
    foreach (var (when, then) in c.Branches)
    {
      var w = BindExpr(when, scope, mode);
      whens.Add(operand == null ? ToCondition(w) : Settle(w));
      thens.Add(Settle(BindExpr(then, scope, mode)));
    }
    var otherwise = c.Else == null ? null : Settle(BindExpr(c.Else, scope, mode));
    var results = otherwise == null ? thens : [.. thens, otherwise];
    // Without an ELSE the results are the THEN list itself; with one, a converted literal is copied back.
    if (NumericTextLiterals(results, 0) && otherwise != null)
    {
      for (var i = 0; i < thens.Count; ++i)
        thens[i] = results[i];
      otherwise = results[^1];
    }
    var type = Functions.CommonType(TogetherTypes(results), allowText: true);
    Collation[] whenCollations = null;
    if (operand != null)
    {
      var compareType = operand.Type;
      var typed = operand;
      foreach (var w in whens)
      {
        if (compareType == SqlType.Null)
          (compareType, typed) = (w.Type, w);
        else if (w.Type != SqlType.Null && w.Type != compareType)
        {
          compareType = ComparisonType(typed, w);
          typed = new BoundColumn { Type = compareType };
        }
      }
      if (compareType == SqlType.Text)
      {
        whenCollations = new Collation[whens.Count];
        for (var i = 0; i < whens.Count; ++i)
          whenCollations[i] = PickCollation(operand, whens[i]);
      }
      var keepDecimals = NeedsExactDecimals(operand, whens, compareType);
      operand = EqualityOperand(operand, compareType, keepDecimals);
      for (var i = 0; i < whens.Count; ++i)
        whens[i] = EqualityOperand(whens[i], compareType, keepDecimals);
    }
    for (var i = 0; i < thens.Count; ++i)
      thens[i] = Coerce(thens[i], type);
    if (otherwise != null)
      otherwise = Coerce(otherwise, type);
    var result = new BoundCase { Operand = operand, Whens = whens, Thens = thens, Else = otherwise, Type = type, WhenCollations = whenCollations };
    if (type == SqlType.Text)
    {
      // The operand and WHEN collations govern comparisons only.
      for (var i = 0; i < thens.Count && !result.ExplicitCollation; ++i)
        result.InheritCollation(thens[i]);
      result.InheritCollation(otherwise);
    }
    return result;
  }

  /// <summary>The functions the application registered, or null when there are none.</summary>
  FunctionRegistry UserFunctions => !indexKey && (catalog?.Functions ?? rowFunctions) is { IsEmpty: false } r ? r : null;

  /// <summary>Whether a call is an aggregate's: a registered function's kind wins over a built-in's.</summary>
  bool IsAggregateCall(string name, int count)
  {
    if (UserFunctions is { } user)
    {
      if (user.IsAggregate(name, count))
        return true;
      if (user.HasScalar(name))
        return false;
    }
    return Aggregates.IsAggregate(name, count);
  }

  // Bind at the nearest level supplying input columns. A constant-only
  // aggregate, including COUNT(*), counts rows of its own query.
  static BoundOuterColumn MoveAggregate(BoundAggregate aggregate, Scope scope)
  {
    var depth = int.MaxValue;
    HashSet<BoundOuterColumn> nested = null;
    var nestedAggregate = int.MaxValue;
    if (BoundExprs.Any(aggregate, e =>
    {
      if (e is BoundOuterColumn outer)
        depth = Math.Min(depth, outer.Depth);
      if (e is BoundSubquery { Correlated: true } subquery)
      {
        // Count only dependencies that escape the scalar argument's own
        // query. Each reference keeps its depth within the argument.
        BoundExprs.VisitOuterColumns(subquery.Plan, 1, _ => depth = 0, beyond: (column, distance) =>
        {
          (nested ??= []).Add(column);
          depth = Math.Min(depth, distance);
          if (column.Lifted)
            nestedAggregate = Math.Min(nestedAggregate, distance);
        });
      }
      return e is BoundColumn || depth == 0;
    }) || depth == int.MaxValue)
      return null;

    var owner = scope;
    for (var i = 0; i < depth; ++i)
      owner = owner.Parent;
    if (!owner.CanAggregate || depth == nestedAggregate)
      throw ZoneTreeSqlException.Error($"misuse of aggregate function {aggregate.Function.Name}()");
    if (nested != null)
      foreach (var column in nested)
        column.Depth -= depth;

    BoundExpr Rebase(BoundExpr expression)
    {
      if (expression is BoundOuterColumn column)
      {
        if (column.Depth == depth)
          return new BoundColumn
          {
            Index = column.Index, Type = column.Type, Name = column.Name, Collation = column.Collation,
            ExplicitCollation = column.ExplicitCollation,
          };
        column.Depth -= depth;
        return column;
      }
      if (expression is BoundSubquery { Operand: not null } subquery)
        return subquery.WithOperand(Rebase(subquery.Operand));
      return MapChildren(expression, Rebase);
    }

    for (var i = 0; i < aggregate.Arguments.Count; ++i)
      aggregate.Arguments[i] = Rebase(aggregate.Arguments[i]);
    if (aggregate.Filter != null)
      aggregate.Filter = Rebase(aggregate.Filter);
    if (aggregate.OrderBy != null)
      foreach (var key in aggregate.OrderBy)
        key.Expression = Rebase(key.Expression);

    var pending = owner.OuterAggregates ??= [];
    var reference = new BoundOuterColumn
    {
      // Keep references distinct until the owner knows its grouped row layout.
      Depth = depth, Index = ~pending.Count, Lifted = true, Type = aggregate.Type,
      Collation = aggregate.Collation, ExplicitCollation = aggregate.ExplicitCollation,
      IsJson = aggregate.Function.WithJsonArguments != null,
    };
    pending.Add((aggregate, reference));
    return reference;
  }

  BoundExpr BindFunction(FunctionExpr f, Scope scope, ExprMode mode)
  {
    if (f.Over != null || f.OverName != null)
    {
      if (f.OrderBy != null)
        throw ZoneTreeSqlException.Error($"place ORDER BY in the OVER clause of {f.Name}()");
      return BindWindow(f, scope, mode);
    }
    // The parser represents f(*) and f() with the same empty argument list.
    // Resolve both by name and arity, including application registrations.
    if (IsAggregateCall(f.Name, f.Arguments.Count))
    {
      // An aggregate in an inner WHERE can still belong to an enclosing SELECT.
      var allowed = scope.CanAggregate;
      scope.CanAggregate = false;
      var args = BindArguments(f.Arguments, scope, ExprMode.Plain, f.Filter != null);
      var function = UserFunctions?.Aggregate(f.Name, args.Count) ?? Aggregates.Resolve(f.Name, args.Select(a => a.Type).ToArray());
      for (var i = 0; i < args.Count && i < function.ArgumentTypes.Length; ++i)
      {
        if (function.ArgumentTypes[i] != SqlType.Null)
          args[i] = Coerce(args[i], function.ArgumentTypes[i]);
      }
      function = WithJsonArguments(function, args);
      var filter = f.Filter == null ? null : ToCondition(BindExpr(f.Filter, scope, ExprMode.Plain));
      var aggregate = new BoundAggregate
      {
        Function = function,
        Arguments = function.IsCountStar ? [] : args,
        Distinct = f.Distinct,
        Filter = filter,
        OrderBy = f.OrderBy?.Select(t => new SortKey
        {
          Expression = f.Filter == null ? Settle(BindExpr(t.Expression, scope, ExprMode.Plain))
              : BindFilteredArgument(t.Expression, scope, ExprMode.Plain),
          Descending = t.Descending,
          Nulls = t.Nulls,
        }).ToList(),
        Type = function.ReturnType,
      };
      scope.CanAggregate = allowed;
      InheritFunctionCollation(aggregate, args);
      if (scope.ReadsOuter && MoveAggregate(aggregate, scope) is { } reference)
        return reference;
      if (mode == ExprMode.Plain)
        throw ZoneTreeSqlException.Error($"misuse of aggregate function {f.Name}()");
      return aggregate;
    }
    if (f.OrderBy != null)
      throw ZoneTreeSqlException.Error($"ORDER BY is only allowed in aggregate functions: {f.Name}");
    if (f.Distinct)
      throw ZoneTreeSqlException.Error($"DISTINCT is only allowed in aggregate functions: {f.Name}");
    if (f.Filter != null)
      throw ZoneTreeSqlException.Error($"FILTER is only allowed in aggregate functions: {f.Name}");
    var resolved = UserFunctions?.Scalar(f.Name, f.Arguments.Count);
    // Folding a deterministic call here could run an unused branch before
    // the conditional has even seen its test. Fold the whole call instead.
    var previous = deferFolding;
    if (resolved == null && Functions.IsConditional(f.Name))
      deferFolding = true;
    List<BoundExpr> arguments;
    try
    {
      arguments = BindArguments(f.Arguments, scope, mode);
      if (resolved == null && ConditionalResults(f.Name) is >= 0 and var first)
        NumericTextLiterals(arguments, first);
      if (resolved == null && f.Name.Equals("unixepoch", StringComparison.OrdinalIgnoreCase) &&
          CanReturnFractionalSeconds(arguments))
        resolved = DateTimeFunctions.FractionalUnixEpoch(TogetherTypes(arguments));
      resolved ??= Functions.Resolve(f.Name, TogetherTypes(arguments))
          ?? throw ZoneTreeSqlException.Error($"no such function: {f.Name}");
      for (var i = 0; i < arguments.Count; ++i)
      {
        var target = i < resolved.ArgumentTypes.Length ? resolved.ArgumentTypes[i] : SqlType.Null;
        if (i == 0 && resolved is { Registered: false, Name: "iif" })
          arguments[i] = ToCondition(arguments[i]);
        else if (target != SqlType.Null)
          arguments[i] = target == SqlType.Text ? ToText(arguments[i]) : Coerce(arguments[i], target);
      }
    }
    finally
    {
      deferFolding = previous;
    }
    if (resolved is { Registered: false, Name: "min" or "max" or "nullif" } && resolved.ArgumentTypes[0] == SqlType.Text)
    {
      // Unlike binary operators these functions take the first argument with
      // a collation, even a BINARY column before a later explicit COLLATE.
      foreach (var argument in arguments)
      {
        if (argument.Collation != Collation.Binary)
        {
          resolved = Functions.WithInputCollation(resolved, argument.Collation);
          break;
        }
        if (argument.ExplicitCollation || argument.HasColumnCollation)
          break;
      }
    }
    resolved = WithJsonArguments(resolved, arguments);
    var call = new BoundFunction { Function = resolved, Arguments = arguments, Type = resolved.ReturnType };
    InheritFunctionCollation(call, arguments);
    return Fold(call);
  }

  static bool CanReturnFractionalSeconds(List<BoundExpr> arguments)
  {
    for (var i = 0; i < arguments.Count; ++i)
    {
      if (arguments[i] is BoundConstant { Value: var value })
      {
        if (value.Type == SqlType.Text && !value.IsNull && DateTimeFunctions.IsSubsecond(value.TextValue.Trim()))
          return true;
      }
      else if (i > 0)
        return true;
    }
    return false;
  }

  // A column's default collation governs the input. Only an explicit
  // COLLATE in the arguments carries through to the function result.
  static void InheritFunctionCollation(BoundExpr result, List<BoundExpr> arguments)
  {
    if (result.Type == SqlType.Text)
      foreach (var argument in arguments)
        result.InheritCollation(argument);
  }

  /// <summary>Binds a function's arguments, each settled as an operand, in a loop: a call nests in a call with few frames.</summary>
  List<BoundExpr> BindArguments(List<Expr> arguments, Scope scope, ExprMode mode, bool filtered = false)
  {
    var bound = new List<BoundExpr>(arguments.Count);
    foreach (var a in arguments)
      bound.Add(filtered ? BindFilteredArgument(a, scope, mode) : Settle(BindExpr(a, scope, mode)));
    return bound;
  }

  // FILTER selects the input rows before evaluating arguments and local
  // ordering keys. Keep virtual reads in that expression, out of the scan.
  BoundExpr BindFilteredArgument(Expr argument, Scope scope, ExprMode mode)
  {
    var previous = deferFolding;
    deferFolding = true;
    try
    {
      return Settle(BindExpr(argument, scope, mode));
    }
    finally
    {
      deferFolding = previous;
    }
  }

  /// <summary>
  /// A JSON function whose arguments include JSON values, the results of JSON functions:
  /// those embed as JSON, not as strings, as SQLite's JSON subtype does.
  /// </summary>
  static ScalarFunction WithJsonArguments(ScalarFunction f, List<BoundExpr> arguments)
  {
    if (f.WithJsonArguments == null)
      return f;
    var flags = JsonArguments(f.Name, arguments);
    if (flags == null)
      return f;
    return new ScalarFunction
    {
      Name = f.Name,
      ReturnType = f.ReturnType,
      ArgumentTypes = f.ArgumentTypes,
      Deterministic = f.Deterministic,
      PropagatesNull = f.PropagatesNull,
      ProducesJson = f.ProducesJson,
      Invoke = f.WithJsonArguments(flags),
    };
  }

  static AggregateFunction WithJsonArguments(AggregateFunction function, List<BoundExpr> arguments)
  {
    if (function.WithJsonArguments == null || JsonArguments(function.Name, arguments) is not { } flags)
      return function;
    return new AggregateFunction
    {
      Name = function.Name,
      ReturnType = function.ReturnType,
      ArgumentTypes = function.ArgumentTypes,
      Mergeable = function.Mergeable,
      WithJsonArguments = function.WithJsonArguments,
      CreateState = function.WithJsonArguments(flags),
      TaggedArgument = Array.IndexOf(flags, JsonArgument.Conditional),
    };
  }

  static JsonArgument[] JsonArguments(string name, List<BoundExpr> arguments)
  {
    // Object labels, input documents and paths are never JSON value slots.
    var first = name switch
    {
      "json_object" or "json_group_object" => 1,
      "json_set" or "json_insert" or "json_replace" => 2,
      _ => 0,
    };
    JsonArgument[] flags = null;
    for (var i = first; i < arguments.Count; i += first == 0 ? 1 : 2)
    {
      var kind = JsonKind(arguments[i]);
      if (kind == JsonArgument.Plain)
        continue;
      (flags ??= new JsonArgument[arguments.Count])[i] = kind;
      if (kind == JsonArgument.Conditional)
        arguments[i] = TagJsonArms(arguments[i]);
    }
    return flags;
  }

  // A direct scalar SELECT can carry a JSON result. Stop at relational
  // boundaries so a private argument tag can never affect sorting or DISTINCT.
  static LogicalProject ScalarProjection(LogicalNode node) =>
      (node is LogicalLimit limit ? limit.Input : node) as LogicalProject;

  static JsonArgument JsonKind(BoundExpr e)
  {
    SqlDepth.EnsureStack();
    if (e is BoundFunction { Function.ProducesJson: true } or BoundConstant { IsJson: true } or BoundColumn { IsJson: true } or
        BoundOuterColumn { IsJson: true } or BoundAggregate { Function.WithJsonArguments: not null } or BoundWindow { Aggregate.WithJsonArguments: not null })
      return JsonArgument.Document;
    if (e.Type != SqlType.Text)
      return JsonArgument.Plain;
    if (e is BoundSubquery { Kind: SubqueryKind.Scalar } s && ScalarProjection(s.Plan) is { } projection)
      return JsonKind(projection.Expressions[0]);
    JsonArgument? kind = null;
    if (e is BoundCase c)
    {
      foreach (var arm in c.Thens)
        Include(arm);
      Include(c.Else);
    }
    else if (e is BoundFunction { Function: { Registered: false, Name: "iif" or "ifnull" or "coalesce" } } f)
    {
      for (var i = f.Function.Name == "iif" ? 1 : 0; i < f.Arguments.Count; ++i)
        Include(f.Arguments[i]);
    }
    return kind ?? JsonArgument.Plain;

    void Include(BoundExpr arm)
    {
      if (arm == null || arm is BoundConstant { Value.IsNull: true } || kind == JsonArgument.Conditional)
        return;
      var next = JsonKind(arm);
      kind = kind == null || kind == next ? next : JsonArgument.Conditional;
    }
  }

  static BoundExpr TagJsonArms(BoundExpr e)
  {
    SqlDepth.EnsureStack();
    if (e is BoundCase c)
    {
      for (var i = 0; i < c.Thens.Count; ++i)
        c.Thens[i] = TagJsonArms(c.Thens[i]);
      if (c.Else != null)
        c.Else = TagJsonArms(c.Else);
      return c;
    }
    if (e is BoundFunction { Function: { Registered: false, Name: "iif" or "ifnull" or "coalesce" } } f)
    {
      for (var i = f.Function.Name == "iif" ? 1 : 0; i < f.Arguments.Count; ++i)
        f.Arguments[i] = TagJsonArms(f.Arguments[i]);
      return f;
    }
    var kind = JsonKind(e);
    if (kind == JsonArgument.Conditional && e is BoundSubquery s)
    {
      var projection = ScalarProjection(s.Plan);
      projection.Expressions[0] = TagJsonArms(projection.Expressions[0]);
      return s;
    }
    return new BoundFunction { Function = Json.Tag(kind), Arguments = [e], Type = SqlType.Text };
  }

  /// <summary>x -> path and x ->> path: the JSON at a path, or its SQL value as TEXT.</summary>
  BoundExpr JsonOperator(string name, BoundExpr left, BoundExpr right)
  {
    left = Settle(left);
    right = Settle(right);
    if (left.Type is not (SqlType.Text or SqlType.Null))
      throw ZoneTreeSqlException.Error($"the left operand of {name} must be JSON text");
    var function = Functions.Resolve(name, [left.Type, right.Type]);
    var call = new BoundFunction { Function = function, Arguments = [left, right], Type = function.ReturnType };
    InheritFunctionCollation(call, call.Arguments);
    return Fold(call);
  }

  // ───────────────────────────── Windows ─────────────────────────────

  Dictionary<string, (WindowSpec Spec, int Levels)> namedWindows;

  static readonly HashSet<string> WindowOnly = new(StringComparer.OrdinalIgnoreCase)
  {
    "row_number", "rank", "dense_rank", "percent_rank", "cume_dist", "ntile",
    "lag", "lead", "first_value", "last_value", "nth_value",
  };

  // Resolve each chain once per SELECT. A negative level marks an active
  // definition, and a positive level records the depth of a resolved chain.
  Dictionary<string, (WindowSpec Spec, int Levels)> ResolveDefinitions(List<NamedWindow> definitions)
  {
    var windows = new Dictionary<string, (WindowSpec Spec, int Levels)>(StringComparer.OrdinalIgnoreCase);
    foreach (var window in definitions)
      if (!windows.TryAdd(window.Name, (window.Spec, 0)))
        throw ZoneTreeSqlException.Error($"duplicate window name: {window.Name}");
    foreach (var window in definitions)
      Resolve(window.Name);
    return windows;

    (WindowSpec Spec, int Levels) Resolve(string name)
    {
      if (!windows.TryGetValue(name, out var entry))
        throw ZoneTreeSqlException.Error($"no such window: {name}");
      if (entry.Levels < 0)
        throw ZoneTreeSqlException.Error($"circular window definition: {name}");
      if (entry.Levels > 0)
        return entry;
      Enter();
      var spec = entry.Spec;
      var levels = 1;
      if (spec.BaseName != null)
      {
        windows[name] = (spec, -1);
        var parent = Resolve(spec.BaseName);
        levels += parent.Levels;
        spec = ExtendWindow(parent.Spec, spec);
      }
      --depth;
      var reached = depth + levels;
      if (reached > SqlDepth.Max)
        throw SqlDepth.TooDeep();
      deepest = Math.Max(deepest, reached);
      return windows[name] = (spec, levels);
    }
  }

  WindowSpec ResolveWindow(WindowSpec spec, string name)
  {
    var reference = name ?? spec.BaseName;
    if (reference == null)
      return spec;
    if (namedWindows == null || !namedWindows.TryGetValue(reference, out var window))
      throw ZoneTreeSqlException.Error($"no such window: {reference}");
    // OVER name uses the frame directly. OVER (name ...) extends it.
    return name != null ? window.Spec : ExtendWindow(window.Spec, spec);
  }

  static WindowSpec ExtendWindow(WindowSpec baseSpec, WindowSpec spec)
  {
    if (spec.PartitionBy != null)
      throw ZoneTreeSqlException.Error($"cannot override PARTITION clause of window: {spec.BaseName}");
    if (baseSpec.OrderBy != null && spec.OrderBy != null)
      throw ZoneTreeSqlException.Error($"cannot override ORDER BY clause of window: {spec.BaseName}");
    if (baseSpec.Frame != null)
      throw ZoneTreeSqlException.Error($"cannot override frame specification of window: {spec.BaseName}");
    return new WindowSpec
    {
      PartitionBy = baseSpec.PartitionBy,
      OrderBy = spec.OrderBy ?? baseSpec.OrderBy,
      Frame = spec.Frame,
    };
  }

  BoundExpr BindFrameOffset(Expr expression, FrameUnit unit, SqlType orderType)
  {
    if (expression == null)
      return null;
    var offset = BindExpr(expression, new Scope(null), ExprMode.Plain);
    if (unit != FrameUnit.Range)
      return Coerce(offset, SqlType.Integer);
    offset = Settle(offset);
    if (offset.Type == SqlType.Null)
      return Coerce(offset, SqlType.Integer);
    if (!offset.Type.IsNumeric())
      throw ZoneTreeSqlException.Error("RANGE offset must be numeric");
    // Keep literal digits exact for a DECIMAL ordering key.
    return orderType == SqlType.Decimal && offset.Type == SqlType.Real ? Coerce(offset, SqlType.Decimal) : offset;
  }

  BoundExpr BindWindow(FunctionExpr f, Scope scope, ExprMode mode)
  {
    if (mode != ExprMode.AllowAggregatesAndWindows)
      throw ZoneTreeSqlException.Error($"misuse of window function {f.Name}()");
    if (f.Distinct)
      throw ZoneTreeSqlException.Error($"DISTINCT is not supported for window functions: {f.Name}");
    var windowOnly = WindowOnly.Contains(f.Name);
    if (f.Filter != null && windowOnly)
      throw ZoneTreeSqlException.Error($"FILTER is only allowed in aggregate functions: {f.Name}");
    var spec = ResolveWindow(f.Over, f.OverName);
    var name = f.Name.ToLowerInvariant();
    var window = new BoundWindow { Name = name };
    // Arguments may hold aggregates of the query (window over GROUP BY results).
    window.Arguments = BindArguments(f.Arguments, scope, ExprMode.AllowAggregates, f.Filter != null);
    window.PartitionBy = spec.PartitionBy?.Select(e => Settle(BindExpr(e, scope, ExprMode.AllowAggregates))).ToList() ?? [];
    window.OrderBy = spec.OrderBy?.Select(t => new SortKey
    {
      Expression = Settle(BindExpr(t.Expression, scope, ExprMode.AllowAggregates)),
      Descending = t.Descending,
      Nulls = t.Nulls,
    }).ToList() ?? [];
    if (f.Filter != null)
      window.Filter = ToCondition(BindExpr(f.Filter, scope, ExprMode.AllowAggregates));
    var frame = new BoundFrame();
    if (spec.Frame != null)
    {
      frame.Unit = spec.Frame.Unit;
      frame.StartKind = spec.Frame.StartBound.Kind;
      frame.EndKind = spec.Frame.EndBound?.Kind ?? FrameBoundKind.CurrentRow;
      // The grammar orders the bound categories. Two bounds of the same kind
      // may still describe an empty frame, e.g. 2 FOLLOWING AND 1 FOLLOWING.
      if (frame.StartKind == FrameBoundKind.UnboundedFollowing || frame.EndKind == FrameBoundKind.UnboundedPreceding ||
          frame.StartKind > frame.EndKind)
        throw ZoneTreeSqlException.Error("unsupported frame specification");
      if (frame.Unit == FrameUnit.Range && (spec.Frame.StartBound.Offset != null || spec.Frame.EndBound?.Offset != null) && window.OrderBy.Count != 1)
        throw ZoneTreeSqlException.Error("RANGE with offset PRECEDING/FOLLOWING requires exactly one ORDER BY term");
      // Ranking functions, lag and lead see the entire partition. Check
      // the frame's structure above, but never run its unused expressions.
      if (!windowOnly || name is "first_value" or "last_value" or "nth_value")
      {
        var orderType = window.OrderBy.Count == 1 ? window.OrderBy[0].Expression.Type : SqlType.Null;
        frame.StartOffset = BindFrameOffset(spec.Frame.StartBound.Offset, frame.Unit, orderType);
        frame.EndOffset = BindFrameOffset(spec.Frame.EndBound?.Offset, frame.Unit, orderType);
        frame.Exclude = spec.Frame.ExcludeClause;
      }
    }
    else if (window.OrderBy.Count == 0)
    {
      // Without ORDER BY every row of the partition is a peer: the frame is the partition.
      frame.EndKind = FrameBoundKind.UnboundedFollowing;
    }
    window.Frame = frame;
    if (windowOnly)
    {
      switch (name)
      {
        case "row_number":
        case "rank":
        case "dense_rank":
          Expect(0);
          window.Type = SqlType.Integer;
          break;
        case "ntile":
          Expect(1);
          window.Arguments[0] = Coerce(window.Arguments[0], SqlType.Integer);
          window.Type = SqlType.Integer;
          break;
        case "percent_rank":
        case "cume_dist":
          Expect(0);
          window.Type = SqlType.Real;
          break;
        case "lag":
        case "lead":
          if (window.Arguments.Count is < 1 or > 3)
            throw ZoneTreeSqlException.Error($"wrong number of arguments to function {name}()");
          if (window.Arguments.Count > 1)
            window.Arguments[1] = Coerce(window.Arguments[1], SqlType.Integer);
          window.Type = window.Arguments[0].Type;
          if (window.Arguments.Count > 2)
          {
            window.Type = Functions.CommonType([window.Arguments[0].Type, window.Arguments[2].Type]);
            window.Arguments[0] = Coerce(window.Arguments[0], window.Type);
            window.Arguments[2] = Coerce(window.Arguments[2], window.Type);
          }
          break;
        case "first_value":
        case "last_value":
          Expect(1);
          window.Type = window.Arguments[0].Type;
          break;
        case "nth_value":
          Expect(2);
          window.Arguments[1] = Coerce(window.Arguments[1], SqlType.Integer);
          window.Type = window.Arguments[0].Type;
          break;
      }
      InheritFunctionCollation(window, window.Arguments);
      return window;
    }
    if (!IsAggregateCall(f.Name, f.Arguments.Count))
      throw ZoneTreeSqlException.Error($"{f.Name}() may not be used as a window function");
    var aggregate = UserFunctions?.Aggregate(f.Name, window.Arguments.Count) ??
        Aggregates.Resolve(f.Name, window.Arguments.Select(a => a.Type).ToArray());
    for (var i = 0; i < window.Arguments.Count && i < aggregate.ArgumentTypes.Length; ++i)
    {
      if (aggregate.ArgumentTypes[i] != SqlType.Null)
        window.Arguments[i] = Coerce(window.Arguments[i], aggregate.ArgumentTypes[i]);
    }
    if (aggregate.IsCountStar)
      window.Arguments = [];
    window.Aggregate = WithJsonArguments(aggregate, window.Arguments);
    window.Type = aggregate.ReturnType;
    InheritFunctionCollation(window, window.Arguments);
    return window;

    void Expect(int n)
    {
      if (window.Arguments.Count != n)
        throw ZoneTreeSqlException.Error($"wrong number of arguments to function {name}()");
    }
  }

  static bool HasWindow(BoundExpr e) => BoundExprs.Any(e, x => x is BoundWindow);

  /// <summary>Replaces window calls with references to the window node's output columns.</summary>
  static BoundExpr ExtractWindows(BoundExpr e, List<BoundWindow> windows, int offset)
  {
    SqlDepth.EnsureStack();
    if (e == null)
      return null;
    if (e is BoundWindow w)
    {
      // ORDER BY binds a repeated call independently. Give it the selected
      // window's slot so DISTINCT can recognize the projected expression.
      var index = 0;
      while (index < windows.Count && !ExprEquals(windows[index], w))
        ++index;
      if (index == windows.Count)
        windows.Add(w);
      return new BoundColumn
      {
        Index = offset + index, Type = w.Type, Collation = w.Collation,
        ExplicitCollation = w.ExplicitCollation, IsJson = w.Aggregate?.WithJsonArguments != null,
      };
    }
    if (e is BoundSubquery s)
      return s.Operand == null ? s : s.WithOperand(ExtractWindows(s.Operand, windows, offset));
    return MapChildren(e, x => ExtractWindows(x, windows, offset));
  }

  // ───────────────────────────── Coercion ─────────────────────────────

  /// <summary>Makes a condition: BOOLEAN stays, numbers compare with zero.</summary>
  BoundExpr ToCondition(BoundExpr e)
  {
    e = Settle(e);
    if (e.Type == SqlType.Boolean)
      return e;
    if (e is BoundParameter { Type: SqlType.Null } p)
      return TypeParameter(p, SqlType.Boolean);
    if (e.Type == SqlType.Null)
      return BoundExprs.Constant(SqlValue.NullOf(SqlType.Boolean));
    return Fold(new BoundCast { Operand = e, Type = SqlType.Boolean, Collation = Collation.Binary, Truth = true });
  }

  BoundExpr ToText(BoundExpr e)
  {
    e = Settle(e);
    if (e.Type == SqlType.Text)
      return e;
    if (e is BoundParameter { Type: SqlType.Null } p)
      return TypeParameter(p, SqlType.Text);
    if (e.Type == SqlType.Null)
      return BoundExprs.Constant(SqlValue.NullOf(SqlType.Text));
    return Fold(new BoundCast { Operand = e, Type = SqlType.Text });
  }

  // Read the original digits for DECIMAL, before any rounding through a double.
  static bool TryDecimalLiteral(ReadOnlySpan<char> digits, out decimal value) =>
      decimal.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

  /// <summary>Bind a single dump literal directly to a parameter. Return false when the
  /// full parser and BindConstant must handle the literal or report a conversion error.</summary>
  internal static bool TryBindToken(ReadOnlySpan<char> sql, Token token, SqlType type, bool negative, out SqlValue value)
  {
    var text = sql.Slice(token.Start, token.Length);
    switch (token.Kind)
    {
      case TokenKind.Integer when long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n):
        return Conversions.TryConvertImplicit(SqlValue.Integer(negative ? -n : n), type, out value);
      case TokenKind.Integer when negative && text.SequenceEqual(Parser.MinInt64Magnitude):
        return Conversions.TryConvertImplicit(SqlValue.Integer(long.MinValue), type, out value);
      case TokenKind.Real when type == SqlType.Decimal && TryDecimalLiteral(text, out var exact):
        value = SqlValue.Decimal(negative ? -exact : exact);
        return true;
      case TokenKind.Real when type == SqlType.Real &&
          double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d):
        value = SqlValue.Real(negative ? -d : d);
        return true;
      case TokenKind.Identifier when token.Keyword == Keyword.Null:
        value = SqlValue.NullOf(type);
        return true;
      case TokenKind.String:
        var inner = text[1..^1];
        if (type == SqlType.Date && Conversions.TryParseDate(inner, out var date))
        {
          value = SqlValue.Date(date);
          return true;
        }
        if (type == SqlType.Timestamp && Conversions.TryParseTimestamp(inner, out var timestamp))
        {
          value = SqlValue.Timestamp(timestamp);
          return true;
        }
        if (type == SqlType.Text)
        {
          value = SqlValue.Text(Lexer.UnquoteStringUtf8(inner));
          return true;
        }
        break;
    }
    // Other forms and out-of-range numbers use the normal parser and binder.
    value = default;
    return false;
  }

  /// <summary>Binds a constant literal of a VALUES row to its target column.</summary>
  internal static BoundConstant BindConstant(LiteralExpr literal, SqlType target) =>
      CoerceConstant((BoundConstant)BindLiteral(literal), target);

  static BoundConstant CoerceConstant(BoundConstant c, SqlType target)
  {
    if (target == SqlType.Null || c.Type == target)
      return c;
    if (c.Value.IsNull)
      return BoundExprs.Constant(SqlValue.NullOf(target));
    if (target == SqlType.Decimal && c.NumericText != null && TryDecimalLiteral(c.NumericText, out var exact))
      return BoundExprs.Constant(SqlValue.Decimal(exact));
    if (Conversions.TryConvertImplicit(c.Value, target, out var converted))
      return BoundExprs.Constant(converted);
    throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.DataType,
        $"cannot convert {c.Value.Type.DeclaredName()} value {(c.Value.Type == SqlType.Text ? "'" + c.Value.TextValue + "'" : c.Value.ToString())} to {target.DeclaredName()}");
  }

  /// <summary>
  /// Converts an expression to a type: literals and parameters adapt, numbers widen,
  /// anything else is a type error.
  /// </summary>
  public BoundExpr Coerce(BoundExpr e, SqlType target)
  {
    if (e is BoundConstant c)
      return CoerceConstant(c, target);
    if (target == SqlType.Null)
      return e;
    // A parameter takes the type even when the occurrence has it: Settle may have only guided the choice.
    if (e is BoundParameter p)
      return TypeParameter(p, target);
    if (e.Type == target)
      return e;
    var source = e.Type;
    if (source == SqlType.Null)
      return new BoundCast { Operand = e, Type = target };
    // The text of date(), time() and datetime() becomes the type it spells, then converts as that type does.
    if (IsTemporal(target) && Spelled(e) is var spelled && spelled != SqlType.Null)
      return Coerce(new BoundCast { Operand = e, Type = spelled, Implicit = true, Collation = e.Collation, ExplicitCollation = e.ExplicitCollation }, target);
    var widening =
        (source == SqlType.Boolean && target is SqlType.Integer or SqlType.Real or SqlType.Decimal) ||
        (source == SqlType.Integer && target is SqlType.Real or SqlType.Decimal or SqlType.Boolean) ||
        (source == SqlType.Decimal && target == SqlType.Real) ||
        (source == SqlType.Real && target == SqlType.Decimal) ||
        (source == SqlType.Date && target == SqlType.Timestamp) ||
        target == SqlType.Text;
    if (widening)
      return Fold(new BoundCast { Operand = e, Type = target, Implicit = true, Collation = e.Collation, ExplicitCollation = e.ExplicitCollation });
    throw ZoneTreeSqlException.Error($"type mismatch: {source.DeclaredName()} where {target.DeclaredName()} is expected; use CAST");
  }

  /// <summary>Folds constant expressions: literals, parameters excluded.</summary>
  BoundExpr Fold(BoundExpr e)
  {
    // BindUnary keeps the exact digits of a signed decimal literal on its folded constant.
    if (deferFolding && e is not BoundUnary { Op: UnaryOp.Negate, Operand: BoundConstant })
      return e;
    if (!e.IsConstant || BoundExprs.Any(e, x => x is BoundParameter or BoundSubquery))
      return e;
    try
    {
      var kind = e.Type == SqlType.Text ? JsonKind(e) : JsonArgument.Plain;
      if (kind == JsonArgument.Conditional)
        return e;
      var value = ConstantEvaluator.Evaluate(e);
      return new BoundConstant
      {
        Value = value.IsNull ? SqlValue.NullOf(e.Type) : value,
        Type = e.Type,
        Collation = e.Collation,
        ExplicitCollation = e.ExplicitCollation,
        IsJson = kind == JsonArgument.Document,
      };
    }
    catch (ZoneTreeSqlException)
    {
      // Errors such as overflow surface when the statement runs, as SQLite reports them.
      return e;
    }
  }

  static Collation ParseCollation(string name)
  {
    if (!Collations.TryParse(name, out var c))
      throw ZoneTreeSqlException.Error($"no such collation sequence: {name}");
    return c;
  }

  public static SqlType ParseType(TypeName type, out int precision, out int scale)
  {
    precision = -1;
    scale = -1;
    if (type == null)
      return SqlType.Null;
    var name = type.Name;
    if (!SqlTypes.TryParse(name, out var t))
      throw ZoneTreeSqlException.Error($"unknown datatype: {name}");
    if (t == SqlType.Decimal && type.Arguments.Count > 0)
    {
      scale = 0;
      if (!int.TryParse(type.Arguments[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out precision) ||
          (type.Arguments.Count > 1 && !int.TryParse(type.Arguments[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out scale)))
        throw ZoneTreeSqlException.Error($"invalid precision or scale for {type.Name}");
      // Every NUMBER(p,s) we accept must fit in a decimal, including all p nines.
      if (name.Equals("NUMBER", StringComparison.OrdinalIgnoreCase) &&
          (precision is < 1 or > 28 || scale < 0 || scale > precision))
        throw ZoneTreeSqlException.Error("NUMBER requires precision 1 to 28 and scale 0 to precision");
    }
    if (t == SqlType.Timestamp && type.Arguments.Count > 0 &&
        (name.Equals("DATETIME2", StringComparison.OrdinalIgnoreCase) || name.Equals("DATETIME64", StringComparison.OrdinalIgnoreCase)) &&
        (type.Arguments.Count != 1 || !int.TryParse(type.Arguments[0], NumberStyles.None, CultureInfo.InvariantCulture, out var digits) || digits > 7))
      throw ZoneTreeSqlException.Error($"{type.Name} requires fractional precision 0 to 7");
    return t;
  }

  // ───────────────────────────── DML ─────────────────────────────

  /// <summary>
  /// The table a DML statement writes. A view is writable through its INSTEAD OF triggers
  /// for the event, and for UPDATE one that covers a column it sets: its stand-in table.
  /// </summary>
  TableDef WritableTable(ObjectName name, TriggerEvent ev, IEnumerable<string> setColumns = null)
  {
    var source = catalog.ForSchema(name.Schema);
    var table = source.FindTable(name.Name);
    if (table == null)
    {
      var view = source.FindView(name.Name);
      if (view != null)
      {
        var triggers = catalog.TriggersOf(view.ObjectId).Where(t => t.Time == TriggerTime.InsteadOf && t.Event == ev);
        if (setColumns != null)
          triggers = triggers.Where(t => t.UpdateColumns == null || t.UpdateColumns.Any(c => setColumns.Contains(c, StringComparer.OrdinalIgnoreCase)));
        if (!triggers.Any())
          throw ZoneTreeSqlException.Error($"cannot modify {name.Name} because it is a view");
        return ViewTable(view);
      }
      throw ZoneTreeSqlException.Error($"no such table: {name}");
    }
    Relations.Add(table);
    RecordTable(name, table, null);
    return table;
  }

  /// <summary>The rows of the views that DML statements of this binding write, by stand-in.</summary>
  readonly Dictionary<TableDef, LogicalNode> viewSources = [];

  /// <summary>
  /// A view's stand-in table for DML: the view's visible columns, no key and no storage.
  /// Its rows come from the view's query; triggers see them as OLD and NEW.
  /// </summary>
  internal TableDef ViewTable(ViewDef view)
  {
    var (plan, columns) = BindViewQuery(view);
    var renamed = view.Columns == null ? OutputColumn.UniqueNames(columns) : RenameColumns(columns, view.Columns, view.Name);
    var visible = Enumerable.Range(0, renamed.Count).Where(i => !renamed[i].Hidden).ToList();
    if (visible.Count != renamed.Count)
    {
      plan = new LogicalProject
      {
        Input = plan,
        Expressions = visible.Select(i => (BoundExpr)new BoundColumn { Index = i, Type = renamed[i].Type, Collation = renamed[i].Collation }).ToList(),
        Columns = visible.Select(i => renamed[i]).ToList(),
      };
    }
    var table = new TableDef
    {
      Name = view.Name,
      View = view,
      Temporary = view.Temporary,
      ObjectId = view.ObjectId,
      Columns = visible.Select((i, o) => new ColumnDef { Name = renamed[i].Name, Ordinal = o, ColumnId = o, Type = renamed[i].Type, Collation = renamed[i].Collation }).ToArray(),
      Key = [],
      IsRowidTable = false,
    };
    table.BuildLayout(0);
    viewSources[table] = plan;
    return table;
  }

  internal (LogicalNode Plan, List<OutputColumn> Columns) BindViewQuery(ViewDef view)
  {
    // A view can change independently of every table in its expanded plan.
    if (!view.Temporary)
      Relations.Add(view);
    // Stored views resolve in main, independent of the caller's TEMP tables
    // and CTEs. A temporary view can see both schemas.
    var saved = cteScopes.ToList();
    var outerCatalog = catalog;
    var outerView = currentView;
    cteScopes.Clear();
    if (!view.Temporary)
      catalog = catalog.Main ?? catalog;
    currentView = view;
    try
    {
      return BindQuery(view.Query, null);
    }
    finally
    {
      currentView = outerView;
      catalog = outerCatalog;
      cteScopes.AddRange(saved);
    }
  }

  BoundInsert BindInsert(InsertStatement s)
  {
    var table = WritableTable(s.Table, TriggerEvent.Insert);
    if (table.View != null && s.Upserts.Count > 0)
      throw ZoneTreeSqlException.Error("cannot UPSERT a view");
    int[] targets;
    if (s.Columns != null)
    {
      targets = new int[s.Columns.Count];
      for (var i = 0; i < s.Columns.Count; ++i)
      {
        var name = s.Columns[i];
        var column = table.FindColumn(name);
        if (column == null && table.IsRowidTable && name.ToLowerInvariant() is "rowid" or "oid" or "_rowid_")
        {
          if (table.RowidColumn < 0)
          {
            if (Array.IndexOf(targets, table.Columns.Length, 0, i) >= 0)
              throw ZoneTreeSqlException.Error("column rowid specified more than once");
            targets[i] = table.Columns.Length;
            continue;
          }
          column = table.Columns[table.RowidColumn];
        }
        if (column == null)
          throw ZoneTreeSqlException.Error($"table {table.Name} has no column named {name}");
        if (column.Generated != null)
          throw ZoneTreeSqlException.Error($"cannot INSERT into generated column \"{column.Name}\"");
        if (Array.IndexOf(targets, column.Ordinal, 0, i) >= 0)
          throw ZoneTreeSqlException.Error($"column {column.Name} specified more than once");
        targets[i] = column.Ordinal;
      }
    }
    else
      targets = table.Columns.Where(c => c.Generated == null).Select(c => c.Ordinal).ToArray();

    SqlType TargetType(int ordinal) => ordinal == table.Columns.Length ? SqlType.Integer : table.Columns[ordinal].Type;

    LogicalNode source;
    if (s.DefaultValues)
    {
      targets = [];
      source = new LogicalValues { Rows = [[]], Columns = [] };
    }
    else if (s.Values != null)
    {
      foreach (var row in s.Values)
      {
        if (row.Count != targets.Length)
          throw ZoneTreeSqlException.Error(s.Columns == null
              ? $"table {table.Name} has {targets.Length} columns but {row.Count} values were supplied"
              : $"{row.Count} values for {targets.Length} columns");
      }
      source = BindValues(s.Values, rootScope, targets.Select(TargetType).ToArray());
    }
    else
    {
      var (plan, columns) = BindQuery(s.Select, rootScope);
      var visible = columns.Count(c => !c.Hidden);
      if (visible != targets.Length)
        throw ZoneTreeSqlException.Error(s.Columns == null
            ? $"table {table.Name} has {targets.Length} columns but {visible} values were supplied"
            : $"{visible} values for {targets.Length} columns");
      var exprs = new List<BoundExpr>();
      var needProject = false;
      for (var i = 0; i < targets.Length; ++i)
      {
        var t = TargetType(targets[i]);
        BoundExpr col = new BoundColumn { Index = i, Type = columns[i].Type };
        if (columns[i].Type != t)
        {
          needProject = true;
          col = columns[i].Type == SqlType.Null ? BoundExprs.Constant(SqlValue.NullOf(t)) : StoreConversion(col, t);
        }
        exprs.Add(col);
      }
      source = needProject
          ? new LogicalProject { Input = plan, Expressions = exprs, Columns = targets.Select((o, i) => new OutputColumn("c" + i, TargetType(o))).ToList() }
          : plan;
    }

    var defaults = new BoundExpr[table.Columns.Length];
    foreach (var c in table.Columns)
    {
      // An omitted INTEGER PRIMARY KEY alias receives an allocated rowid.
      // Its declared default remains in the schema but never runs on INSERT.
      if (c.Default != null && c.Ordinal != table.RowidColumn)
        defaults[c.Ordinal] = Coerce(BindExpr(c.Default, new Scope(null), ExprMode.Plain), c.Type);
    }

    var insert = new BoundInsert
    {
      Table = table,
      TargetOrdinals = targets,
      Source = source,
      Action = s.IsReplace ? ConflictAction.Replace : s.OrAction,
      Defaults = defaults,
      Returning = BindReturning(s.Returning, table, s.Alias),
    };
    if (s.Upserts.Count > 0)
    {
      insert.Upserts = new BoundUpsert[s.Upserts.Count];
      for (var n = 0; n < s.Upserts.Count; ++n)
      {
        if (s.Upserts[n].Target == null && n != s.Upserts.Count - 1)
          throw ZoneTreeSqlException.Error("only the final ON CONFLICT clause may omit its target");
        insert.Upserts[n] = BindUpsert(s.Upserts[n], table, s.Alias);
      }
    }
    return insert;
  }

  /// <summary>A value stored into a column of another type: lossless conversion or a datatype error.</summary>
  static BoundExpr StoreConversion(BoundExpr e, SqlType target) =>
      new BoundCast { Operand = e, Type = target, Implicit = true, Store = true };

  BoundUpsert BindUpsert(UpsertClause clause, TableDef table, string alias)
  {
    var upsert = new BoundUpsert { DoNothing = clause.DoNothing };
    if (clause.Target != null)
    {
      var ordinals = new int[clause.Target.Count];
      for (var i = 0; i < ordinals.Length; ++i)
      {
        SqlNodes.CheckKeyModifiers(clause.Target[i]);
        if (clause.Target[i].Expression is not ColumnExpr ce)
          throw ZoneTreeSqlException.Error("ON CONFLICT targets must be columns");
        if (ce.Table != null && !ce.Table.Equals(alias ?? table.Name, StringComparison.OrdinalIgnoreCase) ||
            ce.Schema != null && CatalogSnapshot.IsTemporarySchema(ce.Schema) != table.Temporary)
          throw ZoneTreeSqlException.Error($"no such column: {Text(ce)}");
        if (Renaming?.Target == table && ce.Table != null && alias == null)
          Renaming.Nodes.Add(ce);
        var column = table.FindColumn(ce.Column);
        if (column == null)
        {
          if (!table.IsRowidTable || ce.Column.ToLowerInvariant() is not ("rowid" or "oid" or "_rowid_"))
            throw ZoneTreeSqlException.Error($"no such column: {ce.Column}");
          ordinals[i] = table.RowidColumn >= 0 ? table.RowidColumn : table.Columns.Length;
          continue;
        }
        ordinals[i] = column.Ordinal;
        OnColumn?.Invoke(ce, column);
      }
      var predicate = clause.TargetWhere == null ? null : BindOverTable(clause.TargetWhere, table, alias: alias);
      bool Matches(KeyColumn[] key)
      {
        if (key.Length != ordinals.Length)
          return false;
        // A unique index can repeat a column with different collations.
        // Give each key part its own target, preferring explicit matches
        // so an unqualified target can still cover another collation.
        Span<bool> used = key.Length <= 256 ? stackalloc bool[key.Length] : new bool[key.Length];
        used.Clear();
        foreach (var part in key)
        {
          // Only the primary key uses -1 for a hidden rowid. In an index -1 means an expression.
          var ordinal = table.ResolveRowidAlias(part.Ordinal);
          if (ordinal < 0 && key == table.Key)
            ordinal = table.Columns.Length;
          var match = -1;
          for (var i = 0; i < ordinals.Length; ++i)
          {
            if (used[i] || ordinal != ordinals[i])
              continue;
            var name = clause.Target[i].Collation;
            if (name == null)
              match = i;
            else if (ParseCollation(name) == part.Collation)
            {
              match = i;
              break;
            }
          }
          if (match < 0)
            return false;
          used[match] = true;
        }
        return true;
      }
      if (Matches(table.Key))
        upsert.TargetIsPrimaryKey = true;
      else
        upsert.TargetIndex = table.Indexes.FirstOrDefault(ix => ix.Unique && Matches(ix.Columns) &&
            (ix.Where == null || predicate != null && ExprEquals(predicate, BindOverTable(ix.Where, table))))
            ?? throw ZoneTreeSqlException.Error("ON CONFLICT clause does not match any PRIMARY KEY or UNIQUE constraint");
    }
    if (!clause.DoNothing)
    {
      // The existing row and excluded.* are local. Trigger OLD and NEW
      // still resolve in the enclosing frame, as they do in the VALUES clause.
      var scope = new Scope(rootScope);
      AddTableToScope(scope, table, alias, 0);
      var excludedOffset = table.Columns.Length + 1;
      var firstExcluded = scope.Columns.Count;
      AddTableToScope(scope, table, "excluded", excludedOffset);
      for (var i = firstExcluded; i < scope.Columns.Count; ++i)
        scope.Columns[i].QualifiedOnly = true;
      upsert.Sets = BindSets(clause.Sets, table, scope);
      upsert.Assignments = clause.Sets;
      if (clause.Where != null)
        upsert.Where = ToCondition(BindExpr(clause.Where, scope, ExprMode.Plain));
    }
    return upsert;
  }

  List<(int, BoundExpr)> BindSets(List<SetClause> sets, TableDef table, Scope scope)
  {
    var result = new List<(int, BoundExpr)>(sets.Count);
    foreach (var set in sets)
    {
      if (set.Columns.Count != 1)
      {
        if (set.Value is RowValueExpr row && row.Items.Count == set.Columns.Count)
        {
          for (var i = 0; i < set.Columns.Count; ++i)
            result.Add(BindSet(set.Columns[i], row.Items[i], table, scope));
          continue;
        }
        throw ZoneTreeSqlException.Error($"{set.Columns.Count} columns assigned {(set.Value is RowValueExpr r ? r.Items.Count : 1)} values");
      }
      result.Add(BindSet(set.Columns[0], set.Value, table, scope));
    }
    if (result.Count > 1)
    {
      // Bind every expression, but only evaluate the last assignment to each
      // physical column. Compact in place, preserving the surviving order.
      var width = table.Columns.Length + 1;
      Span<bool> seen = width <= 256 ? stackalloc bool[width] : new bool[width];
      seen.Clear();
      var first = result.Count;
      for (var i = result.Count - 1; i >= 0; --i)
      {
        var (ordinal, value) = result[i];
        if (seen[ordinal])
          continue;
        seen[ordinal] = true;
        if (--first != i)
          result[first] = (ordinal, value);
      }
      if (first > 0)
        result.RemoveRange(0, first);
    }
    return result;
  }

  (int, BoundExpr) BindSet(string name, Expr value, TableDef table, Scope scope)
  {
    var column = table.FindColumn(name);
    int ordinal;
    SqlType type;
    if (column == null)
    {
      if (table.IsRowidTable && name.ToLowerInvariant() is "rowid" or "oid" or "_rowid_")
      {
        ordinal = table.RowidColumn >= 0 ? table.RowidColumn : table.Columns.Length;
        type = SqlType.Integer;
      }
      else
        throw ZoneTreeSqlException.Error($"no such column: {name}");
    }
    else
    {
      if (column.Generated != null)
        throw ZoneTreeSqlException.Error($"cannot UPDATE generated column \"{column.Name}\"");
      ordinal = column.Ordinal;
      type = column.Type;
    }
    var e = BindExpr(value, scope, ExprMode.Plain);
    // A parameter takes the column's type, as in INSERT: its value converts as the column stores it.
    if (e.Type != type || e is BoundParameter)
      e = IsUntyped(e) || e.Type == SqlType.Null ? Coerce(e, type) : StoreConversion(e, type);
    return (ordinal, e);
  }

  BoundReturning BindReturning(List<ResultColumn> returning, TableDef table, string alias)
  {
    if (returning == null)
      return null;
    var scope = new ReturningScope();
    AddTableToScope(scope, table, alias, 0);
    var result = new BoundReturning { Expressions = [], Columns = [] };
    // A read of the target inside RETURNING sees each successive write.
    returningTarget = table;
    returningTargetReads = 0;
    foreach (var rc in returning)
    {
      if (rc.IsStar)
      {
        if (rc.StarTable != null && !rc.StarTable.Equals(table.Name, StringComparison.OrdinalIgnoreCase) &&
            !rc.StarTable.Equals(alias, StringComparison.OrdinalIgnoreCase))
          throw ZoneTreeSqlException.Error($"no such table: {rc.StarTable}");
        if (Renaming?.Target == table && rc.StarTable != null && !rc.StarTable.Equals(alias, StringComparison.OrdinalIgnoreCase))
          Renaming.Nodes.Add(rc);
        foreach (var c in table.Columns)
        {
          result.Expressions.Add(new BoundColumn { Index = c.Ordinal, Type = c.Type, Name = c.Name, Source = c, Collation = c.Collation });
          result.Columns.Add(new OutputColumn(c.Name, c.Type, table.Name, c, c.Collation));
        }
        continue;
      }
      var e = SettleResult(BindExpr(rc.Expression, scope, ExprMode.Plain));
      result.Expressions.Add(e);
      result.Columns.Add(new OutputColumn(ResultName(rc, e), e.Type, Collation: e.Collation));
    }
    result.ReadsTarget = returningTargetReads != 0;
    returningTarget = null;
    return result;
  }

  /// <summary>The rows a DML statement targets: the table scan, filtered.</summary>
  LogicalNode BindTarget(TableDef table, string alias, Expr where, out Scope scope)
  {
    scope = new Scope(rootScope);
    AddTableToScope(scope, table, alias, 0);
    var scan = TargetRows(table, alias ?? table.Name);
    var source = scan;
    if (where != null)
      source = new LogicalFilter { Input = scan, Predicate = ToCondition(BindExpr(where, scope, ExprMode.Plain)), Columns = scan.Columns };
    return source;
  }

  /// <summary>The rows of a DML target: a scan of the table, or the query of a view's stand-in.</summary>
  LogicalNode TargetRows(TableDef table, string alias)
  {
    if (table.View != null)
      return viewSources[table];
    var scan = new LogicalScan { Table = table, Alias = alias };
    foreach (var c in table.Columns)
      scan.Columns.Add(new OutputColumn(c.Name, c.Type, alias, c, c.Collation));
    if (table.IsRowidTable)
      scan.Columns.Add(new OutputColumn("rowid", SqlType.Integer, alias) { Hidden = true });
    return scan;
  }

  BoundUpdate BindUpdate(UpdateStatement s)
  {
    if (s.OrderBy != null && s.Limit == null)
      throw ZoneTreeSqlException.Error("ORDER BY without LIMIT on UPDATE");
    var table = WritableTable(s.Table, TriggerEvent.Update, s.Sets.SelectMany(x => x.Columns));
    if (s.From != null)
      return BindUpdateFrom(s, table);
    var source = BindTarget(table, s.Alias, s.Where, out var scope);
    var sets = BindSets(s.Sets, table, scope);
    source = BindDmlLimit(source, s.OrderBy, s.Limit, s.Offset, scope);
    return new BoundUpdate
    {
      Table = table,
      Source = source,
      Sets = sets,
      Assignments = s.Sets,
      Action = s.OrAction,
      Returning = BindReturning(s.Returning, table, s.Alias),
    };
  }

  /// <summary>
  /// UPDATE t SET ... FROM sources WHERE ...: the target joined with the sources; each
  /// target row is updated once, with the first joined row.
  /// </summary>
  BoundUpdate BindUpdateFrom(UpdateStatement s, TableDef table)
  {
    var scope = new Scope(rootScope);
    var alias = s.Alias ?? table.Name;
    AddTableToScope(scope, table, s.Alias, 0);
    var scan = TargetRows(table, alias);
    if (table.View != null)
    {
      // A view can produce equal rows. Give each occurrence its own identity
      // before joining so multiple source matches fire its trigger only once.
      scan = new LogicalWindow
      {
        Input = scan,
        Windows = [new BoundWindow { Name = "row_number", Type = SqlType.Integer }],
        Columns = [.. scan.Columns, new OutputColumn("", SqlType.Integer) { Hidden = true }],
      };
    }
    var rightScope = new Scope(rootScope);
    var from = BindFrom(s.From, rightScope);
    AppendJoinScope(scope, rightScope, scan.Columns.Count);
    var condition = s.Where == null ? null : ToCondition(BindExpr(s.Where, scope, ExprMode.Plain));
    LogicalNode source = new LogicalJoin
    {
      Left = scan,
      Right = from,
      Kind = JoinKind.Inner,
      Condition = condition,
      Columns = [.. scan.Columns, .. from.Columns],
    };
    var sets = BindSets(s.Sets, table, scope);
    source = BindDmlLimit(source, s.OrderBy, s.Limit, s.Offset, scope);
    return new BoundUpdate
    {
      Table = table,
      Source = source,
      Sets = sets,
      Assignments = s.Sets,
      Action = s.OrAction,
      Returning = BindReturning(s.Returning, table, s.Alias),
      HasFrom = true,
    };
  }

  BoundDelete BindDelete(DeleteStatement s)
  {
    if (s.OrderBy != null && s.Limit == null)
      throw ZoneTreeSqlException.Error("ORDER BY without LIMIT on DELETE");
    var table = WritableTable(s.Table, TriggerEvent.Delete);
    var source = BindTarget(table, s.Alias, s.Where, out var scope);
    source = BindDmlLimit(source, s.OrderBy, s.Limit, s.Offset, scope);
    return new BoundDelete { Table = table, Source = source, Returning = BindReturning(s.Returning, table, s.Alias) };
  }

  LogicalNode BindDmlLimit(LogicalNode source, List<OrderingTerm> orderBy, Expr limit, Expr offset, Scope scope)
  {
    if (orderBy is { Count: > 0 })
    {
      var keys = new List<SortKey>(orderBy.Count);
      foreach (var term in orderBy)
      {
        // The sort selects write targets before RETURNING. It has no select-list positions.
        var expr = term.Expression;
        while (expr is CollateExpr collate)
          expr = collate.Operand;
        RejectConstantOrder(expr, keys.Count + 1, columns: 0);
        keys.Add(new SortKey
        {
          Expression = BindExpr(term.Expression, scope, ExprMode.Plain),
          Descending = term.Descending,
          Nulls = term.Nulls,
        });
      }
      source = new LogicalSort { Input = source, Keys = keys, Columns = source.Columns };
    }
    return BindLimit(source, limit, offset);
  }
}

internal abstract class LogicalTableFunction : LogicalNode
{
  public List<BoundExpr> Arguments { get; set; }

  /// <summary>The arguments read columns of earlier FROM items: it runs once per row of them.</summary>
  public bool Lateral { get; set; }

  public override IEnumerable<LogicalNode> Inputs => [];
}

/// <summary>generate_series(start, stop, step).</summary>
internal sealed class LogicalGenerateSeries : LogicalTableFunction;

/// <summary>pragma_foreign_key_check([table]).</summary>
internal sealed class LogicalForeignKeyCheck : LogicalTableFunction
{
  public CatalogSnapshot Catalog { get; init; }
}

/// <summary>A table-valued function the application registered (ZoneTreeSqlDatabase.CreateTableFunction).</summary>
internal sealed class LogicalHostTableFunction : LogicalTableFunction
{
  public TableFunction Function { get; set; }
}

/// <summary>json_each(json [, path]) and json_tree(json [, path]).</summary>
internal sealed class LogicalJsonEach : LogicalTableFunction
{
  /// <summary>json_tree: every descendant, depth first; json_each: the children only.</summary>
  public bool Tree { get; set; }
}
