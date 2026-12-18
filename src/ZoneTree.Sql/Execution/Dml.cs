using System.Runtime.CompilerServices;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>RAISE() inside a trigger. IGNORE skips the row that fired the trigger.</summary>
internal sealed class TriggerRaiseException : ZoneTreeSqlException
{
  public TriggerRaiseException(ConflictAction action, string message)
      : base(action == ConflictAction.Ignore ? ZoneTreeSqlErrorCode.Error : ZoneTreeSqlErrorCode.Constraint, message)
      => Resolution = action;
}

/// <summary>
/// The outcome of a DML statement: the rows changed and the RETURNING rows.
/// </summary>
internal sealed class DmlResult
{
  public long Changes;

  public ColumnStore Returning;
}

/// <summary>Retain the first joined row per UPDATE target before LIMIT and SET evaluation.</summary>
internal sealed class UpdateTargetsOp : Operator
{
  readonly Operator input;
  readonly int[] ordinals;
  readonly Vector[] keys;
  readonly SqlType[] types;
  readonly Collation[] collations;
  GroupTable seen;
  MemoryHold seenMemory;
  int[] groups = [];
  DataChunk output;

  public UpdateTargetsOp(Operator input, TableDef table)
  {
    this.input = input;
    Types = input.Types;
    if (table.IsRowidTable || table.View != null)
    {
      ordinals = [table.ColumnCount];
      collations = [Collation.Binary];
    }
    else
    {
      ordinals = table.Key.Select(k => k.Ordinal).ToArray();
      collations = table.Key.Select(k => k.Collation).ToArray();
    }
    types = ordinals.Select(i => Types[i]).ToArray();
    keys = new Vector[ordinals.Length];
  }

  public override IEnumerable<Operator> Children => [input];

  public override string Describe() => "DISTINCT UPDATE TARGETS";

  protected override void OpenCore(ExecContext context)
  {
    input.Open(context);
    seen = new GroupTable(types, collations, 16);
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    while (input.Next(context) is { } chunk)
    {
      var n = chunk.Count;
      if (groups.Length < n)
        groups = new int[n];
      for (var i = 0; i < keys.Length; ++i)
        keys[i] = chunk.Columns[ordinals[i]];
      var before = seen.Count;
      seen.Assign(keys, n, groups);
      var added = seen.Count - before;
      if (added == 0)
        continue;
      if (context.Memory is { } memory)
        seenMemory.Add(memory, added * (MemoryEstimate.RowBytes(types) + 56) +
            2 * MemoryEstimate.VariableBytes(seen.Keys.Columns, before, added));
      if (added == n)
        return chunk;
      // Group IDs are consecutive in first-seen order. Reuse the consumed
      // part of the ID buffer as a selection vector.
      var count = 0;
      for (var i = 0; i < n; ++i)
        if (groups[i] == before + count)
          groups[count++] = i;
      output ??= NewChunk(Types);
      var selection = groups.AsSpan(0, count);
      for (var c = 0; c < Types.Length; ++c)
        output.Columns[c].Gather(chunk.Columns[c], selection);
      output.Count = count;
      return output;
    }
    return null;
  }

  public override void Close()
  {
    seen = null;
    seenMemory.Release();
    Array.Clear(keys);
    input.Close();
  }
}

/// <summary>
/// Runs INSERT, UPDATE and DELETE plans. Owns the writers of one statement.
/// </summary>
internal sealed class DmlExecutor
{
  readonly ZoneTreeSqlDatabase database;

  TableWriter writer;

  (bool Bound, VirtualColumns Columns) refresh;

  DataChunk tableChunk;

  SqlValue[] row;

  SqlValue[] oldRow;

  SqlValue[] upsertRow;

  DataChunk upsertScope;

  public DmlExecutor(ZoneTreeSqlDatabase database)
  {
    this.database = database;
  }

  // ───────────────────────────── Triggers ─────────────────────────────

  sealed class TriggerProgram
  {
    public TriggerDef Definition;
    public List<ViewDef> Views;
    public VExpr When;
    public VirtualRowPair WhenVirtuals;
    public bool WhenHasSubquery;
    public (ExecutablePlan Plan, VirtualRowPair Virtuals)[] Steps;
    public DmlExecutor Nested;
    public DataChunk Row;
  }

  readonly Dictionary<(TriggerDef, ConflictAction), TriggerProgram> programs = [];

  // A DELETE step has no OR clause, but its triggers still inherit the outer policy.
  ConflictAction inheritedAction;

  ForeignKeyEnforcer foreignKeys;

  /// <summary>The foreign-key enforcer for the session's schema, or null when PRAGMA foreign_keys is off.</summary>
  ForeignKeyEnforcer Keys(ExecContext context, TableDef table)
  {
    var session = context.Session;
    if (session == null || !session.ForeignKeys)
      return null;
    var catalog = session.ConstraintCatalog(table.Temporary);
    if (foreignKeys == null || !ReferenceEquals(foreignKeysCatalog, catalog))
    {
      foreignKeysCatalog = catalog;
      foreignKeys = new ForeignKeyEnforcer(database, foreignKeysCatalog);
    }
    return foreignKeys;
  }

  CatalogSnapshot foreignKeysCatalog;

  CatalogSnapshot programCatalog;

  /// <summary>The PRAGMA case_sensitive_like the trigger programs were bound with.</summary>
  bool programCaseSensitiveLike;

  readonly record struct RowTriggers(TriggerProgram[] Before, TriggerProgram[] After)
  {
    public static RowTriggers None => new([], []);

    public bool Any => Before.Length != 0 || After.Length != 0;
  }

  // Bind all applicable programs before scanning or checking conflicts. A malformed
  // trigger must fail even when no row reaches it. Reuse the programs on every row.
  TriggerProgram[] Triggers(ExecContext context, TableDef table, TriggerTime time, TriggerEvent ev,
      ConflictAction action = ConflictAction.Default, List<SetClause> assignments = null)
  {
    var all = context.Session?.Catalog.TriggersOf(table.ObjectId);
    if (all == null || all.Length == 0)
      return [];
    var count = 0;
    foreach (var t in all)
      if (t.Time == time && t.Event == ev && Matches(t.UpdateColumns, assignments))
        ++count;
    if (count == 0)
      return [];
    var result = new TriggerProgram[count];
    var i = 0;
    foreach (var t in all)
      if (t.Time == time && t.Event == ev && Matches(t.UpdateColumns, assignments))
        result[i++] = Program(t, table, context, action);
    return result;

    static bool Matches(List<string> names, List<SetClause> assignments)
    {
      if (names == null || assignments == null)
        return true;
      foreach (var set in assignments)
        foreach (var column in set.Columns)
          foreach (var name in names)
            if (string.Equals(name, column, StringComparison.OrdinalIgnoreCase))
              return true;
      return false;
    }
  }

