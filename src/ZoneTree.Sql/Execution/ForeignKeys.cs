using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Transactions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// Enforces foreign keys for one statement's writes.
/// </summary>
/// <remarks>
/// A child row needs its parent row. Deleting a parent row, or changing its key, applies
/// the foreign key's action to its children. Parent checks probe the unique key directly.
/// Child actions use SQL plans so they use indexes, fire triggers and cascade further.
/// Only unresolved references need a second check when the statement or transaction ends.
/// </remarks>
internal sealed class ForeignKeyEnforcer
{
  const string CascadeUpdate = "cascade-update";

  readonly ZoneTreeSqlDatabase database;

  readonly CatalogSnapshot catalog;

  readonly Dictionary<(TableDef, ForeignKeyDef, string), (ExecutablePlan Plan, int Parameters)> plans = [];

  readonly DmlExecutor nested;

  public ForeignKeyEnforcer(ZoneTreeSqlDatabase database, CatalogSnapshot catalog)
  {
    this.database = database;
    this.catalog = catalog;
    nested = new DmlExecutor(database);
  }

  static string Quote(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

  readonly Dictionary<ForeignKeyDef, ParentLookup> parentKeys = [];

  /// <summary>The parent's referenced columns: the named ones, or its primary key.</summary>
  ParentLookup ParentKey(TableDef child, ForeignKeyDef fk)
  {
    if (parentKeys.TryGetValue(fk, out var cached))
      return cached;
    var parent = catalog.FindTable(fk.ParentTable)
        ?? throw ZoneTreeSqlException.Error($"no such table: {(child.Temporary ? "temp" : "main")}.{fk.ParentTable}");
    return parentKeys[fk] = new ParentLookup(child, fk, parent, catalog);
  }

  // Shared by write checks and foreign_key_check. The referenced columns can
  // be in a different order than their unique index. Reuse its codec and row.
  sealed class ParentLookup
  {
    public readonly TableDef Parent;
    public readonly int[] Columns;
    public bool CheckedAllRows;
    readonly IndexDef index;
    readonly int rowidSource;
    TableCodec codec;
    SqlValue[] keyRow;
    long? trackedExecution;

    public ParentLookup(TableDef child, ForeignKeyDef fk, TableDef parent, CatalogSnapshot catalog)
    {
      Parent = parent;
      Columns = ResolveColumns(child, fk, parent, out index);
      // The named reference fills the declared column. A secondary index
      // on rowid reads its value from the extra slot just like the row key.
      rowidSource = index == null ? parent.RowidColumn : -1;
      if (index != null && parent.RowidColumn >= 0)
        foreach (var key in index.Columns)
          if (key.Ordinal == parent.ColumnCount)
            rowidSource = parent.RowidColumn;
      if (index != null && parent.HasVirtualColumns)
        VirtualColumns.RequireCurrentIndex(index, catalog);
    }

    public bool Exists(Transaction tx, SqlValue[] values, int[] ordinals, long? writeExecution)
    {
      // REINDEX can move a protected key to a new storage range. Register
      // the definition once per write attempt or foreign_key_check scan.
      if (keyRow == null || trackedExecution != writeExecution)
      {
        Parent.RequireVisible(tx.SnapshotTimestamp);
        if (writeExecution.HasValue)
          tx.TrackWriteDependency(Parent);
        else
          tx.TrackSerializableRead(Parent);
        trackedExecution = writeExecution;
        codec ??= new TableCodec(Parent);
        keyRow ??= new SqlValue[codec.RowWidth];
      }
      var checking = !writeExecution.HasValue;
      for (var i = 0; i < Columns.Length; ++i)
      {
        ref readonly var value = ref values[ordinals == null ? i : ordinals[i]];
        var ordinal = Columns[i];
        var type = Parent.Columns[ordinal].Type;
        if (value.Type == type)
          keyRow[ordinal] = value;
        else if (checking || value.Type != SqlType.Text && Expressions.Comparison.CanLoseEquality(value.Type, type))
        {
          if (!Expressions.Comparison.TryEqualityKey(value, type, out keyRow[ordinal]))
            return false;
        }
        else
        {
          // Writes reject malformed text immediately. A valid spelling of
          // NaN converts to NULL, which cannot match a parent key.
          keyRow[ordinal] = Expressions.Conversions.ConvertImplicit(value, type);
          if (keyRow[ordinal].IsNull)
            return false;
        }
      }
      if (rowidSource >= 0)
        keyRow[codec.RowidSlot] = keyRow[rowidSource];
      var key = index == null ? codec.RowKey(keyRow) : codec.UniqueLookupKey(index, keyRow);
      return !checking && tx.SnapshotIsolation ? tx.TryGetForUpdate(in key, out _) : tx.TryGet(in key, out _);
    }
  }

  // Share the same row and key decoding for foreign_key_check and for
  // deferred constraints whose parent was rebuilt during a migration.
  internal static IEnumerable<(SqlValue Rowid, string Parent, int Id)> Violations(
      TableDef table, IReadOnlyList<ForeignKeyDef> keys, CatalogSnapshot catalog, Transaction tx, Interruption interruption)
  {
    table.RequireVisible(tx.SnapshotTimestamp);
    tx.TrackSerializableRead(table);
    var codec = new TableCodec(table);
    var needed = new bool[codec.RowWidth];
    var row = new SqlValue[codec.RowWidth];
    var lookups = new ParentLookup[keys.Count];
    for (var i = 0; i < lookups.Length; ++i)
    {
      var fk = keys[i];
      foreach (var c in fk.Columns)
        needed[c] = true;
      if (catalog.FindTable(fk.ParentTable) is { } parent)
        lookups[i] = new(table, fk, parent, catalog);
    }
    var virtuals = VirtualColumns.ForRead(table, catalog, needed);
    // Scan once in rowid order. Even rowid, oid and _rowid_ can all be
    // ordinary user columns, so read the actual rowid from the storage key.
    var prefix = new KeyBuilder();
    prefix.WriteInt64(table.StorageId);
    var lower = prefix.ToKey();
    prefix.AppendPrefixEnd();
    var upper = prefix.ToKey();
    using var it = tx.CreateIterator(false, 64, false);
    it.Seek(in lower, in upper, false);
    while (it.Next())
    {
      var key = it.CurrentKey;
      if (StoreKey.Compare(in key, in upper) >= 0)
        break;
      interruption.Check();
      codec.DecodeRow(in key, it.CurrentValue, row, tx, needed: needed, virtuals: virtuals);
      for (var i = lookups.Length - 1; i >= 0; --i)
      {
        var fk = keys[i];
        var missing = false;
        foreach (var c in fk.Columns)
          missing |= row[c].IsNull;
        if (missing || lookups[i]?.Exists(tx, row, fk.Columns, writeExecution: null) == true)
          continue;
        yield return (table.IsRowidTable ? row[codec.RowidSlot] : SqlValue.NullOf(SqlType.Integer),
            fk.ParentTable, lookups.Length - 1 - i);
      }
    }
  }

  static int[] ResolveColumns(TableDef child, ForeignKeyDef fk, TableDef parent, out IndexDef index)
  {
    int[] columns;
    if (fk.ParentColumns == null)
    {
      if (parent.IsRowidTable && parent.RowidColumn < 0)
        throw ZoneTreeSqlException.Error($"foreign key mismatch - \"{child.Name}\" referencing \"{parent.Name}\"");
      columns = parent.IsRowidTable ? [parent.RowidColumn] : parent.Key.Select(k => k.Ordinal).ToArray();
    }
    else
      columns = fk.ParentColumns.Select(c => parent.FindColumn(c)?.Ordinal ?? throw ZoneTreeSqlException.Error($"foreign key mismatch - \"{child.Name}\" referencing \"{parent.Name}\"")).ToArray();
    // Both the parent lookup and ON UPDATE CASCADE assign one value per column.
    // Repeated destinations would silently overwrite an earlier component.
    static bool Repeats(int[] ordinals)
    {
      for (var i = 1; i < ordinals.Length; ++i)
        if (ordinals.AsSpan(0, i).Contains(ordinals[i]))
          return true;
      return false;
    }

    // A named parent key must be unique over all rows under the declared collations.
    bool Matches(KeyColumn[] key)
    {
      if (key.Length != columns.Length)
        return false;
      // The target columns are distinct, so each must match one key part.
      foreach (var column in columns)
      {
        var i = 0;
        while (i < key.Length && parent.ResolveRowidAlias(key[i].Ordinal) != column)
          ++i;
        if (i == key.Length || parent.Columns[column].KeyCollation != key[i].Collation)
          return false;
      }
      return true;
    }
    index = null;
    if (columns.Length != fk.Columns.Length || Repeats(columns) || Repeats(fk.Columns) ||
        (fk.ParentColumns != null && !Matches(parent.Key) &&
        (index = parent.Indexes.Find(ix => ix.Unique && ix.Where == null && Matches(ix.Columns))) == null))
      throw ZoneTreeSqlException.Error($"foreign key mismatch - \"{child.Name}\" referencing \"{parent.Name}\"");
    return columns;
  }

  (ExecutablePlan Plan, int Parameters) Plan(TableDef table, ForeignKeyDef fk, string kind, Func<string> sql, ExecContext context)
  {
    if (plans.TryGetValue((table, fk, kind), out var plan))
      return plan;
    var text = sql();
    var statement = SqlParser.ParseOne(text);
    // Only the generated predicate uses foreign key conversions. In
    // particular, a SET DEFAULT expression retains its own CAST semantics.
    if (text.Contains("CAST(", StringComparison.Ordinal))
    {
      var predicate = statement switch
      {
        SelectStatement { Query.Body: SelectCore select } => select.Where,
        UpdateStatement update => update.Where,
        DeleteStatement delete => delete.Where,
        _ => null,
      };
      foreach (var expr in SqlNodes.Descendants(predicate))
        if (expr is CastExpr cast)
          cast.ForeignKeyComparison = true;
    }
    var binder = new Binder(catalog, text, null, false);
    var bound = binder.Bind(statement);
    binder.RequireVisibleRelations(context.Transaction);
    var built = new Planner(database, catalog).Build(bound);
    plan = (built, statement.ParameterSpan.IsEmpty ? 0 : statement.Parameters.Max(p => p.Index));
    plans[(table, fk, kind)] = plan;
    return plan;
  }

  // REFERENCES parent probes the primary key in key order, including any
  // COLLATE overrides. Named targets must match the column declarations.
  static Collation ParentCollation(TableDef parent, ForeignKeyDef fk, int[] columns, int i) =>
      fk.ParentColumns == null ? parent.Key[i].Collation : parent.Columns[columns[i]].KeyCollation;

  static string ChildPredicate(TableDef child, ForeignKeyDef fk, TableDef parent, int[] columns, bool originalChild = false) =>
      string.Join(" AND ", fk.Columns.Select((c, i) =>
      {
        var name = Quote(child.Columns[c].Name);
        var target = parent.Columns[columns[i]];
        var source = child.Columns[c].Type;
        var convert = target.Type != source && !(originalChild && Expressions.Comparison.CanLoseEquality(source, target.Type));
        if (convert)
          name = $"CAST({name} AS {target.Type.DeclaredName()})";
        var collation = ParentCollation(parent, fk, columns, i);
        if (target.Type == SqlType.Text && (convert || collation != child.Columns[c].Collation))
          name += " COLLATE " + Quote(collation.Name());
        return $"{name} = ?{i + 1}";
      }));

  /// <summary>Checks that a child row's parents exist.</summary>
  public void CheckParents(TableDef child, SqlValue[] row, ExecContext context, SqlValue[] previous = null, ForeignKeyDef cascadeKey = null)
  {
    foreach (var fk in child.ForeignKeys)
    {
      // The parent changed in a cascade even when conversion or rounding
      // leaves the stored child value unchanged. Always check that key.
      var changed = previous == null || fk == cascadeKey;
      var hasNull = false;
      for (var i = 0; i < fk.Columns.Length; ++i)
      {
        var c = fk.Columns[i];
        if (!changed)
        {
          changed = Expressions.Comparison.Compare(previous[c], row[c], Collation.Binary) != 0;
          if (!changed && !row[c].IsNull && Expressions.Comparison.DifferentNumericRepresentation(previous[c], row[c]))
          {
            var parent = ParentKey(child, fk);
            changed = parent.Parent.Columns[parent.Columns[i]].Type == SqlType.Text;
          }
        }
        hasNull |= row[c].IsNull;
        if (changed && hasNull)
          break;
      }
      if (!changed)
        continue;
      // A NULL component exempts the row from the lookup only after the key definition is valid.
      var lookup = ParentKey(child, fk);
      if (hasNull || (lookup.Parent == child && ReferencesSelf(row, fk, child, lookup.Columns)))
        continue;
      // Rows restored by cascade triggers disappear with the dropped table.
      if (lookup.Parent.ObjectId != context.DroppingTableId && lookup.Exists(context.Transaction, row, fk.Columns, context.ExecutionId))
        continue;
      var args = new SqlValue[fk.Columns.Length];
      for (var i = 0; i < args.Length; ++i)
        args[i] = row[fk.Columns[i]];
      context.Session.QueueKey(context, child, fk, args, lookup.Parent.ObjectId);
    }
  }

  static bool ReferencesSelf(SqlValue[] row, ForeignKeyDef fk, TableDef parent, int[] columns)
  {
    for (var i = 0; i < columns.Length; ++i)
    {
      var column = parent.Columns[columns[i]];
      var value = row[fk.Columns[i]];
      var v = value;
      if (value.Type != column.Type && !Expressions.Comparison.TryEqualityKey(value, column.Type, out v))
        return false;
      if (Expressions.Comparison.Compare(v, row[column.Ordinal], ParentCollation(parent, fk, columns, i)) != 0)
        return false;
    }
    return true;
  }

  /// <summary>
  /// Whether a queued key is violated now. Later rows or statements may have fixed either side.
  /// </summary>
  public bool Violated(TableDef child, ForeignKeyDef fk, SqlValue[] values, ExecContext context, int parentId = 0)
  {
    // Resolve a queued constraint against the current schema. A column may
    // have moved, either table may have been renamed, or the key may be gone.
    var current = catalog.FindTable(child.Name);
    if (current != child)
    {
      if (current?.ObjectId != child.ObjectId)
        current = catalog.Tables.Values.FirstOrDefault(t => t.ObjectId == child.ObjectId);
      if (current == null)
        return false;
      var identity = fk.Identity;
      fk = current.ForeignKeys.Find(k => k.Identity == identity);
      if (fk == null)
        return false;
      child = current;
    }
    if (catalog.FindTable(fk.ParentTable) == null)
    {
      var (remaining, _) = Plan(child, fk, "missing-parent", () =>
          $"SELECT 1 FROM {Quote(child.Name)} WHERE " +
          string.Join(" AND ", fk.Columns.Select(c => $"{Quote(child.Columns[c].Name)} IS NOT NULL")) + " LIMIT 1", context);
      return Exists((QueryPlan)remaining, [], context);
    }
    var lookup = ParentKey(child, fk);
    // A replacement parent can change the type or collation that made a
    // stored child match the queued key. Check the actual rows once per
    // constraint in this commit attempt, even if many keys were queued.
    if (lookup.CheckedAllRows)
      return false;
    if (parentId != 0 && parentId != lookup.Parent.ObjectId)
    {
      if (context.Transaction.SnapshotIsolation)
        context.Transaction.ProtectTable(child);
      if (Violations(child, [fk], catalog, context.Transaction, context.Interruption).Any())
        return true;
      lookup.CheckedAllRows = true;
      return false;
    }
    // A later row may have supplied the parent. Probe its unique key before
    // looking for children, which can require a scan for every missing key.
    if (lookup.Parent.ObjectId != context.DroppingTableId && lookup.Exists(context.Transaction, values, null, context.ExecutionId))
      return false;
    // A queued child key may have no exact parent representation. Look
    // for the original value, even if an adjacent valid child remains.
    for (var i = 0; i < values.Length; ++i)
      if (Expressions.Comparison.CanLoseEquality(values[i].Type, lookup.Parent.Columns[lookup.Columns[i]].Type))
        return HasChild(child, fk, lookup, values, context, originalChild: true);
    return HasChild(child, fk, lookup, values, context);
  }

  bool HasChild(TableDef child, ForeignKeyDef fk, ParentLookup lookup, SqlValue[] values, ExecContext context, bool originalChild = false)
  {
    // A negative lookup can depend on the child's secondary index too.
    context.Transaction.TrackWriteDependency(child);
    var (childPlan, _) = Plan(child, fk, originalChild ? "original-child" : "child", () =>
        $"SELECT 1 FROM {Quote(child.Name)} WHERE {ChildPredicate(child, fk, lookup.Parent, lookup.Columns, originalChild)} LIMIT 1", context);
    return Exists((QueryPlan)childPlan, values, context);
  }

  bool Exists(QueryPlan plan, SqlValue[] args, ExecContext context)
  {
    var saved = context.Parameters;
    context.Parameters = Convert(args, plan.Bound.ParameterTypes);
    try
    {
      plan.Root.Open(context);
      try
      {
        DataChunk chunk;
        while ((chunk = plan.Root.Next(context)) != null)
        {
          if (chunk.Count > 0)
            return true;
        }
        return false;
      }
      finally
      {
        plan.Root.Close();
      }
    }
    finally
    {
      context.Parameters = saved;
    }
  }

  static SqlValue[] Convert(SqlValue[] args, SqlType[] types)
  {
    var result = new SqlValue[args.Length];
    for (var i = 0; i < args.Length; ++i)
    {
      var t = i < types.Length ? types[i] : SqlType.Null;
      result[i] = t == SqlType.Null || args[i].IsNull || args[i].Type == t ? args[i] : Expressions.Conversions.ConvertImplicit(args[i], t);
    }
    return result;
  }

  readonly Dictionary<TableDef, List<(TableDef, ForeignKeyDef)>> referencing = [];

  /// <summary>The foreign keys of other tables that reference a table.</summary>
  public List<(TableDef Child, ForeignKeyDef Key)> Referencing(TableDef parent)
  {
    if (referencing.TryGetValue(parent, out var cached))
      return cached;
    var result = new List<(TableDef, ForeignKeyDef)>();
    referencing[parent] = result;
    foreach (var t in catalog.Tables.Values)
    {
      foreach (var fk in t.ForeignKeys)
      {
        if (string.Equals(fk.ParentTable, parent.Name, StringComparison.OrdinalIgnoreCase))
          result.Add((t, fk));
      }
    }
    return result;
  }

  /// <summary>The parent's columns that other tables' foreign keys reference: <see cref="ParentChanged"/> reads them.</summary>
  public HashSet<int> ReferencedColumns(TableDef parent)
  {
    var result = new HashSet<int>();
    foreach (var (child, fk) in Referencing(parent))
      result.UnionWith(ParentKey(child, fk).Columns);
    return result;
  }

  static bool LosesKey(TableDef parent, ForeignKeyDef fk, int[] columns, SqlValue[] oldRow, SqlValue[] next)
  {
    var changed = next == null;
    for (var i = 0; i < columns.Length; ++i)
    {
      var column = columns[i];
      if (oldRow[column].IsNull)
        return false;
      if (!changed && (next[column].IsNull ||
          Expressions.Comparison.Compare(oldRow[column], next[column], ParentCollation(parent, fk, columns, i)) != 0))
        changed = true;
    }
    return changed;
  }

  /// <summary>
  /// Applies the actions of the foreign keys that reference a parent row that was deleted
  /// (newRow null) or whose key changed.
  /// </summary>
  public void ParentChanged(TableDef parent, SqlValue[] oldRow, SqlValue[] newRow, ExecContext context, SqlValue[] replacement = null)
  {
    foreach (var (child, fk) in Referencing(parent))
    {
      var lookup = ParentKey(child, fk);
      var columns = lookup.Columns;
      var action = newRow == null ? fk.OnDelete : fk.OnUpdate;
      // A NULL parent key cannot be referenced. A replacement restoring the
      // same key satisfies NO ACTION, but still runs RESTRICT and cascades.
      var compare = newRow ?? (action == ForeignKeyAction.NoAction ? replacement : null);
      if (!LosesKey(parent, fk, columns, oldRow, compare))
        continue;
      if (context.Transaction.SnapshotIsolation)
        context.Transaction.ProtectTable(child);
      var oldKey = new SqlValue[columns.Length];
      for (var i = 0; i < columns.Length; ++i)
        oldKey[i] = oldRow[columns[i]];
      string Where() => ChildPredicate(child, fk, parent, columns);
      switch (action)
      {
        case ForeignKeyAction.Cascade when newRow == null:
          RunDml(child, fk, "cascade-delete", () => $"DELETE FROM {Quote(child.Name)} WHERE {Where()}", oldKey, context);
          break;
        case ForeignKeyAction.Cascade:
          CascadeChildKey(child, fk, lookup, oldKey, newRow, context);
          break;
        case ForeignKeyAction.SetNull:
          {
            var sets = string.Join(", ", fk.Columns.Select(c => $"{Quote(child.Columns[c].Name)} = NULL"));
            RunDml(child, fk, "set-null", () => $"UPDATE OR ABORT {Quote(child.Name)} SET {sets} WHERE {Where()}", oldKey, context);
            break;
          }
        case ForeignKeyAction.SetDefault:
          {
            var sets = string.Join(", ", fk.Columns.Select(c => $"{Quote(child.Columns[c].Name)} = {child.Columns[c].DefaultSql ?? "NULL"}"));
            RunDml(child, fk, "set-default", () => $"UPDATE OR ABORT {Quote(child.Name)} SET {sets} WHERE {Where()}", oldKey, context);
            break;
          }
        default:
          {
            if (!HasChild(child, fk, lookup, oldKey, context))
              break;
            context.Session.QueueKey(context, child, fk, oldKey, parent.ObjectId, action);
            break;
          }
      }
      // A BEFORE trigger can suppress a cascade. SET DEFAULT can also
      // leave the original child key unchanged, skipping its normal check.
      if ((action == ForeignKeyAction.SetDefault ||
           action is ForeignKeyAction.Cascade or ForeignKeyAction.SetNull && context.Session.Catalog.TriggersOf(child.ObjectId).Length != 0) &&
          (replacement == null || LosesKey(parent, fk, columns, oldRow, replacement)))
        CheckRemaining(child, fk, oldKey, context);
    }
  }

  void CascadeChildKey(TableDef child, ForeignKeyDef fk, ParentLookup lookup, SqlValue[] oldKey, SqlValue[] newRow, ExecContext context)
  {
    var n = oldKey.Length;
    var args = new SqlValue[2 * n];
    oldKey.CopyTo(args, 0);
    for (var i = 0; i < n; ++i)
    {
      ref readonly var value = ref newRow[lookup.Columns[i]];
      var column = child.Columns[fk.Columns[i]];
      if (value.Type == column.Type)
        args[n + i] = value;
      else if (!Expressions.Conversions.TryConvertImplicit(value, column.Type, out args[n + i]) ||
          !value.IsNull && args[n + i].IsNull)
      {
        // Only a matching child needs the assignment. Avoid an extra
        // lookup when the new key can be stored.
        if (!HasChild(child, fk, lookup, oldKey, context))
          return;
        throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.DataType,
            $"cannot cascade {value.Type.DeclaredName()} key to {column.Type.DeclaredName()} column {child.Name}.{column.Name}");
      }
    }
    RunDml(child, fk, CascadeUpdate, () =>
    {
      var sets = string.Join(", ", fk.Columns.Select((c, i) => $"{Quote(child.Columns[c].Name)} = ?{n + i + 1}"));
      var where = ChildPredicate(child, fk, lookup.Parent, lookup.Columns);
      return $"UPDATE OR ABORT {Quote(child.Name)} SET {sets} WHERE {where}";
    }, args, context);
  }

