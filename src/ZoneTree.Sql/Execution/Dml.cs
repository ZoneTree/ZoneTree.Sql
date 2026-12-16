using System.Runtime.CompilerServices;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>RAISE() inside a trigger. IGNORE skips the row that fired the trigger.</summary>
internal sealed class TriggerRaiseException(ConflictAction action, string message)
    : ZoneTreeSqlException(action == ConflictAction.Ignore ? ZoneTreeSqlErrorCode.Error : ZoneTreeSqlErrorCode.Constraint, message)
{
  public ConflictAction Action { get; } = action;
}

/// <summary>
/// The outcome of a DML statement: the rows changed and the RETURNING rows.
/// </summary>
internal sealed class DmlResult
{
  public long Changes;

  public ColumnStore Returning;
}

/// <summary>
/// Runs INSERT, UPDATE and DELETE plans. Owns the writers of one statement.
/// </summary>
internal sealed class DmlExecutor
{
  readonly ZoneTreeSqlDatabase database;

  TableWriter writer;

  DataChunk tableChunk;

  SqlValue[] row;

  SqlValue[] oldRow;

  public DmlExecutor(ZoneTreeSqlDatabase database)
  {
    this.database = database;
  }

  // ───────────────────────────── Triggers ─────────────────────────────

  sealed class TriggerProgram
  {
    public TriggerDef Definition;
    public VExpr When;
    public ExecutablePlan[] Steps;
    public DmlExecutor Nested;
    public DataChunk Row;
  }

  readonly Dictionary<TriggerDef, TriggerProgram> programs = [];

  ForeignKeyEnforcer foreignKeys;

  /// <summary>The foreign-key enforcer for the session's schema, or null when PRAGMA foreign_keys is off.</summary>
  ForeignKeyEnforcer Keys(ExecContext context)
  {
    var session = context.Session;
    if (session == null || !session.ForeignKeys)
      return null;
    if (foreignKeys == null || !ReferenceEquals(foreignKeysCatalog, session.Catalog))
    {
      foreignKeysCatalog = session.Catalog;
      foreignKeys = new ForeignKeyEnforcer(database, foreignKeysCatalog);
    }
    return foreignKeys;
  }

  CatalogSnapshot foreignKeysCatalog;

  CatalogSnapshot programCatalog;

  /// <summary>The PRAGMA case_sensitive_like the trigger programs were bound with.</summary>
  bool programCaseSensitiveLike;

  [ThreadStatic]
  static HashSet<TriggerDef> active;

  /// <summary>Returns the triggers of a table for an event and time, or an empty array.</summary>
  static TriggerDef[] Triggers(ExecContext context, TableDef table, TriggerTime time, TriggerEvent ev)
  {
    var all = context.Session?.Catalog.TriggersOf(table.Name) ?? [];
    if (all.Length == 0)
      return all;
    return all.Where(t => t.Time == time && t.Event == ev).ToArray();
  }