  TriggerProgram Program(TriggerDef trigger, TableDef table, ExecContext context, ConflictAction action)
  {
    // A stored trigger writes in main even if the caller has shadowing
    // TEMP objects. Only a temporary trigger has session-wide name lookup.
    var visible = context.Session.Catalog;
    var caseSensitiveLike = context.Session.CaseSensitiveLike;
    if (!ReferenceEquals(programCatalog, visible) || programCaseSensitiveLike != caseSensitiveLike)
    {
      programs.Clear();
      programCatalog = visible;
      programCaseSensitiveLike = caseSensitiveLike;
    }
    if (action == ConflictAction.Default)
      action = inheritedAction;
    if (programs.TryGetValue((trigger, action), out var program))
    {
      // Reusing a trigger program must register its view reads on the new transaction.
      if (program.Views != null)
        foreach (var view in program.Views)
          context.Transaction.TrackSerializableRead(view);
      return program;
    }
    var catalog = trigger.Temporary ? visible : visible.Main ?? visible;
    program = new TriggerProgram { Definition = trigger, Nested = new DmlExecutor(database) { inheritedAction = action } };
    var planner = new Planner(database, catalog);
    var required = Planner.WriteColumns(table);
    var read = required == null ? null : new HashSet<int>();
    void CheckDependencies(Binding.Binder binder)
    {
      binder.RequireVisibleRelations(context.Transaction);
      foreach (var relation in binder.Relations)
        if (relation is ViewDef view)
          (program.Views ??= []).Add(view);
    }

    VirtualRowPair Inputs()
    {
      if (read == null || read.Count == 0)
        return null;
      var inputs = VirtualRowPair.Create(table, catalog, read, required, table.ColumnCount + (table.IsRowidTable ? 1 : 0));
      read.Clear();
      return inputs;
    }

    if (trigger.When != null)
    {
      var binder = new Binding.Binder(catalog, trigger.Sql, null, caseSensitiveLike);
      binder.UseTriggerScope(table, trigger.Event, read);
      var predicate = binder.BindStandaloneOuter(trigger.When);
      CheckDependencies(binder);
      program.WhenVirtuals = Inputs();
      program.WhenHasSubquery = Binding.BoundExprs.Any(predicate, static e => e is Binding.BoundSubquery);
      program.When = planner.Compile(predicate);
    }
    program.Steps = trigger.Body.Select(step =>
    {
      var binder = new Binding.Binder(catalog, trigger.Sql, null, caseSensitiveLike);
      binder.UseTriggerScope(table, trigger.Event, read);
      // Only unqualified steps inherit the caller's policy. Never mutate the shared trigger syntax.
      var bound = binder.Bind(step);
      CheckDependencies(binder);
      if (action != ConflictAction.Default)
      {
        if (bound is Binding.BoundInsert { Action: ConflictAction.Default } insert)
          insert.Action = action;
        else if (bound is Binding.BoundUpdate { Action: ConflictAction.Default } update)
          update.Action = action;
      }
      return (planner.Build(bound), Inputs());
    }).ToArray();
    var types = table.Columns.Select(c => c.Type).ToList();
    if (table.IsRowidTable)
      types.Add(SqlType.Integer);
    program.Row = new DataChunk([.. types, .. types], 1);
    programs[(trigger, action)] = program;
    return program;
  }

  /// <summary>
  /// Enters a trigger, or a foreign key action, which runs inside the statement that fired it: a chain of them
  /// recurses as long as it is. Past <see cref="SqlDepth.Max"/> levels, or with the thread's stack low, it fails
  /// with SQLite's error; the caller leaves with <c>--context.TriggerDepth</c>.
  /// </summary>
  internal static void EnterTrigger(ExecContext context)
  {
    if (++context.TriggerDepth > SqlDepth.Max || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
    {
      --context.TriggerDepth;
      throw ZoneTreeSqlException.Error("too many levels of trigger recursion");
    }
  }

  /// <summary>
  /// Runs the row triggers of an event. A false result skips the row for a BEFORE
  /// trigger and suppresses RETURNING for an INSTEAD OF trigger.
  /// </summary>
  bool Fire(ExecContext context, TriggerProgram[] triggers, SqlValue[] oldRow, SqlValue[] newRow)
  {
    if (triggers.Length == 0)
      return true;
    var active = context.Session.ActiveTriggers ??= [];
    foreach (var program in triggers)
    {
      var trigger = program.Definition;
      // Without recursive triggers a trigger does not fire itself.
      if (active.Contains(trigger))
        continue;
      var row = program.Row;
      var width = row.Columns.Length / 2;
      for (var c = 0; c < width; ++c)
      {
        var o = oldRow == null || c >= oldRow.Length ? SqlValue.NullOf(row.Columns[c].Type) : oldRow[c];
        var n = newRow == null || c >= newRow.Length ? SqlValue.NullOf(row.Columns[c].Type) : newRow[c];
        row.Columns[c].HasNulls = false;
        row.Columns[width + c].HasNulls = false;
        row.Columns[c].Set(0, in o);
        row.Columns[width + c].Set(0, in n);
      }
      row.Count = 1;
      EnterTrigger(context);
      active.Add(trigger);
      context.PushOuter(row, 0);
      var execution = context.ExecutionId;
      var lastRowid = context.Session.LastInsertRowid;
      var changes = context.Session.Changes;
      try
      {
        if (program.When != null)
        {
          // An earlier firing can change the tables read by an uncorrelated WHEN.
          if (program.WhenHasSubquery)
            context.ExecutionId = database.NextExecutionId();
          program.WhenVirtuals?.Evaluate(row, context);
          var v = program.When.Evaluate(DataChunk.OneRow, context);
          if (v.IsNull(0) || v.I64[0] == 0)
            continue;
        }
        foreach (var (step, virtuals) in program.Steps)
        {
          // A trigger step has fresh result caches but shares the statement clock.
          context.ExecutionId = database.NextExecutionId();
          virtuals?.Evaluate(row, context);
          RunStep(step, program.Nested, context);
        }
      }
      catch (TriggerRaiseException e) when (e.Resolution == ConflictAction.Ignore)
      {
        return false;
      }
      finally
      {
        --context.TriggerDepth;
        context.PopOuter();
        context.ExecutionId = execution;
        context.Session.LastInsertRowid = lastRowid;
        context.Session.Changes = changes;
        active.Remove(trigger);
      }
    }
    return true;
  }

  static void RunStep(ExecutablePlan step, DmlExecutor nested, ExecContext context)
  {
    if (step is QueryPlan q)
    {
      q.Root.Open(context);
      try
      {
        while (q.Root.Next(context) != null)
        {
        }
      }
      finally
      {
        q.Root.Close();
      }
      return;
    }
    context.Session.Changes = nested.RunNested(step, context);
    context.Session.TotalChanges += context.Session.Changes;
  }

  internal long RunNested(ExecutablePlan step, ExecContext context, ForeignKeyDef cascadeKey = null)
  {
    var mark = context.Memory?.BufferedWriteBytes ?? 0;
    try
    {
      return step switch
      {
        InsertPlan i => Insert(i, context).Changes,
        UpdatePlan u => Update(u, context, cascadeKey: cascadeKey).Changes,
        DeletePlan d => Delete(d, context).Changes,
        _ => throw new InvalidOperationException(),
      };
    }
    finally
    {
      context.Memory?.ReleaseWriteRows(mark);
    }
  }

  TableWriter Writer(TableDef table)
  {
    if (writer == null || writer.Table != table)
    {
      writer = new TableWriter(database, table);
      refresh = default;
      row = new SqlValue[writer.Codec.RowWidth];
      oldRow = new SqlValue[writer.Codec.RowWidth];
      upsertRow = null;
      upsertScope = null;
      var types = table.Columns.Select(c => c.Type).ToList();
      types.Add(SqlType.Integer);
      // Generated values, checks and RETURNING evaluate one row at a time.
      tableChunk = new DataChunk([.. types], 1);
    }
    return writer;
  }

  /// <summary>Copies a row array into a row of the table-shaped chunk (columns, then rowid).</summary>
  void PutRow(SqlValue[] values, int target)
  {
    var width = tableChunk.Columns.Length;
    for (var c = 0; c < width; ++c)
    {
      var v = c < values.Length ? values[c] : SqlValue.NullOf(SqlType.Integer);
      if (v.IsNull)
        tableChunk.Columns[c].SetNull(target);
      else
        tableChunk.Columns[c].Set(target, in v);
    }
  }

  static void ResetChunk(DataChunk chunk)
  {
    foreach (var v in chunk.Columns)
    {
      if (v.HasNulls)
      {
        Array.Clear(v.Nulls);
        v.HasNulls = false;
      }
    }
  }

  bool ValidateRow(SqlValue[] values, VExpr[] checks, string[] names, ConflictAction action, ExecContext context,
      (int Ordinal, VExpr Value)[] defaults = null, (ColumnDef Column, VExpr Value)[] generated = null)
  {
    var valid = defaults == null ? writer.CheckNotNull(values, action)
        : CheckWithReplaceDefaults(defaults, generated, values, action, context);
    if (!valid)
      return false;
    if (checks.Length == 0)
      return true;
    ResetChunk(tableChunk);
    PutRow(values, 0);
    tableChunk.Count = 1;
    for (var i = 0; i < checks.Length; ++i)
    {
      var v = checks[i].Evaluate(tableChunk, context);
      // A CHECK fails only when false. NULL passes.
      if (!v.IsNull(0) && v.I64[0] == 0)
      {
        if (action == ConflictAction.Ignore)
          return false;
        throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.Check, $"CHECK constraint failed: {names[i]}") { Resolution = action };
      }
    }
    return true;
  }

