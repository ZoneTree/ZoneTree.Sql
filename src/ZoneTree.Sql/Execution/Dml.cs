using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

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
  readonly ZoneSqlDatabase database;

  TableWriter writer;

  DataChunk tableChunk;

  SqlValue[] row;

  SqlValue[] oldRow;

  static readonly DataChunk Empty = new(Array.Empty<SqlType>(), 1);

  public DmlExecutor(ZoneSqlDatabase database)
  {
    this.database = database;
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
      tableChunk = new DataChunk([.. types]);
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
          throw new ZoneSqlException(ZoneSqlConstraint.Check, $"CHECK constraint failed: {names[i]}");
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
    rows.Append(chunk);
  }

  // ───────────────────────────── INSERT ─────────────────────────────

  public DmlResult Insert(InsertPlan plan, ExecContext context)
  {
    var table = plan.Table;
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
          row[plan.Targets[i]] = expressions[i].Evaluate(Empty, context).Get(0);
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
      values[o] = d == null ? SqlValue.NullOf(table.Columns[o].Type) : d.Evaluate(Empty, context).Get(0);
    }
    if (table.IsRowidTable && !targeted[table.Columns.Length])
      values[table.Columns.Length] = SqlValue.NullOf(SqlType.Integer);
  }

  void InsertRow(InsertPlan plan, ExecContext context, SqlValue[] values, DmlResult result)
  {
    var table = plan.Table;
    var w = writer;
    var tx = context.Transaction;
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
      catch (ZoneSqlException e) when (e.Constraint == ZoneSqlConstraint.Check && plan.Action == ConflictAction.Ignore)
      {
        return;
      }
    }
    var action = plan.Action == ConflictAction.Default ? ConflictAction.Abort : plan.Action;
    if (!w.Insert(tx, values, action))
      return;
    ++result.Changes;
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
    codec.DecodeRow(in existingKey, existingValue, oldRow);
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
    var w = Writer(table);
    var tx = context.Transaction;
    tx.MarkWritten(table);
    var result = new DmlResult { Returning = NewReturning(plan.Returning) };
    var targets = new List<(StoreKey Key, byte[] Value, SqlValue[] Old, SqlValue[] New)>();
    plan.Source.Open(context);
    try
    {
      DataChunk chunk;
      while ((chunk = plan.Source.Next(context)) != null)
      {
        var n = chunk.Count;
        if (n == 0)
          continue;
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
          if (plan.Materialize)
            targets.Add((key, value, old, updated));
          else
            ApplyUpdate(plan, context, key, value, old, updated, result);
        }
      }
    }
    finally
    {
      plan.Source.Close();
    }
    foreach (var (key, value, old, updated) in targets)
      ApplyUpdate(plan, context, key, value, old, updated, result);
    return result;
  }

  void ApplyUpdate(UpdatePlan plan, ExecContext context, StoreKey key, byte[] value, SqlValue[] old, SqlValue[] updated, DmlResult result)
  {
    var table = plan.Table;
    if (plan.Checks.Length > 0)
    {
      ResetChunk(tableChunk);
      PutRow(updated, 0);
      tableChunk.Count = 1;
      try
      {
        CheckConstraints(plan.Checks, plan.CheckNames, table, context);
      }
      catch (ZoneSqlException e) when (e.Constraint == ZoneSqlConstraint.Check && plan.Action == ConflictAction.Ignore)
      {
        return;
      }
    }
    var action = plan.Action == ConflictAction.Default ? ConflictAction.Abort : plan.Action;
    if (!writer.Update(context.Transaction, in key, value, old, updated, action))
      return;
    ++result.Changes;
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
    foreach (var (key, value, old) in targets)
    {
      w.Delete(tx, in key, value, old);
      ++result.Changes;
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
