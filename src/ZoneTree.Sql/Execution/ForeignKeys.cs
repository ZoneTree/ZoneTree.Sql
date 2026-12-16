using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// Enforces foreign keys for one statement's writes.
/// </summary>
/// <remarks>
/// A child row needs its parent row. Deleting a parent row, or changing its key, applies
/// the foreign key's action to its children. Checks and actions run as SQL statements
/// planned once per statement, so they use indexes, fire triggers and cascade further.
/// Constraints are checked per row, the strictest reading of immediate constraints.
/// </remarks>
internal sealed class ForeignKeyEnforcer
{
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

  readonly Dictionary<ForeignKeyDef, (TableDef Parent, int[] Columns)> parentKeys = [];

  /// <summary>The parent's referenced columns: the named ones, or its primary key.</summary>
  (TableDef Parent, int[] Columns) ParentKey(TableDef child, ForeignKeyDef fk)
  {
    if (parentKeys.TryGetValue(fk, out var cached))
      return cached;
    var parent = catalog.FindTable(fk.ParentTable)
        ?? throw ZoneTreeSqlException.Error($"no such table: main.{fk.ParentTable}");
    return parentKeys[fk] = (parent, ResolveColumns(child, fk, parent));
  }

  internal static int[] ResolveColumns(TableDef child, ForeignKeyDef fk, TableDef parent)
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
    // A named parent key must be unique over all rows under the declared collations.
    bool Matches(KeyColumn[] key) => key.Length == columns.Length &&
        key.All(k => !k.IsExpression && columns.Contains(k.Ordinal) && parent.Columns[k.Ordinal].Collation == k.Collation) &&
        columns.All(c => key.Any(k => k.Ordinal == c));
    if (columns.Length != fk.Columns.Length || (fk.ParentColumns != null &&
        !Matches(parent.Key) && !parent.Indexes.Any(ix => ix.Unique && ix.Where == null && Matches(ix.Columns))))
      throw ZoneTreeSqlException.Error($"foreign key mismatch - \"{child.Name}\" referencing \"{parent.Name}\"");
    return columns;
  }

  (ExecutablePlan Plan, int Parameters) Plan(TableDef table, ForeignKeyDef fk, string kind, Func<string> sql, ExecContext context)
  {
    if (plans.TryGetValue((table, fk, kind), out var plan))
      return plan;
    var text = sql();
    var statement = SqlParser.ParseOne(text);
    var binder = new Binder(catalog, text, null, false);
    var bound = binder.Bind(statement);
    var built = new Planner(database, catalog).Build(bound);
    plan = (built, statement.ParameterSpan.IsEmpty ? 0 : statement.Parameters.Max(p => p.Index));
    plans[(table, fk, kind)] = plan;
    return plan;
  }

  // Both directions of an FK lookup use the parent column's comparison.
  static string ChildPredicate(TableDef child, ForeignKeyDef fk, TableDef parent, int[] columns) =>
      string.Join(" AND ", fk.Columns.Select((c, i) =>
      {
        var name = Quote(child.Columns[c].Name);
        var collation = parent.Columns[columns[i]].Collation;
        if (collation != child.Columns[c].Collation)
          name += " COLLATE " + Quote(collation.Name());
        return $"{name} = ?{i + 1}";
      }));

  KeyBuilder parentKey;

  /// <summary>Checks that a child row's parents exist.</summary>
  public void CheckParents(TableDef child, SqlValue[] row, ExecContext context, SqlValue[] previous = null)
  {
    foreach (var fk in child.ForeignKeys)
    {
      // Generated child keys may change without appearing in SET.
      var changed = previous == null;
      foreach (var c in fk.Columns)
      {
        if (row[c].IsNull)
        {
          changed = false;
          break;
        }
        if (!changed && Expressions.Comparison.Compare(previous[c], row[c], Collation.Binary) != 0)
          changed = true;
      }
      if (!changed)
        continue;
      var (parent, columns) = ParentKey(child, fk);
      if (parent == child && ReferencesSelf(row, fk, parent, columns))
        continue;
      var tx = context.Transaction;
      var args = new SqlValue[columns.Length];
      for (var i = 0; i < fk.Columns.Length; ++i)
        args[i] = row[fk.Columns[i]];
      if (tx.SnapshotIsolation && columns.Length == 1 && columns[0] == parent.RowidColumn && args[0].Type == SqlType.Integer)
      {
        // Protect just the referenced row, including against a concurrent DELETE.
        var key = TableCodec.RowidKey(parentKey ??= new(), parent.StorageId, args[0].Int64);
        if (tx.TryGetForUpdate(in key, out _))
          continue;
      }
      else
      {
        if (tx.SnapshotIsolation)
          tx.ProtectTable(parent);
        var (plan, _) = Plan(child, fk, "parent", () =>
            $"SELECT 1 FROM {Quote(parent.Name)} WHERE " +
            string.Join(" AND ", columns.Select((c, i) => $"{Quote(parent.Columns[c].Name)} = ?{i + 1}")) + " LIMIT 1", context);
        if (Exists((QueryPlan)plan, args, context))
          continue;
      }
      if (IsDeferred(fk, context))
      {
        context.Session.DeferKey(child, fk, args);
        continue;
      }
      throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.ForeignKey, "FOREIGN KEY constraint failed");
    }
  }

  static bool ReferencesSelf(SqlValue[] row, ForeignKeyDef fk, TableDef parent, int[] columns)
  {
    for (var i = 0; i < columns.Length; ++i)
    {
      var column = parent.Columns[columns[i]];
      var v = row[fk.Columns[i]];
      if (v.Type != column.Type)
        v = Expressions.Conversions.ConvertImplicit(v, column.Type);
      if (Expressions.Comparison.Compare(v, row[column.Ordinal], column.Collation) != 0)
        return false;
    }
    return true;
  }

  /// <summary>
  /// A deferred key is checked when the transaction commits, or when an autocommit
  /// statement ends: DEFERRABLE INITIALLY DEFERRED, or PRAGMA defer_foreign_keys.
  /// </summary>
  static bool IsDeferred(ForeignKeyDef fk, ExecContext context) =>
      context.Session != null && (fk.Deferred || context.Session.DeferForeignKeys);

  /// <summary>
  /// Whether a deferred key is violated now: rows of the child hold the values and no
  /// parent row has them. Later statements of the transaction may have fixed either side.
  /// </summary>
  public bool Violated(TableDef child, ForeignKeyDef fk, SqlValue[] values, ExecContext context)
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
    var (parent, columns) = ParentKey(child, fk);
    var where = ChildPredicate(child, fk, parent, columns);
    var (childPlan, childCount) = Plan(child, fk, "child", () => $"SELECT 1 FROM {Quote(child.Name)} WHERE {where} LIMIT 1", context);
    var args = new SqlValue[childCount];
    Array.Copy(values, args, Math.Min(values.Length, childCount));
    if (!Exists((QueryPlan)childPlan, args, context))
      return false;
    var (parentPlan, parentCount) = Plan(child, fk, "parent", () =>
        $"SELECT 1 FROM {Quote(parent.Name)} WHERE " +
        string.Join(" AND ", columns.Select((c, i) => $"{Quote(parent.Columns[c].Name)} = ?{i + 1}")) + " LIMIT 1", context);
    args = new SqlValue[parentCount];
    Array.Copy(values, args, Math.Min(values.Length, parentCount));
    return !Exists((QueryPlan)parentPlan, args, context);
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

  static bool LosesKey(TableDef parent, int[] columns, SqlValue[] oldRow, SqlValue[] next)
  {
    var changed = next == null;
    foreach (var column in columns)
    {
      if (oldRow[column].IsNull)
        return false;
      if (!changed && (next[column].IsNull ||
          Expressions.Comparison.Compare(oldRow[column], next[column], parent.Columns[column].Collation) != 0))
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
      var (_, columns) = ParentKey(child, fk);
      var action = newRow == null ? fk.OnDelete : fk.OnUpdate;
      // A NULL parent key cannot be referenced. A replacement restoring the
      // same key satisfies NO ACTION, but still runs RESTRICT and cascades.
      var compare = newRow ?? (action == ForeignKeyAction.NoAction ? replacement : null);
      if (!LosesKey(parent, columns, oldRow, compare))
        continue;
      if (context.Transaction.SnapshotIsolation)
        context.Transaction.ProtectTable(child);
      var oldKey = new SqlValue[columns.Length];
      for (var i = 0; i < columns.Length; ++i)
        oldKey[i] = oldRow[columns[i]];
      var where = ChildPredicate(child, fk, parent, columns);
      switch (action)
      {
        case ForeignKeyAction.Cascade when newRow == null:
          RunDml(child, fk, "cascade-delete", () => $"DELETE FROM {Quote(child.Name)} WHERE {where}", oldKey, context);
          break;
        case ForeignKeyAction.Cascade:
          {
            var n = fk.Columns.Length;
            var sets = string.Join(", ", fk.Columns.Select((c, i) => $"{Quote(child.Columns[c].Name)} = ?{n + i + 1}"));
            RunDml(child, fk, "cascade-update", () => $"UPDATE OR ABORT {Quote(child.Name)} SET {sets} WHERE {where}",
                [.. oldKey, .. columns.Select(c => newRow[c])], context);
            break;
          }
        case ForeignKeyAction.SetNull:
          {
            var sets = string.Join(", ", fk.Columns.Select(c => $"{Quote(child.Columns[c].Name)} = NULL"));
            RunDml(child, fk, "set-null", () => $"UPDATE OR ABORT {Quote(child.Name)} SET {sets} WHERE {where}", oldKey, context);
            break;
          }
        case ForeignKeyAction.SetDefault:
          {
            var sets = string.Join(", ", fk.Columns.Select(c => $"{Quote(child.Columns[c].Name)} = {child.Columns[c].DefaultSql ?? "NULL"}"));
            RunDml(child, fk, "set-default", () => $"UPDATE OR ABORT {Quote(child.Name)} SET {sets} WHERE {where}", oldKey, context);
            break;
          }
        default:
          {
            var (plan, count) = Plan(child, fk, "child", () => $"SELECT 1 FROM {Quote(child.Name)} WHERE {where} LIMIT 1", context);
            var args = new SqlValue[count];
            Array.Copy(oldKey, args, oldKey.Length);
            if (!Exists((QueryPlan)plan, args, context))
              break;
            // RESTRICT is checked at once even when the key is deferred, as in SQLite.
            if (action != ForeignKeyAction.Restrict && IsDeferred(fk, context))
            {
              context.Session.DeferKey(child, fk, oldKey);
              break;
            }
            throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.ForeignKey, "FOREIGN KEY constraint failed");
          }
      }
      // A BEFORE trigger can suppress a cascade. SET DEFAULT can also
      // leave the original child key unchanged, skipping its normal check.
      if ((action == ForeignKeyAction.SetDefault ||
           action is ForeignKeyAction.Cascade or ForeignKeyAction.SetNull && catalog.TriggersOf(child.Name).Length != 0) &&
          (replacement == null || LosesKey(parent, columns, oldRow, replacement)) &&
          Violated(child, fk, oldKey, context))
      {
        if (!IsDeferred(fk, context))
          throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.ForeignKey, "FOREIGN KEY constraint failed");
        context.Session.DeferKey(child, fk, oldKey);
      }
    }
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
    var all = new SqlValue[count];
    Array.Copy(args, all, Math.Min(args.Length, count));
    var saved = context.Parameters;
    var execution = context.ExecutionId;
    context.Parameters = Convert(all, plan.Bound.ParameterTypes);
    context.NewExecution(database.NextExecutionId());
    try
    {
      switch (plan)
      {
        case UpdatePlan u:
          nested.Update(u, context);
          break;
        case DeletePlan d:
          nested.Delete(d, context);
          break;
      }
    }
    finally
    {
      context.Parameters = saved;
      context.ExecutionId = execution;
    }
  }
}