  ColumnStore NewReturning(ReturningPlan returning) =>
      returning == null ? null : new ColumnStore(returning.Columns.Select(c => c.Type).ToArray());

  // ───────────────────────────── Views ─────────────────────────────
  //
  // DML on a view runs its INSTEAD OF triggers once per row, with the row as NEW (INSERT),
  // OLD and NEW (UPDATE) or OLD (DELETE). The rows are read in full first: the triggers
  // write the tables the view reads. As in SQLite, the statement changes no rows itself.

  /// <summary>The row buffer of a view's stand-in, for RETURNING.</summary>
  void UseView(TableDef table, ExecContext context)
  {
    context.Transaction.TrackWriteDependency(table.View);
    if (writer != null || tableChunk == null || viewTable != table)
    {
      writer = null;
      viewTable = table;
      tableChunk = new DataChunk(table.Columns.Select(c => c.Type).ToArray(), 1);
    }
  }

  TableDef viewTable;

  void ReturnRow(ReturningPlan returning, DmlResult result, SqlValue[] values, ExecContext context)
  {
    if (returning == null)
      return;
    ResetChunk(tableChunk);
    PutRow(values, 0);
    tableChunk.Count = 1;
    returning.Virtuals?.Evaluate(tableChunk, context);
    var vectors = returning.Vectors;
    try
    {
      // Independent subqueries keep their statement-wide results, even in
      // the same expression as a read of the target.
      if (returning.ReadsTarget)
        context.ReturningExecutionId = database.NextExecutionId();
      for (var i = 0; i < vectors.Length; ++i)
        vectors[i] = returning.Expressions[i].Evaluate(tableChunk, context);
      var rows = result.Returning;
      context.Memory?.Reserve(MemoryEstimate.Rows(vectors, 0, 1, MemoryEstimate.RowBytes(rows.Types), true));
      rows.Append(vectors, 1);
    }
    finally
    {
      Array.Clear(vectors);
    }
  }

  /// <summary>The source rows of a view DML, read in full, each as wide as the view.</summary>
  static List<(SqlValue[] Row, SqlValue[] Sets)> ReadViewRows(Operator source, int width, (int Ordinal, VExpr Value)[] sets, ExecContext context)
  {
    var rows = new List<(SqlValue[], SqlValue[])>();
    var vectors = sets == null ? null : new Vector[sets.Length];
    source.Open(context);
    try
    {
      DataChunk chunk;
      while ((chunk = source.Next(context)) != null)
      {
        if (chunk.Count == 0)
          continue;
        // Keep only the view columns and SET results, not the joined FROM columns.
        context.Memory?.ReserveWriteRows(chunk.Count * (32L * width + 24) +
            MemoryEstimate.VariableBytes(chunk.Columns.AsSpan(0, width), 0, chunk.Count));
        if (vectors != null)
        {
          for (var i = 0; i < vectors.Length; ++i)
            vectors[i] = sets[i].Value.Evaluate(chunk, context);
          context.Memory?.ReserveWriteRows(chunk.Count * (32L * vectors.Length + 24) +
              MemoryEstimate.VariableBytes(vectors, 0, chunk.Count));
        }
        for (var r = 0; r < chunk.Count; ++r)
        {
          var row = new SqlValue[width];
          TableCodec.ReadRow(chunk, r, row);
          SqlValue[] values = null;
          if (vectors != null)
          {
            values = new SqlValue[vectors.Length];
            for (var i = 0; i < vectors.Length; ++i)
              values[i] = vectors[i].Get(r);
          }
          rows.Add((row, values));
        }
      }
    }
    finally
    {
      source.Close();
    }
    return rows;
  }