  // REPLACE may have relied on the incoming key to satisfy a displaced row's
  // children. A cascade can remove the update target or change that key.
  public void CheckReplacement(TableDef parent, SqlValue[] proposed, SqlValue[] actual, ExecContext context)
  {
    foreach (var (child, fk) in Referencing(parent))
    {
      var columns = ParentKey(child, fk).Columns;
      if (!LosesKey(parent, fk, columns, proposed, actual))
        continue;
      if (context.Transaction.SnapshotIsolation)
        context.Transaction.ProtectTable(child);
      var key = new SqlValue[columns.Length];
      for (var i = 0; i < columns.Length; ++i)
        key[i] = proposed[columns[i]];
      CheckRemaining(child, fk, key, context);
    }
  }

  void CheckRemaining(TableDef child, ForeignKeyDef fk, SqlValue[] key, ExecContext context)
  {
    if (!Violated(child, fk, key, context))
      return;
    context.Session.QueueKey(context, child, fk, key, ParentKey(child, fk).Parent.ObjectId);
  }

  void RunDml(TableDef child, ForeignKeyDef fk, string kind, Func<string> sql, SqlValue[] args, ExecContext context)
  {
    // An action runs inside the statement that changed the parent, as a trigger does: a chain of them nests.
    DmlExecutor.EnterTrigger(context);
    try
    {
      RunAction(child, fk, kind, sql, args, context);
    }
    catch (ZoneTreeSqlException e) when (e.Resolution == ConflictAction.Fail)
    {
      // A nested FAIL may have interrupted a cascade after the parent write.
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Constraint, e.Message, e);
    }
    finally
    {
      --context.TriggerDepth;
    }
  }

  void RunAction(TableDef child, ForeignKeyDef fk, string kind, Func<string> sql, SqlValue[] args, ExecContext context)
  {
    var (plan, count) = Plan(child, fk, kind, sql, context);
    if (args.Length != count)
      Array.Resize(ref args, count);
    var saved = context.Parameters;
    var execution = context.ExecutionId;
    context.Parameters = kind == CascadeUpdate ? args : Convert(args, plan.Bound.ParameterTypes);
    // Cascades are part of the same statement, including its 'now' value.
    context.ExecutionId = database.NextExecutionId();
    try
    {
      var changes = nested.RunNested(plan, context, kind == CascadeUpdate ? fk : null);
      // Nested actions may themselves have advanced the counter.
      context.Session.TotalChanges += changes;
    }
    finally
    {
      context.Parameters = saved;
      context.ExecutionId = execution;
    }
  }
}