  TriggerProgram Program(TriggerDef trigger, TableDef table, ExecContext context)
  {
    var catalog = context.Session.Catalog;
    var caseSensitiveLike = context.Session.CaseSensitiveLike;
    if (!ReferenceEquals(programCatalog, catalog) || programCaseSensitiveLike != caseSensitiveLike)
    {
      programs.Clear();
      programCatalog = catalog;
      programCaseSensitiveLike = caseSensitiveLike;
    }
    if (programs.TryGetValue(trigger, out var program))
      return program;
    program = new TriggerProgram { Definition = trigger, Nested = new DmlExecutor(database) };
    var planner = new Planner(database, catalog);
    if (trigger.When != null)
    {
      var binder = new Binding.Binder(catalog, trigger.Sql, null, caseSensitiveLike);
      binder.UseTriggerScope(table);
      program.When = planner.Compile(binder.BindStandaloneOuter(trigger.When));
    }
    program.Steps = trigger.Body.Select(step =>
    {
      var binder = new Binding.Binder(catalog, trigger.Sql, null, caseSensitiveLike);
      binder.UseTriggerScope(table);
      return planner.Build(binder.Bind(step));
    }).ToArray();
    var types = table.Columns.Select(c => c.Type).ToList();
    if (table.IsRowidTable)
      types.Add(SqlType.Integer);
    program.Row = new DataChunk([.. types, .. types], 1);
    programs[trigger] = program;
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
  /// Runs the row triggers of an event. Returns false when a BEFORE trigger raised IGNORE:
  /// the row is skipped.
  /// </summary>
  bool Fire(ExecContext context, TableDef table, TriggerDef[] triggers, SqlValue[] oldRow, SqlValue[] newRow, HashSet<int> updated)
  {
    if (triggers.Length == 0)
      return true;
    active ??= [];
    foreach (var trigger in triggers)
    {
      if (trigger.UpdateColumns != null && updated != null &&
          !trigger.UpdateColumns.Any(c => table.FindColumn(c) is { } col && updated.Contains(col.Ordinal)))
        continue;
      // Without recursive triggers a trigger does not fire itself.
      if (active.Contains(trigger))
        continue;
      // Bound before it counts as active: one that fails to bind marks nothing, and fires once it binds.
      var program = Program(trigger, table, context);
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
      try
      {
        if (program.When != null)
        {
          var v = program.When.Evaluate(DataChunk.OneRow, context);
          if (v.IsNull(0) || v.I64[0] == 0)
            continue;
        }
        foreach (var step in program.Steps)
        {
          context.NewExecution(database.NextExecutionId());
          RunStep(step, program.Nested, context);
        }
      }
      catch (TriggerRaiseException e) when (e.Action == ConflictAction.Ignore)
      {
        return false;
      }
      finally
      {
        --context.TriggerDepth;
        context.PopOuter();
        context.ExecutionId = execution;
        active.Remove(trigger);
      }
    }
    return true;
  }

  static void RunStep(ExecutablePlan step, DmlExecutor nested, ExecContext context)
  {
    switch (step)
    {
      case QueryPlan q:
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
        break;
      case InsertPlan i:
        nested.Insert(i, context);
        break;
      case UpdatePlan u:
        nested.Update(u, context);
        break;
      case DeletePlan d:
        nested.Delete(d, context);
        break;
    }
  }

  TableWriter Writer(TableDef table)
  {
    if (writer == null || writer.Table != table)
    {
      writer = new TableWriter(database, table);
      row = new SqlValue[writer.Codec.RowWidth];
      oldRow = new SqlValue[writer.Codec.RowWidth];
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

  void CheckConstraints(VExpr[] checks, string[] names, TableDef table, ExecContext context)
  {
    if (checks.Length == 0)
      return;
    for (var i = 0; i < checks.Length; ++i)
    {
      var v = checks[i].Evaluate(tableChunk, context);
      for (var r = 0; r < tableChunk.Count; ++r)
      {
        // A CHECK fails only when false: NULL passes, as in SQL.
        if (!v.IsNull(r) && v.I64[v.IsConstant ? 0 : r] == 0)
          throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.Check, $"CHECK constraint failed: {names[i]}");
      }
    }
  }

  ColumnStore NewReturning(ReturningPlan returning) =>
      returning == null ? null : new ColumnStore(returning.Columns.Select(c => c.Type).ToArray());

  void AddReturning(ReturningPlan returning, ColumnStore rows, ExecContext context)
  {
    if (returning == null || tableChunk.Count == 0)
      return;
    var vectors = returning.Expressions.Select(e => e.Evaluate(tableChunk, context)).ToArray();
    var chunk = new DataChunk(vectors, tableChunk.Count);
    foreach (var v in vectors)
    {
      if (v.IsConstant)
        v.Flatten(tableChunk.Count);
    }
    // RETURNING rows wait for the statement to end: past a memory limit it fails cleanly.
    context.Memory?.Reserve(MemoryEstimate.Rows(vectors, 0, chunk.Count, MemoryEstimate.RowBytes(rows.Types), true));
    rows.Append(chunk);
  }

  // ───────────────────────────── Views ─────────────────────────────
  //
  // DML on a view runs its INSTEAD OF triggers once per row, with the row as NEW (INSERT),
  // OLD and NEW (UPDATE) or OLD (DELETE). The rows are read in full first: the triggers
  // write the tables the view reads. As in SQLite, the statement changes no rows itself.

  /// <summary>The row buffer of a view's stand-in, for RETURNING.</summary>
  void UseView(TableDef table)
  {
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
    AddReturning(returning, result.Returning, context);
  }

  /// <summary>The source rows of a view DML, read in full, each as wide as the view.</summary>
  static List<(SqlValue[] Row, SqlValue[] Sets)> ReadViewRows(Operator source, int width, (int Ordinal, VExpr Value)[] sets, ExecContext context)
  {
    var rows = new List<(SqlValue[], SqlValue[])>();
    source.Open(context);
    try
    {
      DataChunk chunk;
      while ((chunk = source.Next(context)) != null)
      {
        if (chunk.Count == 0)
          continue;
        var vectors = sets?.Select(s => s.Value.Evaluate(chunk, context)).ToArray();
        for (var r = 0; r < chunk.Count; ++r)
        {
          var row = new SqlValue[width];
          TableCodec.ReadRow(chunk, r, row);
          rows.Add((row, vectors?.Select(v => v.Get(r)).ToArray()));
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
    UseView(table);
    var result = new DmlResult { Returning = NewReturning(plan.Returning) };
    var triggers = Triggers(context, table, TriggerTime.InsteadOf, TriggerEvent.Insert);
    var width = table.Columns.Length;
    void Run(SqlValue[] values)
    {
      CompleteRow(plan, context, values);
      Fire(context, table, triggers, null, values, null);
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
    UseView(table);
    var result = new DmlResult { Returning = NewReturning(plan.Returning) };
    var triggers = Triggers(context, table, TriggerTime.InsteadOf, TriggerEvent.Update);
    var setOrdinals = plan.Sets.Select(x => x.Ordinal).ToHashSet();
    foreach (var (old, sets) in ReadViewRows(plan.Source, table.Columns.Length, plan.Sets, context))
    {
      var updated = (SqlValue[])old.Clone();
      for (var i = 0; i < sets.Length; ++i)
      {
        var ordinal = plan.Sets[i].Ordinal;
        updated[ordinal] = sets[i].IsNull ? SqlValue.NullOf(table.Columns[ordinal].Type) : sets[i];
      }
      Fire(context, table, triggers, old, updated, setOrdinals);
      ReturnRow(plan.Returning, result, updated, context);
    }
    return result;
  }

  DmlResult DeleteFromView(DeletePlan plan, ExecContext context)
  {
    var table = plan.Table;
    UseView(table);
    var result = new DmlResult { Returning = NewReturning(plan.Returning) };
    var triggers = Triggers(context, table, TriggerTime.InsteadOf, TriggerEvent.Delete);
    foreach (var (old, _) in ReadViewRows(plan.Source, table.Columns.Length, null, context))
    {
      Fire(context, table, triggers, old, null, null);
      ReturnRow(plan.Returning, result, old, context);
    }
    return result;
  }

  // ───────────────────────────── INSERT ─────────────────────────────

  public DmlResult Insert(InsertPlan plan, ExecContext context)
  {
    var table = plan.Table;
    if (table.View != null)
      return InsertIntoView(plan, context);
    var w = Writer(table);
    var tx = context.Transaction;
    tx.MarkWritten(table);
    var result = new DmlResult { Returning = NewReturning(plan.Returning) };
    if (plan.ValuesRows != null)
    {
      // INSERT ... VALUES: each row is evaluated straight into the row buffer.
      foreach (var expressions in plan.ValuesRows)
      {
        for (var i = 0; i < expressions.Length; ++i)
          row[plan.Targets[i]] = expressions[i].EvaluateRow(DataChunk.OneRow, 0, context);
        CompleteRow(plan, context, row);
        InsertRow(plan, context, row, result);
      }
      return result;
    }
    // INSERT ... SELECT: the whole source is read before the first write, so a source
    // that reads the target table never sees the rows being inserted.
    var pending = new List<SqlValue[]>();
    plan.Source.Open(context);
    try
    {
      DataChunk chunk;
      while ((chunk = plan.Source.Next(context)) != null)
      {
        // The source is held whole before the first write: past a memory limit the statement fails cleanly.
        context.Memory?.Reserve(chunk.Count * (32L * w.Codec.RowWidth + 24) + MemoryEstimate.VariableBytes(chunk.Columns, 0, chunk.Count));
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
      InsertRow(plan, context, values, result);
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
  void ComputeGenerated((int Ordinal, VExpr Value)[] generated, SqlValue[] values, ExecContext context)
  {
    if (generated == null || generated.Length == 0)
      return;
    foreach (var (ordinal, expression) in generated)
    {
      ResetChunk(tableChunk);
      PutRow(values, 0);
      tableChunk.Count = 1;
      var v = expression.Evaluate(tableChunk, context).Get(0);
      values[ordinal] = v.IsNull ? SqlValue.NullOf(writer.Table.Columns[ordinal].Type) : v;
    }
  }

  void InsertRow(InsertPlan plan, ExecContext context, SqlValue[] values, DmlResult result)
  {
    var table = plan.Table;
    var w = writer;
    var tx = context.Transaction;
    ComputeGenerated(plan.Generated, values, context);
    if (plan.Upsert != null && TryUpsert(plan, context, values, result))
      return;
    // CHECK constraints run on the row with its rowid still unknown, as in SQLite.
    if (plan.Checks.Length > 0)
    {
      ResetChunk(tableChunk);
      PutRow(values, 0);
      tableChunk.Count = 1;
      try
      {
        CheckConstraints(plan.Checks, plan.CheckNames, table, context);
      }
      catch (ZoneTreeSqlException e) when (e.Constraint == ZoneTreeSqlConstraint.Check && plan.Action == ConflictAction.Ignore)
      {
        return;
      }
    }
    var action = plan.Action == ConflictAction.Default ? ConflictAction.Abort : plan.Action;
    var before = Triggers(context, table, TriggerTime.Before, TriggerEvent.Insert);
    if (before.Length > 0)
    {
      // NEW.rowid is -1 before the rowid is chosen, as in SQLite.
      var preview = (SqlValue[])values.Clone();
      if (table.IsRowidTable && preview[w.Codec.RowidSlot].IsNull && (table.RowidColumn < 0 || preview[table.RowidColumn].IsNull))
      {
        preview[w.Codec.RowidSlot] = SqlValue.Integer(-1);
        if (table.RowidColumn >= 0)
          preview[table.RowidColumn] = SqlValue.Integer(-1);
      }
      if (!Fire(context, table, before, null, preview, null))
        return;
    }
    if (table.ForeignKeys.Count > 0)
      Keys(context)?.CheckParents(table, values, context);
    if (!w.Insert(tx, values, action))
      return;
    ++result.Changes;
    var after = Triggers(context, table, TriggerTime.After, TriggerEvent.Insert);
    if (after.Length > 0)
      Fire(context, table, after, null, values, null);
    context.Session.LastInsertRowid = table.IsRowidTable ? values[w.Codec.RowidSlot].Int64 : context.Session.LastInsertRowid;
    if (plan.Returning != null)
    {
      ResetChunk(tableChunk);
      PutRow(values, 0);
      tableChunk.Count = 1;
      AddReturning(plan.Returning, result.Returning, context);
    }
  }

  /// <summary>
  /// INSERT ... ON CONFLICT: when the row conflicts on the target, does nothing or
  /// updates the existing row. Returns true when the upsert handled the row.
  /// </summary>
  bool TryUpsert(InsertPlan plan, ExecContext context, SqlValue[] values, DmlResult result)
  {
    var upsert = plan.Upsert;
    var table = plan.Table;
    var w = writer;
    var tx = context.Transaction;
    StoreKey existingKey;
    byte[] existingValue;
    var codec = w.Codec;
    var keys = context.Keys;
    if (upsert.TargetIndex == null)
    {
      // The primary key, or any constraint when there is no target: check the primary key first.
      if (table.IsRowidTable && values[table.RowidColumn >= 0 ? table.RowidColumn : codec.RowidSlot].IsNull)
      {
        if (upsert.TargetIsPrimaryKey || !FindUniqueConflict(table, values, tx, keys, out existingKey, out existingValue))
          return false;
      }
      else
      {
        var probe = (SqlValue[])values.Clone();
        if (table.IsRowidTable)
          probe[codec.RowidSlot] = probe[table.RowidColumn >= 0 ? table.RowidColumn : codec.RowidSlot];
        existingKey = codec.RowKey(probe);
        if (!tx.TryGetForUpdate(in existingKey, out existingValue))
        {
          if (upsert.TargetIsPrimaryKey || !FindUniqueConflict(table, values, tx, keys, out existingKey, out existingValue))
            return false;
        }
      }
    }
    else
    {
      if (codec.HasNullIn(upsert.TargetIndex, values))
        return false;
      codec.IndexEntry(upsert.TargetIndex, values, [], out var entryKey, out _);
      if (!tx.TryGetForUpdate(in entryKey, out var entryValue))
        return false;
      existingKey = codec.RowKeyFromIndexEntry(upsert.TargetIndex, in entryKey, entryValue, keys);
      if (!tx.TryGet(in existingKey, out existingValue))
        return false;
    }
    if (upsert.DoNothing)
      return true;
    Array.Clear(oldRow);
    codec.DecodeRow(in existingKey, existingValue, oldRow, tx);
    // The SET scope: the existing row, then excluded.*: the row that was to be inserted.
    var width = codec.RowWidth;
    var types = new SqlType[(table.Columns.Length + 1) * 2];
    for (var c = 0; c < table.Columns.Length; ++c)
    {
      types[c] = table.Columns[c].Type;
      types[table.Columns.Length + 1 + c] = table.Columns[c].Type;
    }
    types[table.Columns.Length] = SqlType.Integer;
    types[^1] = SqlType.Integer;
    var scope = new DataChunk(types, 1);
    for (var c = 0; c < table.Columns.Length; ++c)
    {
      scope.Columns[c].Set(0, in oldRow[c]);
      scope.Columns[table.Columns.Length + 1 + c].Set(0, in values[c]);
    }
    if (table.IsRowidTable)
      scope.Columns[table.Columns.Length].Set(0, in oldRow[codec.RowidSlot]);
    scope.Count = 1;
    if (upsert.Where != null)
    {
      var mask = upsert.Where.Evaluate(scope, context);
      if (mask.IsNull(0) || mask.I64[0] == 0)
        return true;
    }
    var newRow = (SqlValue[])oldRow.Clone();
    foreach (var (ordinal, value) in upsert.Sets)
      newRow[ordinal] = value.Evaluate(scope, context).Get(0);
    if (plan.Checks.Length > 0)
    {
      ResetChunk(tableChunk);
      PutRow(newRow, 0);
      tableChunk.Count = 1;
      CheckConstraints(plan.Checks, plan.CheckNames, table, context);
    }
    if (w.Update(tx, in existingKey, existingValue, oldRow, newRow, ConflictAction.Abort))
    {
      ++result.Changes;
      if (plan.Returning != null)
      {
        ResetChunk(tableChunk);
        PutRow(newRow, 0);
        tableChunk.Count = 1;
        AddReturning(plan.Returning, result.Returning, context);
      }
    }
    _ = width;
    return true;
  }

  bool FindUniqueConflict(TableDef table, SqlValue[] values, Transactions.Transaction tx, KeyBuilder keys, out StoreKey existingKey, out byte[] existingValue)
  {
    var codec = writer.Codec;
    foreach (var index in table.Indexes)
    {
      if (!index.Unique || codec.HasNullIn(index, values))
        continue;
      codec.IndexEntry(index, values, [], out var entryKey, out _);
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

  public DmlResult Update(UpdatePlan plan, ExecContext context)
  {
    var table = plan.Table;
    if (table.View != null)
      return UpdateView(plan, context);
    var w = Writer(table);
    var tx = context.Transaction;
    tx.MarkWritten(table);
    var result = new DmlResult { Returning = NewReturning(plan.Returning) };
    var targets = new List<(StoreKey Key, byte[] Value, SqlValue[] Old, SqlValue[] New)>();
    var revisit = plan.Action == ConflictAction.Replace || MayChangeTargets(context, table, TriggerEvent.Update);
    var seen = plan.UpdateOnce ? new HashSet<StoreKey>(Transactions.StoreKeyEquality.Instance) : null;
    plan.Source.Open(context);
    try
    {
      DataChunk chunk;
      while ((chunk = plan.Source.Next(context)) != null)
      {
        var n = chunk.Count;
        if (n == 0)
          continue;
        // Rows read before the first write are held: past a memory limit the statement fails cleanly.
        if (plan.Materialize)
          context.Memory?.Reserve(n * (64L * w.Codec.RowWidth + 48) + 2 * MemoryEstimate.VariableBytes(chunk.Columns, 0, n));
        var sets = new Vector[plan.Sets.Length];
        for (var i = 0; i < sets.Length; ++i)
          sets[i] = plan.Sets[i].Value.Evaluate(chunk, context);
        for (var r = 0; r < n; ++r)
        {
          var old = new SqlValue[w.Codec.RowWidth];
          TableCodec.ReadRow(chunk, r, old);
          var updated = (SqlValue[])old.Clone();
          for (var i = 0; i < sets.Length; ++i)
            updated[plan.Sets[i].Ordinal] = sets[i].Get(r);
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
          if (seen != null && !seen.Add(key))
            continue;
          if (plan.Materialize)
            targets.Add((key, value, old, updated));
          else
            ApplyUpdate(plan, context, key, value, old, updated, result, revisit);
        }
      }
    }
    finally
    {
      plan.Source.Close();
    }
    foreach (var (key, value, old, updated) in targets)
      ApplyUpdate(plan, context, key, value, old, updated, result, revisit);
    return result;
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
  bool MayChangeTargets(ExecContext context, TableDef table, TriggerEvent action) =>
      context.Session?.Catalog.TriggersOf(table.Name).Length > 0 ||
      Keys(context)?.Referencing(table).Any(r =>
          (action == TriggerEvent.Update ? r.Key.OnUpdate : r.Key.OnDelete)
          is ForeignKeyAction.Cascade or ForeignKeyAction.SetNull or ForeignKeyAction.SetDefault) == true;

  bool Refresh(ExecContext context, in StoreKey key, ref byte[] value, SqlValue[] old, out bool changed)
  {
    var tx = context.Transaction;
    changed = false;
    if (!tx.TryGet(in key, out var current))
      return false;
    if (!ReferenceEquals(current, value) || TableCodec.HasOutOfRow(value))
    {
      writer.Codec.DecodeRow(in key, current, old, tx);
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

  void ApplyUpdate(UpdatePlan plan, ExecContext context, StoreKey key, byte[] value, SqlValue[] old, SqlValue[] updated, DmlResult result, bool revisit)
  {
    var table = plan.Table;
    if (revisit)
    {
      if (!Refresh(context, in key, ref value, old, out var changed))
        return;
      if (changed)
      {
        if (plan.RefreshSets)
        {
          ResetChunk(tableChunk);
          PutRow(old, 0);
          tableChunk.Count = 1;
          foreach (var (ordinal, expression) in plan.Sets)
            updated[ordinal] = expression.EvaluateRow(tableChunk, 0, context);
        }
        CopyUnassigned(plan, old, updated);
      }
    }
    ComputeGenerated(plan.Generated, updated, context);
    if (plan.Checks.Length > 0)
    {
      ResetChunk(tableChunk);
      PutRow(updated, 0);
      tableChunk.Count = 1;
      try
      {
        CheckConstraints(plan.Checks, plan.CheckNames, table, context);
      }
      catch (ZoneTreeSqlException e) when (e.Constraint == ZoneTreeSqlConstraint.Check && plan.Action == ConflictAction.Ignore)
      {
        return;
      }
    }
    var action = plan.Action == ConflictAction.Default ? ConflictAction.Abort : plan.Action;
    var before = Triggers(context, table, TriggerTime.Before, TriggerEvent.Update);
    var after = Triggers(context, table, TriggerTime.After, TriggerEvent.Update);
    HashSet<int> setOrdinals = null;
    if (before.Length > 0 || after.Length > 0)
    {
      setOrdinals = plan.Sets.Select(x => x.Ordinal).ToHashSet();
      if (HasReferences(old) || HasReferences(updated))
        ResolveReferences(context.Transaction, old, updated, null);
    }
    if (before.Length > 0)
    {
      if (!Fire(context, table, before, old, updated, setOrdinals) ||
          !Refresh(context, in key, ref value, old, out var changed))
        return;
      if (changed)
      {
        CopyUnassigned(plan, old, updated);
        ComputeGenerated(plan.Generated, updated, context);
      }
    }
    var keys = Keys(context);
    if (keys != null && table.ForeignKeys.Count > 0)
      keys.CheckParents(table, updated, context, setOrdinals ?? plan.Sets.Select(x => x.Ordinal).ToHashSet());
    if (keys != null && keys.Referencing(table).Count > 0 && (HasReferences(old) || HasReferences(updated)))
      ResolveReferences(context.Transaction, old, updated, keys.ReferencedColumns(table));
    if (!writer.Update(context.Transaction, in key, value, old, updated, action))
      return;
    ++result.Changes;
    if (keys != null && keys.Referencing(table).Count > 0)
      keys.ParentChanged(table, old, updated, context);
    if (after.Length > 0)
      Fire(context, table, after, old, updated, setOrdinals);
    if (plan.Returning != null)
    {
      ResetChunk(tableChunk);
      PutRow(updated, 0);
      tableChunk.Count = 1;
      AddReturning(plan.Returning, result.Returning, context);
    }
  }

  // ───────────────────────────── DELETE ─────────────────────────────

  public DmlResult Delete(DeletePlan plan, ExecContext context)
  {
    var table = plan.Table;
    if (table.View != null)
      return DeleteFromView(plan, context);
    var w = Writer(table);
    var tx = context.Transaction;
    tx.MarkWritten(table);
    var result = new DmlResult { Returning = NewReturning(plan.Returning) };
    var targets = new List<(StoreKey Key, byte[] Value, SqlValue[] Old)>();
    plan.Source.Open(context);
    try
    {
      DataChunk chunk;
      while ((chunk = plan.Source.Next(context)) != null)
      {
        // The rows to delete are held until the scan ends: past a memory limit the statement fails cleanly.
        context.Memory?.Reserve(chunk.Count * (32L * w.Codec.RowWidth + 48) + 2 * MemoryEstimate.VariableBytes(chunk.Columns, 0, chunk.Count));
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
    var before = Triggers(context, table, TriggerTime.Before, TriggerEvent.Delete);
    var after = Triggers(context, table, TriggerTime.After, TriggerEvent.Delete);
    foreach (var (key, value, old) in targets)
    {
      // The chunks go with the row: whatever reads a value the scan left unread reads it first.
      if ((before.Length > 0 || after.Length > 0) && HasReferences(old))
        ResolveReferences(tx, old, null, null);
      if (Keys(context) is { } parentKeys && parentKeys.Referencing(table).Count > 0 && HasReferences(old))
        ResolveReferences(tx, old, null, parentKeys.ReferencedColumns(table));
      if (before.Length > 0)
      {
        if (!Fire(context, table, before, old, null, null))
          continue;
        // A BEFORE trigger may have deleted or changed the row.
        if (!tx.TryGet(in key, out var current))
          continue;
        if (!ReferenceEquals(current, value))
        {
          w.Codec.DecodeRow(in key, current, old, tx);
          w.Delete(tx, in key, current, old);
          ++result.Changes;
          if (after.Length > 0)
            Fire(context, table, after, old, null, null);
          continue;
        }
      }
      w.Delete(tx, in key, value, old);
      ++result.Changes;
      var keys = Keys(context);
      if (keys != null && keys.Referencing(table).Count > 0)
        keys.ParentChanged(table, old, null, context);
      if (after.Length > 0)
        Fire(context, table, after, old, null, null);
      if (plan.Returning != null)
      {
        ResetChunk(tableChunk);
        PutRow(old, 0);
        tableChunk.Count = 1;
        AddReturning(plan.Returning, result.Returning, context);
      }
    }
    return result;
  }
}