  DmlResult InsertIntoView(InsertPlan plan, ExecContext context)
  {
    var table = plan.Table;
    UseView(table, context);
    var result = new DmlResult { Returning = NewReturning(plan.Returning) };
    var triggers = Triggers(context, table, TriggerTime.InsteadOf, TriggerEvent.Insert, plan.Action);
    var width = table.Columns.Length;
    void Run(SqlValue[] values)
    {
      CompleteRow(plan, context, values);
      if (Fire(context, triggers, null, values))
        ReturnRow(plan.Returning, result, values, context);
    }
    if (plan.ValuesRows != null)
    {
      foreach (var expressions in plan.ValuesRows)
      {
        var values = new SqlValue[width];
        for (var i = 0; i < expressions.Length; ++i)
          values[plan.Targets[i]] = expressions[i].EvaluateRow(DataChunk.OneRow, 0, context);
        Run(values);
      }
      return result;
    }
    foreach (var (source, _) in ReadViewRows(plan.Source, plan.Targets.Length, null, context))
    {
      var values = new SqlValue[width];
      for (var i = 0; i < plan.Targets.Length; ++i)
        values[plan.Targets[i]] = source[i];
      Run(values);
    }
    return result;
  }

  DmlResult UpdateView(UpdatePlan plan, ExecContext context)
  {
    var table = plan.Table;
    UseView(table, context);
    var result = new DmlResult { Returning = NewReturning(plan.Returning) };
    var triggers = Triggers(context, table, TriggerTime.InsteadOf, TriggerEvent.Update, plan.Action, plan.Assignments);
    foreach (var (old, sets) in ReadViewRows(plan.Source, table.Columns.Length, plan.Sets, context))
    {
      var updated = (SqlValue[])old.Clone();
      for (var i = 0; i < sets.Length; ++i)
      {
        var ordinal = plan.Sets[i].Ordinal;
        updated[ordinal] = sets[i].IsNull ? SqlValue.NullOf(table.Columns[ordinal].Type) : sets[i];
      }
      if (Fire(context, triggers, old, updated))
        ReturnRow(plan.Returning, result, updated, context);
    }
    return result;
  }

  DmlResult DeleteFromView(DeletePlan plan, ExecContext context)
  {
    var table = plan.Table;
    UseView(table, context);
    var result = new DmlResult { Returning = NewReturning(plan.Returning) };
    var triggers = Triggers(context, table, TriggerTime.InsteadOf, TriggerEvent.Delete);
    foreach (var (old, _) in ReadViewRows(plan.Source, table.Columns.Length, null, context))
    {
      if (Fire(context, triggers, old, null))
        ReturnRow(plan.Returning, result, old, context);
    }
    return result;
  }

  // The new layout reads old rows with the column's default. Check that
  // image before publishing the schema. Only stored generated values need a write.
  public void ValidateAddedColumn(TableDef table, Planner planner, ExecContext context)
  {
    var w = Writer(table);
    var tx = context.Transaction;
    var column = table.Columns[^1];
    var required = Planner.WriteColumns(table);
    var (checks, names) = planner.CompileChecks(table, required);
    var generated = column.GeneratedStored ? planner.CompileAddedColumn(table) : null;
    var virtuals = VirtualColumns.ForWrite(table, database.Catalog, required);
    var b = new KeyBuilder();
    b.WriteInt64(table.StorageId);
    var lower = b.ToKey();
    b.AppendPrefixEnd();
    var upper = b.ToKey();
    using var it = tx.CreateIterator(false, 64, false);
    it.Seek(in lower, in upper, false);
    while (it.Next())
    {
      var key = it.CurrentKey;
      if (StoreKey.Compare(key, upper) >= 0)
        break;
      context.CheckCancellation();
      var value = it.CurrentValue;
      w.Codec.DecodeRow(in key, value, row, tx, virtuals: virtuals);
      if (generated != null)
      {
        row.CopyTo(oldRow, 0);
        ComputeGenerated(generated, row, context);
      }
      ValidateRow(row, checks, names, ConflictAction.Abort, context);
      if (column.IsVirtual && table.ForeignKeys.Count > 0)
      {
        row.CopyTo(oldRow, 0);
        oldRow[column.Ordinal] = SqlValue.NullOf(column.Type);
      }
      if (column.Generated != null && table.ForeignKeys.Count > 0)
        Keys(context, table)?.CheckParents(table, row, context, oldRow);
      if (generated != null)
        w.Update(tx, in key, value, oldRow, row, ConflictAction.Abort, null);
    }
  }

  // ───────────────────────────── INSERT ─────────────────────────────

  Action<SqlValue[], SqlValue[]> ReplacementActions(ExecContext context, TableDef table)
  {
    var keys = Keys(context, table);
    if (keys == null || keys.Referencing(table).Count == 0)
      return null;
    return (old, incoming) => keys.ParentChanged(table, old, null, context, incoming);
  }

  public DmlResult Insert(InsertPlan plan, ExecContext context, DmlResult result = null)
  {
    var table = plan.Table;
    if (table.View != null)
      return InsertIntoView(plan, context);
    var w = Writer(table);
    var tx = context.Transaction;
    tx.TrackWriteDependency(table);
    result ??= new DmlResult();
    result.Returning = NewReturning(plan.Returning);
    var replaced = w.MayReplace(plan.Action) ? ReplacementActions(context, table) : null;
    var triggers = new RowTriggers(
        Triggers(context, table, TriggerTime.Before, TriggerEvent.Insert, plan.Action),
        Triggers(context, table, TriggerTime.After, TriggerEvent.Insert, plan.Action));
    RowTriggers[] upserts = null;
    if (plan.Upserts != null && context.Session?.Catalog.TriggersOf(table.ObjectId).Length > 0)
      for (var i = 0; i < plan.Upserts.Length; ++i)
        if (plan.Upserts[i].Update is { } update)
        {
          var matched = UpdateTriggers(update, context);
          (upserts ??= new RowTriggers[plan.Upserts.Length])[i] = matched;
        }
    // Trigger programs are resolved for this execution. Their writes must
    // not become visible to a later row of the same VALUES source.
    if (plan.ParameterRow)
    {
      // Rowid generation and value normalization must leave the bindings intact.
      context.Parameters.AsSpan(0, table.Columns.Length).CopyTo(row);
      if (table.IsRowidTable)
        row[table.Columns.Length] = SqlValue.NullOf(SqlType.Integer);
      InsertRow(plan, context, row, result, replaced, triggers, upserts);
      return result;
    }
    if (plan.ValuesRows != null && !(plan.BufferForTriggers && triggers.Any))
    {
      // INSERT ... VALUES: each row is evaluated straight into the row buffer.
      foreach (var expressions in plan.ValuesRows)
      {
        for (var i = 0; i < expressions.Length; ++i)
          row[plan.Targets[i]] = expressions[i].EvaluateRow(DataChunk.OneRow, 0, context);
        CompleteRow(plan, context, row);
        InsertRow(plan, context, row, result, replaced, triggers, upserts);
      }
      return result;
    }
    // Buffered inserts read the whole source before the first write, so a source
    // that reads the target table never sees the rows being inserted.
    var pending = new List<SqlValue[]>();
    plan.Source.Open(context);
    try
    {
      DataChunk chunk;
      while ((chunk = plan.Source.Next(context)) != null)
      {
        // The source is held whole before the first write: past a memory limit the statement fails cleanly.
        context.Memory?.ReserveWriteRows(chunk.Count * (32L * w.Codec.RowWidth + 24) + MemoryEstimate.VariableBytes(chunk.Columns, 0, chunk.Count));
        for (var r = 0; r < chunk.Count; ++r)
        {
          var values = new SqlValue[w.Codec.RowWidth];
          for (var i = 0; i < plan.Targets.Length; ++i)
            values[plan.Targets[i]] = chunk.Columns[i].Get(r);
          pending.Add(values);
        }
      }
    }
    finally
    {
      plan.Source.Close();
    }
    foreach (var values in pending)
    {
      CompleteRow(plan, context, values);
      InsertRow(plan, context, values, result, replaced, triggers, upserts);
    }
    return result;
  }

  /// <summary>Fills the columns the source does not provide with their defaults, or NULL.</summary>
  void CompleteRow(InsertPlan plan, ExecContext context, SqlValue[] values)
  {
    var table = plan.Table;
    var targeted = plan.Targeted;
    for (var o = 0; o < table.Columns.Length; ++o)
    {
      if (targeted[o])
      {
        if (values[o].IsNull && values[o].Type != table.Columns[o].Type)
          values[o] = SqlValue.NullOf(table.Columns[o].Type);
        continue;
      }
      var d = plan.Defaults[o];
      values[o] = d == null ? SqlValue.NullOf(table.Columns[o].Type) : d.EvaluateRow(DataChunk.OneRow, 0, context);
    }
    if (table.IsRowidTable && !targeted[table.Columns.Length])
      values[table.Columns.Length] = SqlValue.NullOf(SqlType.Integer);
  }

  /// <summary>Computes the generated columns of a row from its other columns.</summary>
  void ComputeGenerated((ColumnDef Column, VExpr Value)[] generated, SqlValue[] values, ExecContext context)
  {
    if (generated == null || generated.Length == 0)
      return;
    tableChunk.ResetDeferred();
    foreach (var (column, expression) in generated)
    {
      ResetChunk(tableChunk);
      PutRow(values, 0);
      tableChunk.Count = 1;
      var v = expression.Evaluate(tableChunk, context).Get(0);
      values[column.Ordinal] = v.IsNull ? SqlValue.NullOf(column.Type) : DecimalScale.Assign(v, column);
    }
  }

  bool CheckWithReplaceDefaults((int Ordinal, VExpr Value)[] defaults, (ColumnDef Column, VExpr Value)[] generated,
      SqlValue[] values, ConflictAction action, ExecContext context)
  {
    // Both lists are in column order. An earlier IGNORE or error can
    // stop the row before a later default runs.
    var changed = false;
    var next = 0;
    foreach (var column in writer.Table.NotNullColumns)
    {
      if (changed && column.Generated != null)
        break;
      var ordinal = column.Ordinal;
      if (!values[ordinal].IsNull)
        continue;
      while (next < defaults.Length && defaults[next].Ordinal < ordinal)
        ++next;
      if (next == defaults.Length || defaults[next].Ordinal != ordinal)
        return writer.NotNullViolation(column, action);
      values[ordinal] = defaults[next++].Value.EvaluateRow(DataChunk.OneRow, 0, context);
      changed = true;
    }
    if (!changed)
      return true;
    // Only substituted rows need a second computation. A replacement
    // can itself be NULL, so check the final row without retrying defaults.
    writer.PrepareValues(values);
    ComputeGenerated(generated, values, context);
    return writer.CheckNotNull(values, action);
  }

  void InsertRow(InsertPlan plan, ExecContext context, SqlValue[] values, DmlResult result,
      Action<SqlValue[], SqlValue[]> replaced, RowTriggers triggers, RowTriggers[] upserts)
  {
    var table = plan.Table;
    var w = writer;
    var tx = context.Transaction;
    var action = plan.Action;
    var (before, after) = triggers;
    if (before.Length > 0)
    {
      // INSERT has no OLD row. An upsert only needs this buffer later, when
      // it decodes the conflicting row. Keep the candidate's rowid untouched.
      var preview = oldRow;
      values.CopyTo(preview, 0);
      // NEW.rowid is -1 before the rowid is chosen, as in SQLite.
      if (table.IsRowidTable)
      {
        ref var id = ref preview[w.Codec.RowidSlot];
        if (table.RowidColumn >= 0 && !preview[table.RowidColumn].IsNull)
          id = preview[table.RowidColumn];
        if (id.IsNull)
          id = SqlValue.Integer(-1);
        if (table.RowidColumn >= 0)
          preview[table.RowidColumn] = id;
      }
      w.PrepareValues(preview);
      ComputeGenerated(plan.Generated, preview, context);
      if (!Fire(context, before, null, preview))
        return;
    }
    var fresh = w.PrepareInsert(tx, values);
    ComputeGenerated(plan.Generated, values, context);
    if (!ValidateRow(values, plan.Checks, plan.CheckNames, action, context, plan.ReplaceDefaults, plan.Generated))
      return;
    if (plan.Upserts != null)
      for (var i = 0; i < plan.Upserts.Length; ++i)
        if (TryUpsert(plan.Upserts[i], context, values, result, upserts?[i] ?? RowTriggers.None))
          return;
    if (!w.Insert(tx, values, action, fresh, replaced))
      return;
    if (table.ForeignKeys.Count > 0)
      Keys(context, table)?.CheckParents(table, values, context);
    ++result.Changes;
    if (table.IsRowidTable)
      context.Session.LastInsertRowid = values[w.Codec.RowidSlot].Int64;
    ReturnRow(plan.Returning, result, values, context);
    if (after.Length > 0)
      Fire(context, after, null, values);
  }

  /// <summary>
  /// INSERT ... ON CONFLICT: when the row conflicts on the target, does nothing or
  /// updates the existing row. Returns true when the upsert handled the row.
  /// </summary>
  bool TryUpsert(UpsertPlan upsert, ExecContext context, SqlValue[] values, DmlResult result, RowTriggers triggers)
  {
    var table = writer.Table;
    var w = writer;
    var tx = context.Transaction;
    StoreKey existingKey;
    byte[] existingValue;
    var codec = w.Codec;
    var keys = context.Keys;
    if (upsert.TargetIndex == null)
    {
      // The primary key, or any constraint when there is no target: check the primary key first.
      existingKey = codec.RowKey(values);
      if (!tx.TryGetForUpdate(in existingKey, out existingValue) &&
          (upsert.TargetIsPrimaryKey || !FindUniqueConflict(table, values, tx, keys, out existingKey, out existingValue)))
        return false;
    }
    else
    {
      if (!w.ChecksUnique(upsert.TargetIndex, values))
        return false;
      var entryKey = codec.UniqueLookupKey(upsert.TargetIndex, values);
      if (!tx.TryGetForUpdate(in entryKey, out var entryValue))
        return false;
      existingKey = codec.RowKeyFromIndexEntry(upsert.TargetIndex, in entryKey, entryValue, keys);
      if (!tx.TryGet(in existingKey, out existingValue))
        return false;
    }
    if (upsert.DoNothing)
      return true;
    Array.Clear(oldRow);
    codec.DecodeRow(in existingKey, existingValue, oldRow, tx, virtuals: upsert.OldVirtuals);
    // The SET scope: the existing row, then excluded.*: the row that was to be inserted.
    var width = codec.RowWidth;
    var offset = table.Columns.Length + 1;
    if (upsertScope == null)
    {
      var types = new SqlType[offset * 2];
      for (var c = 0; c < offset; ++c)
        types[c] = types[offset + c] = tableChunk.Columns[c].Type;
      upsertScope = new DataChunk(types, 1);
    }
    var scope = upsertScope;
    ResetChunk(scope);
    for (var c = 0; c < width; ++c)
    {
      scope.Columns[c].Set(0, in oldRow[c]);
      scope.Columns[offset + c].Set(0, in values[c]);
    }
    scope.Count = 1;
    if (upsert.Where != null)
    {
      upsert.WhereVirtuals?.Evaluate(scope, context);
      var mask = upsert.Where.Evaluate(scope, context);
      if (mask.IsNull(0) || mask.I64[0] == 0)
        return true;
    }
    upsert.SetVirtuals?.Evaluate(scope, context);
    var newRow = upsertRow ??= new SqlValue[width];
    oldRow.CopyTo(newRow, 0);
    foreach (var (ordinal, value) in upsert.Update.Sets)
      newRow[ordinal] = value.EvaluateRow(scope, 0, context);
    ApplyUpdate(upsert.Update, context, existingKey, existingValue, oldRow, newRow, result,
        triggers, revisit: false);
    return true;
  }

  bool FindUniqueConflict(TableDef table, SqlValue[] values, Transactions.Transaction tx, KeyBuilder keys, out StoreKey existingKey, out byte[] existingValue)
  {
    var codec = writer.Codec;
    foreach (var index in table.Indexes)
    {
      if (!writer.ChecksUnique(index, values))
        continue;
      var entryKey = codec.UniqueLookupKey(index, values);
      if (!tx.TryGetForUpdate(in entryKey, out var entryValue))
        continue;
      existingKey = codec.RowKeyFromIndexEntry(index, in entryKey, entryValue, keys);
      if (tx.TryGet(in existingKey, out existingValue))
        return true;
    }
    existingKey = default;
    existingValue = null;
    return false;
  }

  // ───────────────────────────── UPDATE ─────────────────────────────

  RowTriggers UpdateTriggers(UpdatePlan plan, ExecContext context) =>
      new(Triggers(context, plan.Table, TriggerTime.Before, TriggerEvent.Update, plan.Action, plan.Assignments),
          Triggers(context, plan.Table, TriggerTime.After, TriggerEvent.Update, plan.Action, plan.Assignments));

  public DmlResult Update(UpdatePlan plan, ExecContext context, DmlResult result = null, ForeignKeyDef cascadeKey = null)
  {
    var table = plan.Table;
    if (table.View != null)
      return UpdateView(plan, context);
    var w = Writer(table);
    var tx = context.Transaction;
    tx.TrackWriteDependency(table);
    result ??= new DmlResult();
    result.Returning = NewReturning(plan.Returning);
    var mayReplace = w.MayReplace(plan.Action);
    var replaced = mayReplace ? ReplacementActions(context, table) : null;
    var triggers = UpdateTriggers(plan, context);
    var hasTriggers = triggers.Any;
    var revisit = hasTriggers || mayReplace || HasReferentialActions(context, table, TriggerEvent.Update);
    if (!revisit && context.Memory == null && plan.Source is PointGetOp { SingleWriteTarget: true } point)
    {
      UpdatePoint(plan, point, context, result, cascadeKey);
      return result;
    }
    // A trigger can insert a row ahead of a live scan even if SET leaves all keys alone.
    // Finish selecting targets before any trigger runs, including across chunk boundaries.
    var materialize = plan.Materialize || hasTriggers;
    // For a target that can change or disappear, evaluate ordinary SET
    // expressions once, after refreshing it. FROM and subquery assignments
    // still need the original statement snapshot.
    var sets = revisit && plan.RefreshSets ? null : new Vector[plan.Sets.Length];
    List<(StoreKey Key, byte[] Value, SqlValue[] Old, SqlValue[] New)> targets = materialize ? [] : null;
    plan.Source.Open(context);
    try
    {
      DataChunk chunk;
      while ((chunk = plan.Source.Next(context)) != null)
      {
        var n = chunk.Count;
        if (n == 0)
          continue;
        // The target copies share unassigned payloads. Extra FROM columns are
        // discarded after evaluating SET, whose own results may be much larger.
        if (materialize && context.Memory != null)
        {
          var copies = sets == null ? 1 : 2;
          context.Memory.ReserveWriteRows(n * (copies * 32L * w.Codec.RowWidth + 48) +
              MemoryEstimate.VariableBytes(chunk.Columns.AsSpan(0, w.Codec.RowWidth), 0, n));
        }
        if (sets != null)
        {
          plan.SetVirtuals?.Evaluate(chunk, context);
          for (var i = 0; i < sets.Length; ++i)
            sets[i] = plan.Sets[i].Value.Evaluate(chunk, context);
          if (materialize && context.Memory != null)
          {
            var bytes = MemoryEstimate.VariableBytes(sets, 0, n);
            if (bytes != 0)
              context.Memory.ReserveWriteRows(bytes);
          }
        }
        for (var r = 0; r < n; ++r)
        {
          var old = new SqlValue[w.Codec.RowWidth];
          TableCodec.ReadRow(chunk, r, old);
          SqlValue[] updated = null;
          if (sets != null)
          {
            updated = (SqlValue[])old.Clone();
            for (var i = 0; i < sets.Length; ++i)
              updated[plan.Sets[i].Ordinal] = sets[i].Get(r);
          }
          StoreKey key;
          byte[] value;
          if (chunk.RowKeys != null)
          {
            key = chunk.RowKeys[r];
            value = chunk.RowValues[r];
          }
          else
          {
            key = w.Codec.RowKey(old);
            if (!tx.TryGet(in key, out value))
              continue;
          }
          if (targets != null)
            targets.Add((key, value, old, updated));
          else
            ApplyUpdate(plan, context, key, value, old, updated, result, triggers, revisit, replaced, cascadeKey);
        }
      }
    }
    finally
    {
      plan.Source.Close();
    }
    if (targets != null)
      foreach (var (key, value, old, updated) in targets)
        ApplyUpdate(plan, context, key, value, old, updated, result, triggers, revisit, replaced, cascadeKey);
    return result;
  }

  // One exact lookup has no live iterator or later targets for a key change
  // to disturb. All assignments still read the same original row.
  void UpdatePoint(UpdatePlan plan, PointGetOp point, ExecContext context, DmlResult result, ForeignKeyDef cascadeKey)
  {
    point.Open(context);
    try
    {
      if (plan.IntegerIndexes != null && !context.Profiling && cascadeKey == null &&
          Keys(context, plan.Table)?.Referencing(plan.Table).Count is not > 0)
      {
        var stored = point.ReadPrimaryTarget(context, out var key, out var fromCheckpoint);
        if (stored == null)
          return;
        var (ordinal, expression) = plan.Sets[0];
        var value = expression.EvaluateRow(DataChunk.OneRow, 0, context);
        if (!value.IsNull && value.Type == SqlType.Integer &&
            writer.TryUpdateInteger(context.Transaction, in key, stored, ordinal, in value, plan.IntegerIndexes, oldRow, row))
        {
          // A no-op needs a read dependency only if the probe bypassed MVCC.
          if (fromCheckpoint && !context.Transaction.HasWrites)
            context.Transaction.TryGet(in key, out _);
          ++result.Changes;
          return;
        }
      }
      var chunk = point.Next(context);
      if (chunk == null)
        return;
      plan.SetVirtuals?.Evaluate(chunk, context);
      TableCodec.ReadRow(chunk, 0, oldRow);
      oldRow.CopyTo(row, 0);
      foreach (var (ordinal, expression) in plan.Sets)
        row[ordinal] = expression.EvaluateRow(chunk, 0, context);
      ApplyUpdate(plan, context, chunk.RowKeys[0], chunk.RowValues[0], oldRow, row, result,
          RowTriggers.None, revisit: false, cascadeKey: cascadeKey);
    }
    finally
    {
      point.Close();
      Array.Clear(oldRow);
      Array.Clear(row);
    }
  }

  /// <summary>
  /// Reads the out-of-row values the scan left as references (Storage/Overflow.cs) in the given
  /// columns of a row, all when ordinals is null, and in the same columns of its new version,
  /// which keeps a reference it did not change. Triggers and foreign-key actions read values the
  /// plan did not know about, should the schema have changed after planning; they must run
  /// before the write, which may replace or delete the chunks.
  /// </summary>
  void ResolveReferences(Transactions.Transaction tx, SqlValue[] row, SqlValue[] updated, HashSet<int> ordinals)
  {
    for (var o = 0; o < row.Length; ++o)
    {
      if (ordinals != null && !ordinals.Contains(o))
        continue;
      if (Overflow.IsReference(in row[o]))
      {
        var reference = row[o].Bytes;
        var resolved = Resolve(tx, in row[o]);
        if (updated != null && Overflow.IsReference(in updated[o]) && ReferenceEquals(updated[o].Bytes.Array, reference.Array))
          updated[o] = resolved;
        row[o] = resolved;
      }
      if (updated != null && Overflow.IsReference(in updated[o]))
        updated[o] = Resolve(tx, in updated[o]);
    }
  }

  SqlValue Resolve(Transactions.Transaction tx, in SqlValue value)
  {
    var bytes = writer.Codec.Resolve(tx, value.Bytes);
    return value.Type == SqlType.Text ? SqlValue.Text(in bytes) : SqlValue.Blob(in bytes);
  }

  /// <summary>True when a row holds a reference to an out-of-row value.</summary>
  static bool HasReferences(SqlValue[] row)
  {
    foreach (ref readonly var v in row.AsSpan())
    {
      if (Overflow.IsReference(in v))
        return true;
    }
    return false;
  }

  // Ordinary writes cannot displace another target. Only REPLACE, triggers
  // and referential actions need to check rows already buffered by the scan.
  bool HasReferentialActions(ExecContext context, TableDef table, TriggerEvent action)
  {
    if (Keys(context, table) is { } keys)
      foreach (var (_, fk) in keys.Referencing(table))
        if ((action == TriggerEvent.Update ? fk.OnUpdate : fk.OnDelete)
            is ForeignKeyAction.Cascade or ForeignKeyAction.SetNull or ForeignKeyAction.SetDefault)
          return true;
    return false;
  }

  bool Refresh(ExecContext context, in StoreKey key, ref byte[] value, SqlValue[] old, out bool changed)
  {
    var tx = context.Transaction;
    changed = false;
    if (!tx.TryGet(in key, out var current))
      return false;
    if (TableCodec.HasOutOfRow(value) || !current.AsSpan().SequenceEqual(value))
    {
      if (writer.Table.HasVirtualColumns && !refresh.Bound)
        refresh = (true, VirtualColumns.ForWrite(writer.Table, database.Catalog, Planner.WriteColumns(writer.Table)));
      writer.Codec.DecodeRow(in key, current, old, tx, virtuals: refresh.Columns);
      value = current;
      changed = true;
    }
    return true;
  }

  static void CopyUnassigned(UpdatePlan plan, SqlValue[] old, SqlValue[] updated)
  {
    for (var c = 0; c < old.Length; ++c)
    {
      var assigned = false;
      foreach (var set in plan.Sets)
        if (set.Ordinal == c)
        {
          assigned = true;
          break;
        }
      if (!assigned)
        updated[c] = old[c];
    }
  }

  void ComputeUpdateValues(UpdatePlan plan, SqlValue[] updated, ExecContext context)
  {
    // NEW, generated expressions and CHECK must all see the same rowid as the writer.
    if (plan.Table.RowidColumn >= 0)
      updated[writer.Codec.RowidSlot] = updated[plan.Table.RowidColumn];
    ComputeGenerated(plan.Generated, updated, context);
  }

  void ApplyUpdate(UpdatePlan plan, ExecContext context, StoreKey key, byte[] value, SqlValue[] old, SqlValue[] updated, DmlResult result,
      RowTriggers triggers, bool revisit, Action<SqlValue[], SqlValue[]> replaced = null, ForeignKeyDef cascadeKey = null)
  {
    var table = plan.Table;
    if (revisit)
    {
      if (!Refresh(context, in key, ref value, old, out var changed))
        return;
      if (updated == null)
      {
        updated = row;
        old.CopyTo(updated, 0);
        ResetChunk(tableChunk);
        PutRow(old, 0);
        tableChunk.Count = 1;
        plan.SetVirtuals?.Evaluate(tableChunk, context);
        foreach (var (ordinal, expression) in plan.Sets)
          updated[ordinal] = expression.EvaluateRow(tableChunk, 0, context);
      }
      else if (changed)
        CopyUnassigned(plan, old, updated);
    }
    var (before, after) = triggers;
    // Unlike INSERT, UPDATE cannot allocate a replacement rowid. Reject a
    // NULL assignment before IGNORE or a trigger can bypass the writer.
    if (table.IsRowidTable && updated[table.RowidColumn >= 0 ? table.RowidColumn : writer.Codec.RowidSlot].IsNull)
      throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.DataType, "datatype mismatch");
    writer.PrepareValues(updated);
    ComputeUpdateValues(plan, updated, context);
    var action = plan.Action;
    if ((before.Length > 0 || after.Length > 0) && (HasReferences(old) || HasReferences(updated)))
      ResolveReferences(context.Transaction, old, updated, null);
    if (before.Length > 0)
    {
      if (!Fire(context, before, old, updated) ||
          !Refresh(context, in key, ref value, old, out var changed))
        return;
      if (changed)
        CopyUnassigned(plan, old, updated);
      if (changed)
        ComputeUpdateValues(plan, updated, context);
    }
    if (!ValidateRow(updated, plan.Checks, plan.CheckNames, action, context, plan.ReplaceDefaults, plan.Generated))
      return;
    var keys = Keys(context, table);
    if (keys != null && keys.Referencing(table).Count > 0 && (HasReferences(old) || HasReferences(updated)))
      ResolveReferences(context.Transaction, old, updated, keys.ReferencedColumns(table));
    var outcome = writer.Update(context.Transaction, in key, value, old, updated, action, replaced);
    if (outcome == TableWriter.UpdateResult.Skipped)
      return;
    if (outcome == TableWriter.UpdateResult.Refresh)
    {
      // The conflict deletions ran referential actions. Preserve their changes
      // to unassigned columns and remove indexes using the actual current row.
      if (!Refresh(context, in key, ref value, old, out var changed))
      {
        keys.CheckReplacement(table, updated, null, context);
        return;
      }
      var proposed = updated;
      if (changed)
      {
        updated = (SqlValue[])proposed.Clone();
        CopyUnassigned(plan, old, updated);
        ComputeUpdateValues(plan, updated, context);
        ValidateRow(updated, plan.Checks, plan.CheckNames, ConflictAction.Abort, context);
      }
      // Never replay BEFORE triggers or replace a row inserted by the cascade.
      writer.Update(context.Transaction, in key, value, old, updated, ConflictAction.Abort, null);
      if (changed)
        keys.CheckReplacement(table, proposed, updated, context);
    }
    ++result.Changes;
    if (keys != null && table.ForeignKeys.Count > 0)
      keys.CheckParents(table, updated, context, old, cascadeKey);
    if (keys != null && keys.Referencing(table).Count > 0)
      keys.ParentChanged(table, old, updated, context);
    ReturnRow(plan.Returning, result, updated, context);
    if (after.Length > 0)
      Fire(context, after, old, updated);
  }

  // ───────────────────────────── DELETE ─────────────────────────────

  public DmlResult Delete(DeletePlan plan, ExecContext context, DmlResult result = null)
  {
    var table = plan.Table;
    if (table.View != null)
      return DeleteFromView(plan, context);
    var w = Writer(table);
    var tx = context.Transaction;
    tx.TrackWriteDependency(table);
    result ??= new DmlResult();
    result.Returning = NewReturning(plan.Returning);
    var dropping = context.DroppingTableId == table.ObjectId;
    var before = dropping ? [] : Triggers(context, table, TriggerTime.Before, TriggerEvent.Delete);
    var after = dropping ? [] : Triggers(context, table, TriggerTime.After, TriggerEvent.Delete);
    if (plan.Source is PointGetOp { PrimaryWriteTarget: true } point && plan.Returning == null &&
        !dropping && context.Memory == null && !context.Profiling && before.Length == 0 && after.Length == 0 &&
        w.HasSimpleIndexes && Keys(context, table)?.Referencing(table).Count is not > 0)
    {
      // One exact key, with no callbacks that could change the target.
      // There is no iterator to protect from the deletion.
      point.Open(context);
      try
      {
        var stored = point.ReadPrimaryTarget(context, out var key, out _);
        if (stored != null)
        {
          w.DeletePoint(tx, in key, stored, oldRow);
          ++result.Changes;
        }
      }
      finally
      {
        point.Close();
        Array.Clear(oldRow);
      }
      return result;
    }
    var targets = new List<(StoreKey Key, byte[] Value, SqlValue[] Old)>();
    plan.Source.Open(context);
    try
    {
      DataChunk chunk;
      while ((chunk = plan.Source.Next(context)) != null)
      {
        // The rows to delete are held until the scan ends: past a memory limit the statement fails cleanly.
        context.Memory?.ReserveWriteRows(chunk.Count * (32L * w.Codec.RowWidth + 48) + 2 * MemoryEstimate.VariableBytes(chunk.Columns, 0, chunk.Count));
        for (var r = 0; r < chunk.Count; ++r)
        {
          var old = new SqlValue[w.Codec.RowWidth];
          TableCodec.ReadRow(chunk, r, old);
          StoreKey key;
          byte[] value;
          if (chunk.RowKeys != null)
          {
            key = chunk.RowKeys[r];
            value = chunk.RowValues[r];
          }
          else
          {
            key = w.Codec.RowKey(old);
            if (!tx.TryGet(in key, out value))
              continue;
          }
          targets.Add((key, value, old));
        }
      }
    }
    finally
    {
      plan.Source.Close();
    }
    // Deleting after the scan: the scan never meets its own deletions.
    var revisit = before.Length != 0 || after.Length != 0 || HasReferentialActions(context, table, TriggerEvent.Delete);
    foreach (var (key, scanned, old) in targets)
    {
      var value = scanned;
      if (revisit && !Refresh(context, in key, ref value, old, out _))
        continue;
      // The chunks go with the row: whatever reads a value the scan left unread reads it first.
      if ((before.Length > 0 || after.Length > 0) && HasReferences(old))
        ResolveReferences(tx, old, null, null);
      if (Keys(context, table) is { } parentKeys && parentKeys.Referencing(table).Count > 0 && HasReferences(old))
        ResolveReferences(tx, old, null, parentKeys.ReferencedColumns(table));
      if (before.Length > 0 && (!Fire(context, before, old, null) ||
          !Refresh(context, in key, ref value, old, out _)))
        continue;
      w.Delete(tx, in key, value, old);
      ++result.Changes;
      var keys = Keys(context, table);
      if (keys != null && keys.Referencing(table).Count > 0)
        keys.ParentChanged(table, old, null, context);
      ReturnRow(plan.Returning, result, old, context);
      if (after.Length > 0)
        Fire(context, after, old, null);
    }
    return result;
  }
}
