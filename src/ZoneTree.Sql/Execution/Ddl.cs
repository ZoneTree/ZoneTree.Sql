using System.Buffers;
using System.Runtime.CompilerServices;
using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Transactions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// Executes DDL inside a transaction, changing a catalog builder that is published
/// when the transaction commits (docs/design.md §5.6).
/// </summary>
internal sealed class DdlExecutor
{
  readonly ZoneTreeSqlDatabase database;

  readonly Transaction tx;

  readonly CatalogBuilder catalog;

  readonly string sql;

  /// <summary>The tables this DDL replaced or created, whose versions are set at commit.</summary>
  public readonly List<TableDef> Changed;

  // Earlier statements in this transaction may still need their definitions
  // after a failed DDL statement or ROLLBACK TO.
  readonly int firstChange;

  /// <summary>
  /// TEMP objects: catalog is the session's temporary objects, which are not stored, and
  /// storage and object ids come from the temporary range.
  /// </summary>
  readonly bool temp;

  /// <summary>For TEMP DDL: every object the session sees, which views and triggers may name.</summary>
  readonly CatalogSnapshot visible;

  /// <summary>The session's interrupt and the statement's timeout: CREATE INDEX and CREATE TABLE AS stop at them.</summary>
  public Interruption Interruption { get; init; }

  /// <summary>
  /// The session running the DDL: CREATE INDEX reads and sorts with its degree of parallelism, and
  /// CREATE TABLE AS runs its query in it. Null for a truncate swap or TEMP cleanup.
  /// </summary>
  public ZoneTreeSqlSession Session { get; init; }

  int Degree => Session?.MaxDegreeOfParallelism ?? database.Options.DegreeOfParallelism;

  public DdlExecutor(ZoneTreeSqlDatabase database, Transaction tx, CatalogBuilder catalog, string sql, List<TableDef> changed, bool temp = false, CatalogSnapshot visible = null)
  {
    this.database = database;
    this.tx = tx;
    this.catalog = catalog;
    this.sql = sql;
    this.temp = temp;
    this.visible = visible;
    Changed = changed;
    firstChange = changed.Count;
  }

  void WriteTable(TableDef table)
  {
    table.Temporary = temp;
    foreach (var index in table.Indexes)
      index.Temporary = temp;
    if (!temp)
      CatalogStore.WriteTable(tx, table);
  }

  void WriteIndex(IndexDef index)
  {
    index.Temporary = temp;
    if (!temp)
      CatalogStore.WriteIndex(tx, index);
  }

  void WriteView(ViewDef view)
  {
    view.Temporary = temp;
    if (!temp)
      CatalogStore.WriteView(tx, view);
  }

  void WriteTrigger(TriggerDef trigger)
  {
    trigger.Temporary = temp;
    if (!temp)
      CatalogStore.WriteTrigger(tx, trigger);
  }

  void DeleteObject(int objectId)
  {
    if (!temp)
      CatalogStore.Delete(tx, objectId);
  }

  string Text(SqlNode node) => sql[node.Start..node.End];

  // Only rewrite column type spans. A shared parse tree, expressions, comments
  // and identifiers named NUMBER must all keep their original meaning.
  List<(TypeName Type, ColumnDef Column)> numberColumns;

  string DefinitionSql(SqlNode definition)
  {
    var text = Text(definition);
    if (numberColumns == null)
      return text;
    return ColumnRenamer.Apply(text, numberColumns.Select(c =>
        (c.Type.Start - definition.Start, c.Type.End - definition.Start, c.Column.DeclaredType)));
  }

  bool NameTaken(string name) =>
      catalog.Tables.ContainsKey(name) || catalog.Views.ContainsKey(name) || catalog.Indexes.ContainsKey(name) || catalog.Triggers.ContainsKey(name);

  static void RequireTableName(string name)
  {
    if (name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase))
      throw ZoneTreeSqlException.Error($"object name reserved for internal use: {name}");
  }

  string AutoIndexName(string table, ref int number)
  {
    string name;
    do
      name = IndexDef.AutoName(table, ++number);
    while (NameTaken(name));
    return name;
  }

  CatalogStore.DatabaseRecord record;

  CatalogStore.DatabaseRecord Record => record ??= CatalogStore.ReadDatabaseRecord(tx, forUpdate: true);

  int NextObjectId() => temp ? database.NextTemporaryId() : Record.NextObjectId++;

  int NextStorageId() => temp ? database.NextTemporaryId() : Record.NextStorageId++;

  /// <summary>The ids of the last record this DDL saved, so an unchanged record is not written again.</summary>
  (int ObjectId, int StorageId) savedRecord = (-1, -1);

  void SaveRecord()
  {
    if (record == null || temp || savedRecord == (record.NextObjectId, record.NextStorageId))
      return;
    CatalogStore.WriteDatabaseRecord(tx, record);
    savedRecord = (record.NextObjectId, record.NextStorageId);
  }

  // A main-schema rename or REINDEX can also change the session's temporary objects.
  // Return their replacement snapshot for installation only if the DDL succeeds.
  public CatalogSnapshot Execute(Statement statement, ZoneTreeSqlStatement command)
  {
    CatalogSnapshot renamed = null;
    switch (statement)
    {
      case CreateTableStatement s:
        CreateTable(s, command);
        break;
      case CreateIndexStatement s:
        CreateIndex(s);
        break;
      case ReindexStatement s:
        renamed = Reindex(s.Name);
        break;
      case CreateViewStatement s:
        CreateView(s);
        break;
      case DropStatement s:
        Drop(s);
        break;
      case AlterTableStatement s:
        Alter(s);
        if (!temp && s.Action is AlterTableAction.RenameTable or AlterTableAction.RenameColumn)
          renamed = RenameTemporaryDependencies(s);
        break;
      case CreateTriggerStatement s:
        CreateTrigger(s);
        break;
      default:
        throw ZoneTreeSqlException.Error($"unsupported DDL statement {statement.GetType().Name}");
    }
    SaveRecord();
    return renamed;
  }

  // ───────────────────────────── CREATE TABLE ─────────────────────────────

  void CreateTable(CreateTableStatement s, ZoneTreeSqlStatement command)
  {
    var name = s.Name.Name;
    if (NameTaken(name))
    {
      if (s.IfNotExists && catalog.Tables.ContainsKey(name))
        return;
      throw ZoneTreeSqlException.Error(catalog.Tables.ContainsKey(name) ? $"table {name} already exists" : $"there is already another table or index with this name: {name}");
    }
    RequireTableName(name);
    TableDef table;
    QueryPlan source = null;
    SqlValue[] parameters = null;
    SqlList?[] lists = null;
    if (s.AsSelect != null)
    {
      source = command.PlanCreateSource(s.AsSelect, tx, out parameters, out lists);
      table = CreateTableAs(s, source);
    }
    else
      table = BuildTable(s);
    table.Temporary = temp;
    if (Array.Exists(table.Columns, static c => c.Generated != null))
    {
      RequireWritableColumn(table.Columns);
      Planner.BindGenerated(database.Catalog.Functions, table);
    }
    if (table.Checks.Count != 0)
    {
      // Bind after all columns are known, including references to later columns.
      var binder = new Binder(visible ?? catalog.Build(), sql, null, false);
      foreach (var check in table.Checks)
      {
        SqlNodes.RequireRowLocal(check.Expression, "CHECK constraints");
        binder.BindCheck(check.Expression, table);
      }
    }
    table.ObjectId = NextObjectId();
    table.StorageId = temp ? database.NextTemporaryId() : database.AllocateTableStorageId(Record, table.AutoIncrement);
    table.CreatedSinceOpen = true;
    table.OverflowStorageId = NextStorageId();
    table.Sql = source == null ? DefinitionSql(s) : MaterializedDefinition(table);
    foreach (var index in table.Indexes)
    {
      index.ObjectId = NextObjectId();
      index.StorageId = NextStorageId();
      index.Table = table;
      index.VirtualVersion = database.Catalog.Functions.Version;
    }
    catalog.Tables[table.Name] = table;
    foreach (var index in table.Indexes)
      catalog.Indexes[index.Name] = index;
    WriteTable(table);
    foreach (var index in table.Indexes)
      WriteIndex(index);
    Changed.Add(table);
    foreach (var fk in table.ForeignKeys)
      InvalidateParent(fk);
    if (source != null)
      PopulateFromSelect(table, source, parameters, lists);
  }

  static void RequireWritableColumn(ColumnDef[] columns)
  {
    if (!Array.Exists(columns, static c => c.Generated == null))
      throw ZoneTreeSqlException.Error("must have at least one non-generated column");
  }

  TableDef BuildTable(CreateTableStatement s)
  {
    var table = new TableDef { Name = s.Name.Name };
    var columns = new List<ColumnDef>();
    var primaryKey = new List<KeyColumn>();
    var primaryAutoIncrement = false;
    var uniqueSets = new List<(List<KeyColumn> Columns, ConflictAction Action)>();
    var primaryDeclared = false;
    var inlinePrimaryDesc = false;
    foreach (var cd in s.Columns)
    {
      if (columns.Any(c => string.Equals(c.Name, cd.Name, StringComparison.OrdinalIgnoreCase)))
        throw ZoneTreeSqlException.Error($"duplicate column name: {cd.Name}");
      var column = BuildColumn(cd, columns.Count, table.Name);
      columns.Add(column);
      foreach (var cc in cd.Constraints)
      {
        switch (cc.Kind)
        {
          case ColumnConstraintKind.PrimaryKey:
            if (primaryDeclared)
              throw ZoneTreeSqlException.Error($"table \"{table.Name}\" has more than one primary key");
            primaryDeclared = true;
            table.PrimaryKeyAction = cc.OnConflict;
            primaryKey.Add(new KeyColumn(column.Ordinal, cc.Descending, column.KeyCollation));
            primaryAutoIncrement = cc.AutoIncrement;
            inlinePrimaryDesc = cc.Descending;
            break;
          case ColumnConstraintKind.Unique:
            uniqueSets.Add(([new KeyColumn(column.Ordinal, false, column.KeyCollation)], cc.OnConflict));
            break;
          case ColumnConstraintKind.Check:
            table.Checks.Add(new CheckDef { Name = cc.Name, Expression = cc.Expression, Sql = Text(cc.Expression) });
            break;
          case ColumnConstraintKind.References:
            table.ForeignKeys.Add(BuildForeignKey(cc.Name, [column.Ordinal], cc.ForeignKey));
            break;
        }
      }
    }
    table.Columns = [.. columns];
    foreach (var tc in s.Constraints)
    {
      switch (tc.Kind)
      {
        case TableConstraintKind.PrimaryKey:
          if (primaryDeclared)
            throw ZoneTreeSqlException.Error($"table \"{table.Name}\" has more than one primary key");
          primaryDeclared = true;
          table.PrimaryKeyAction = tc.OnConflict;
          primaryKey = tc.Columns.Select(ic => IndexedToKey(ic, table)).ToList();
          primaryAutoIncrement = tc.AutoIncrement;
          break;
        case TableConstraintKind.Unique:
          uniqueSets.Add((tc.Columns.Select(ic => IndexedToKey(ic, table)).ToList(), tc.OnConflict));
          break;
        case TableConstraintKind.Check:
          table.Checks.Add(new CheckDef { Name = tc.Name, Expression = tc.Check, Sql = Text(tc.Check) });
          break;
        case TableConstraintKind.ForeignKey:
          var childColumns = tc.ForeignKeyColumns.Select(c => table.FindColumn(c)?.Ordinal ??
              throw ZoneTreeSqlException.Error($"unknown column \"{c}\" in foreign key definition")).ToArray();
          table.ForeignKeys.Add(BuildForeignKey(tc.Name, childColumns, tc.ForeignKey));
          break;
      }
    }
    foreach (var key in primaryKey)
      if (table.Columns[key.Ordinal].Generated != null)
        throw ZoneTreeSqlException.Error("generated columns cannot be part of the PRIMARY KEY");
    // Only the exact INTEGER declaration aliases the rowid. SQLite's DESC
    // exception is specific to the inline "id INTEGER PRIMARY KEY DESC".
    var keyType = primaryKey.Count == 1 ? s.Columns[primaryKey[0].Ordinal].Type : null;
    var isRowidAlias = !s.WithoutRowid && !inlinePrimaryDesc && keyType is { Arguments.Count: 0 } &&
        keyType.Name.Equals("INTEGER", StringComparison.OrdinalIgnoreCase);
    if (primaryAutoIncrement && !isRowidAlias)
      throw ZoneTreeSqlException.Error("AUTOINCREMENT is only allowed on an INTEGER PRIMARY KEY");
    if (primaryKey.Count == 0 || isRowidAlias)
    {
      table.IsRowidTable = true;
      table.RowidColumn = isRowidAlias ? primaryKey[0].Ordinal : -1;
      table.AutoIncrement = primaryAutoIncrement;
      table.Key = [new KeyColumn(isRowidAlias ? primaryKey[0].Ordinal : -1, false, Collation.Binary)];
      if (isRowidAlias)
        table.Columns[primaryKey[0].Ordinal].PrimaryKeyPosition = 0;
    }
    else
    {
      table.Key = [.. primaryKey];
      for (var i = 0; i < primaryKey.Count; ++i)
      {
        table.Columns[primaryKey[i].Ordinal].PrimaryKeyPosition = i;
        // Primary key columns are NOT NULL, as in WITHOUT ROWID and STRICT tables.
        table.Columns[primaryKey[i].Ordinal].NotNull = true;
      }
      // Replaying INTEGER PRIMARY KEY would turn a mapped NUMBER key into
      // a rowid alias. INT has the same storage and keeps explicit keys.
      if (keyType?.IsBareNumber == true &&
          table.Columns[primaryKey[0].Ordinal] is { Type: SqlType.Integer } key)
        key.DeclaredType = "INT";
    }
    if (s.WithoutRowid && table.IsRowidTable && table.RowidColumn < 0)
      throw ZoneTreeSqlException.Error($"PRIMARY KEY missing on table {table.Name}");
    var autoIndexNumber = 0;
    foreach (var (keyColumns, action) in uniqueSets)
    {
      // A UNIQUE constraint that repeats the primary key needs no index.
      if (SameKey(keyColumns, table.Key))
      {
        table.PrimaryKeyAction = MergeActions(table.PrimaryKeyAction, action);
        continue;
      }
      var repeated = table.Indexes.Find(i => SameKey(keyColumns, i.Columns));
      if (repeated != null)
      {
        repeated.UniqueAction = MergeActions(repeated.UniqueAction, action);
        continue;
      }
      table.Indexes.Add(new IndexDef
      {
        Name = AutoIndexName(table.Name, ref autoIndexNumber),
        Columns = [.. keyColumns],
        Unique = true,
        IsAutoIndex = true,
        UniqueAction = action,
      });
    }
    table.NextColumnId = table.Columns.Length;
    table.BuildLayout(1);
    return table;
  }

  // Sort direction does not affect uniqueness, but collation does.
  static bool SameKey(List<KeyColumn> columns, KeyColumn[] key)
  {
    if (columns.Count != key.Length)
      return false;
    for (var i = 0; i < key.Length; ++i)
      if (columns[i].Ordinal != key[i].Ordinal || columns[i].Collation != key[i].Collation)
        return false;
    return true;
  }

  static ConflictAction MergeActions(ConflictAction first, ConflictAction second)
  {
    if (first == ConflictAction.Default)
      return second;
    if (second != ConflictAction.Default && first != second)
      throw ZoneTreeSqlException.Error("conflicting ON CONFLICT clauses specified");
    return first;
  }

  ColumnDef FindKeyColumn(TableDef table, ColumnExpr reference)
  {
    // Direct key columns bypass expression binding, including hidden rowids.
    if (reference.Table != null && !reference.Table.Equals(table.Name, StringComparison.OrdinalIgnoreCase) ||
        reference.Schema != null && CatalogSnapshot.IsTemporarySchema(reference.Schema) != temp)
      throw ZoneTreeSqlException.Error($"no such column: {Text(reference)}");
    return table.FindColumn(reference.Column);
  }

  KeyColumn IndexedToKey(IndexedColumn ic, TableDef table)
  {
    SqlNodes.CheckKeyModifiers(ic);
    if (ic.Expression is not ColumnExpr ce)
      throw ZoneTreeSqlException.Error("expressions prohibited in PRIMARY KEY and UNIQUE constraints");
    var column = FindKeyColumn(table, ce) ?? throw ZoneTreeSqlException.Error($"no such column: {ce.Column}");
    var collation = column.Collation;
    if (ic.Collation != null && !Collations.TryParse(ic.Collation, out collation))
      throw ZoneTreeSqlException.Error($"no such collation sequence: {ic.Collation}");
    return new KeyColumn(column.Ordinal, ic.Descending, column.Type == SqlType.Text ? collation : Collation.Binary);
  }

  static ForeignKeyDef BuildForeignKey(string name, int[] columns, ForeignKeyClause reference)
  {
    // Both widths are known even if the parent is created later in a dump.
    if (reference.Columns != null && reference.Columns.Count != columns.Length)
      throw ZoneTreeSqlException.Error($"foreign key has {columns.Length} column(s) but references {reference.Columns.Count} column(s) of {reference.Table}");
    return new ForeignKeyDef
    {
      Name = name,
      Columns = columns,
      ParentTable = reference.Table,
      ParentColumns = reference.Columns,
      OnDelete = reference.OnDelete,
      OnUpdate = reference.OnUpdate,
      Deferred = reference.InitiallyDeferred,
    };
  }

  ColumnDef BuildColumn(ColumnDefinition cd, int ordinal, string tableName)
  {
    if (cd.Type == null)
      throw ZoneTreeSqlException.Error($"missing datatype for {tableName}.{cd.Name}");
    var type = Binder.ParseType(cd.Type, out var precision, out var scale);
    var bareNumber = cd.Type.IsBareNumber;
    if (bareNumber)
    {
      type = Session.NumberType;
      if (type == SqlType.Null)
        throw ZoneTreeSqlException.Error($"Ambiguous data type: NUMBER for {tableName}.{cd.Name}. Set PRAGMA number_type to INTEGER, REAL or DECIMAL. " +
            "For example, in ztsql use -c \"PRAGMA number_type = INTEGER\" before -f.");
    }
    var column = new ColumnDef
    {
      Name = cd.Name,
      Ordinal = ordinal,
      ColumnId = ordinal,
      Type = type,
      DeclaredType = bareNumber ? type.DeclaredName() : Text(cd.Type),
      DecimalPrecision = precision,
      DecimalScale = scale,
    };
    if (bareNumber)
      (numberColumns ??= []).Add((cd.Type, column));
    foreach (var cc in cd.Constraints)
    {
      switch (cc.Kind)
      {
        case ColumnConstraintKind.NotNull:
          column.NotNull = true;
          column.NotNullAction = cc.OnConflict;
          break;
        case ColumnConstraintKind.Default:
          column.Default = cc.Expression;
          column.DefaultSql = Text(cc.Expression);
          break;
        case ColumnConstraintKind.Collate:
          if (!Collations.TryParse(cc.Collation, out var collation))
            throw ZoneTreeSqlException.Error($"no such collation sequence: {cc.Collation}");
          column.Collation = collation;
          break;
        case ColumnConstraintKind.Generated:
          if (column.Generated != null)
            throw ZoneTreeSqlException.Error($"multiple generated expressions for column {column.Name}");
          SqlNodes.RequireRowLocal(cc.Expression, "generated columns");
          column.Generated = cc.Expression;
          column.GeneratedSql = Text(cc.Expression);
          column.GeneratedStored = cc.Stored;
          break;
      }
    }
    if (column.Default != null)
    {
      if (column.Generated != null)
        throw ZoneTreeSqlException.Error("cannot use DEFAULT on a generated column");
      // The default must be a valid value of the column's type.
      SqlNodes.RequireRowLocal(column.Default, "DEFAULT expressions");
      var binder = new Binder(CatalogSnapshot.Empty, sql, null, false);
      binder.BindStandalone(column.Default, type);
    }
    return column;
  }

  // A dump must be able to create the resulting table without the original
  // sources or their rows. ALTER also needs real column declarations.
  static string MaterializedDefinition(TableDef table)
  {
    var columns = table.Columns.Select(c => ColumnRenamer.Quote(c.Name) + " " + c.DeclaredType +
        (c.Collation != Collation.Binary ? " COLLATE " + ColumnRenamer.Quote(c.Collation.Name()) : ""));
    return $"CREATE {(table.Temporary ? "TEMP " : "")}TABLE {ColumnRenamer.QuoteTable(table.Name)}({string.Join(", ", columns)})";
  }

  static TableDef CreateTableAs(CreateTableStatement s, QueryPlan source)
  {
    var table = new TableDef { Name = s.Name.Name, IsRowidTable = true, RowidColumn = -1, Key = [new KeyColumn(-1, false, Collation.Binary)] };
    var visible = OutputColumn.UniqueNames(source.Columns.Where(c => !c.Hidden).ToList());
    var columns = new List<ColumnDef>();
    foreach (var c in visible)
    {
      var name = c.Name;
      var type = c.Type == SqlType.Null ? SqlType.Text : c.Type;
      columns.Add(new ColumnDef { Name = name, Ordinal = columns.Count, ColumnId = columns.Count, Type = type, DeclaredType = type.DeclaredName(), Collation = c.Collation });
    }
    table.Columns = [.. columns];
    table.NextColumnId = columns.Count;
    table.BuildLayout(1);
    return table;
  }

  void PopulateFromSelect(TableDef table, QueryPlan plan, SqlValue[] parameters, SqlList?[] lists)
  {
    // The query runs under the session's memory budget, as a query does: its sorts and hash tables spill.
    using var memory = Session?.NewQueryMemory();
    var context = new ExecContext
    {
      Database = database, Session = Session, Transaction = tx, StatementTime = DateTime.UtcNow,
      ExecutionId = database.NextExecutionId(), Interruption = Interruption, Memory = memory,
      Parameters = parameters, Lists = lists,
    };
    var writer = new TableWriter(database, table);
    var row = new SqlValue[writer.Codec.RowWidth];
    plan.Root.Open(context);
    try
    {
      DataChunk chunk;
      while ((chunk = plan.Root.Next(context)) != null)
      {
        for (var r = 0; r < chunk.Count; ++r)
        {
          Array.Clear(row);
          for (var c = 0; c < table.Columns.Length; ++c)
          {
            var v = chunk.Columns[c].Get(r);
            row[c] = v.IsNull || v.Type == table.Columns[c].Type ? (v.IsNull ? SqlValue.NullOf(table.Columns[c].Type) : v) : Expressions.Conversions.ConvertImplicit(in v, table.Columns[c].Type);
          }
          row[writer.Codec.RowidSlot] = SqlValue.NullOf(SqlType.Integer);
          writer.Insert(tx, row, ConflictAction.Abort, writer.PrepareInsert(tx, row));
        }
      }
    }
    finally
    {
      plan.Root.Close();
    }
  }

  // ───────────────────────────── CREATE INDEX ─────────────────────────────

  CatalogSnapshot Reindex(ObjectName target)
  {
    // An unqualified collation name, like bare REINDEX, spans both schemas.
    // Rebuild TEMP in this transaction so a failure in either schema rolls back both.
    var collation = Collation.Binary;
    if (target != null && (target.Schema != null || !Collations.TryParse(target.Name, out collation)))
    {
      if (catalog.Tables.TryGetValue(target.Name, out var table))
        RebuildIndexes(table.Indexes, null);
      else if (catalog.Indexes.TryGetValue(target.Name, out var index))
        RebuildIndexes([index], null);
      else
        throw ZoneTreeSqlException.Error($"unable to identify the object to be reindexed: {target}");
      return null;
    }

    Collation? filter = target == null ? null : collation;
    RebuildIndexes(catalog.Indexes.Values.ToArray(), filter);
    var temporary = Session.ConstraintCatalog(true);
    if (temporary.Indexes.Count == 0)
      return null;
    var builder = temporary.ToBuilder();
    new DdlExecutor(database, tx, builder, sql, [], temp: true, visible: Session.Catalog)
        { Interruption = Interruption, Session = Session }.RebuildIndexes(temporary.Indexes.Values, filter);
    return builder.Build();
  }

  void RebuildIndexes(IEnumerable<IndexDef> indexes, Collation? collation)
  {
    var ownWrites = tx.HasWrites;
    // Replace clones the table and all its indexes. Snapshot the targets before
    // changing the builder, and always modify the current copy of each table.
    foreach (var old in indexes)
    {
      if (collation.HasValue && !old.Columns.Any(k => k.Collation == collation.Value))
        continue;
      Interruption.Check();
      var table = Replace(catalog.Tables[old.Table.Name]);
      var index = table.FindIndex(old.Name);
      if (index.Where != null)
      {
        index.PredicateVersion = database.Catalog.Functions.Version;
        new Binder(visible ?? catalog.Build(), sql, null, false).BindPartialIndex(index);
      }
      // Never reuse the old key range. The new definition becomes visible at
      // commit, and the old range is retired just as it is for DROP INDEX.
      index.StorageId = NextStorageId();
      WriteIndex(index);
      Backfill(table, index, ownWrites);
      DeleteStorage(old.StorageId);
    }
  }

  void CreateIndex(CreateIndexStatement s)
  {
    var name = s.Name.Name;
    if (NameTaken(name))
    {
      if (s.IfNotExists && catalog.Indexes.ContainsKey(name))
        return;
      throw ZoneTreeSqlException.Error(catalog.Indexes.ContainsKey(name) ? $"index {name} already exists" : $"there is already a table named {name}");
    }
    if (!catalog.Tables.TryGetValue(s.Table, out var original))
    {
      if (catalog.Views.ContainsKey(s.Table))
        throw ZoneTreeSqlException.Error("views may not be indexed");
      throw ZoneTreeSqlException.Error($"no such table: main.{s.Table}");
    }
    // Read-only transactions at this snapshot can scan the table only when this one wrote nothing yet.
    var ownWrites = tx.HasWrites;
    var table = Replace(original);
    var columns = new List<KeyColumn>();
    Expr[] expressions = null;
    CatalogSnapshot binding = null;
    for (var position = 0; position < s.Columns.Count; ++position)
    {
      var ic = s.Columns[position];
      SqlNodes.CheckKeyModifiers(ic);
      if (ic.Expression is not ColumnExpr ce)
      {
        // An expression column: its key holds the expression's value for each row.
        var bound = IndexKeyExpressions.Bind(ic.Expression, table, binding ??= visible ?? catalog.Build());
        var keyCollation = bound.Type == SqlType.Text ? bound.Collation : Collation.Binary;
        if (ic.Collation != null)
        {
          if (!Collations.TryParse(ic.Collation, out keyCollation))
            throw ZoneTreeSqlException.Error($"no such collation sequence: {ic.Collation}");
          if (bound.Type != SqlType.Text)
            keyCollation = Collation.Binary;
        }
        (expressions ??= new Expr[s.Columns.Count])[position] = ic.Expression;
        columns.Add(new KeyColumn(KeyColumn.ExpressionOrdinal, ic.Descending, keyCollation));
        continue;
      }
      var column = FindKeyColumn(table, ce);
      int ordinal;
      var collation = Collation.Binary;
      if (column == null)
      {
        if (table.IsRowidTable && ce.Column.ToLowerInvariant() is "rowid" or "oid" or "_rowid_")
          ordinal = table.Columns.Length;
        else
          throw ZoneTreeSqlException.Error($"no such column: {ce.Column}");
      }
      else
      {
        ordinal = column.Ordinal;
        collation = column.KeyCollation;
      }
      if (ic.Collation != null)
      {
        if (!Collations.TryParse(ic.Collation, out collation))
          throw ZoneTreeSqlException.Error($"no such collation sequence: {ic.Collation}");
        if (column != null && column.Type != SqlType.Text)
          collation = Collation.Binary;
      }
      columns.Add(new KeyColumn(ordinal, ic.Descending, collation));
    }
    var index = new IndexDef
    {
      Name = name,
      ObjectId = NextObjectId(),
      StorageId = NextStorageId(),
      Table = table,
      Columns = [.. columns],
      Unique = s.Unique,
      Sql = Text(s),
      Where = s.Where,
      Functions = database.Catalog.Functions,
      WhereSql = s.Where == null ? null : Text(s.Where),
      Include = s.Include?.Select(c => table.FindColumn(c)?.Ordinal ?? throw ZoneTreeSqlException.Error($"no such column: {c}")).ToArray() ?? [],
      Expressions = expressions,
    };
    if (s.Where != null)
    {
      // Backfill, writes and integrity checks must all agree on membership.
      SqlNodes.RequireRowLocal(s.Where, "partial index predicates");
      index.PredicateVersion = database.Catalog.Functions.Version;
      new Binder(visible ?? catalog.Build(), sql, null, false).BindPartialIndex(index);
    }
    table.Indexes.Add(index);
    catalog.Indexes[name] = index;
    WriteIndex(index);
    // The catalog's keys sort before the entries, so writing them first keeps the transaction's
    // written keys in ascending order, which its commit then need not sort.
    SaveRecord();
    Backfill(table, index, ownWrites);
  }

  /// <summary>The most entries of a new index one batched write hands the transaction.</summary>
  const int BackfillBatchSize = 16_384;

  /// <summary>The columns of an index entry in a spilled run: its key's bytes and its value.</summary>
  static readonly SqlType[] EntryTypes = [SqlType.Blob, SqlType.Blob];

  /// <summary>
  /// The entries of a new index, gathered from a part of the table's rows. Under a memory budget they
  /// are charged to it, a step of entries at a time; when it refuses a step, the entries are sorted and
  /// written to disk as a run, and gathering goes on (<see cref="Spill"/>).
  /// </summary>
  sealed class IndexEntries : IDisposable
  {
    /// <summary>The bytes of entries charged to the budget at once.</summary>
    const long ChargeStep = 32 * 1024;

    public readonly TableCodec Codec;
    public readonly SqlValue[] Row;
    public StoreKey[] Keys { get; private set; } = [];
    public byte[][] Values { get; private set; } = [];
    public int Count { get; private set; }

    readonly QueryMemory memory;

    /// <summary>The runs the entries were written to; null while they fit the budget.</summary>
    public SpillWriter Writer;

    public List<SpillStream> Runs;

    /// <summary>The bytes the entries held are charged with, and the bytes of entries added since.</summary>
    long reserved;

    long pending;

    public IndexEntries(TableDef table, QueryMemory memory)
    {
      Codec = new TableCodec(table);
      Row = new SqlValue[Codec.RowWidth];
      this.memory = memory;
    }

    // Consecutive CREATE INDEX statements reuse buffers up to one write batch.
    // Clear references on return so the pool never keeps the keys or rows alive.
    static void Return<T>(T[] buffer)
    {
      if (buffer.Length is > 0 and <= BackfillBatchSize)
        ArrayPool<T>.Shared.Return(buffer, clearArray: true);
    }

    static T[] Grow<T>(T[] buffer)
    {
      var length = buffer.Length == 0 ? 64 : checked(buffer.Length * 2);
      var next = length <= BackfillBatchSize ? ArrayPool<T>.Shared.Rent(length) : new T[length];
      buffer.CopyTo(next, 0);
      Return(buffer);
      return next;
    }

    public void Dispose()
    {
      Return(Keys);
      Return(Values);
      Keys = [];
      Values = [];
    }

    public void Add(StoreKey key, byte[] value)
    {
      if (Count == Keys.Length)
        Keys = Grow(Keys);
      if (Count == Values.Length)
        Values = Grow(Values);
      Keys[Count] = key;
      Values[Count++] = value;
      if (memory == null)
        return;
      // Allow for the gathered entries, a combined array for parallel scans and the sort order.
      pending += 2 * (Unsafe.SizeOf<StoreKey>() + 8) + 4 + (key.Long == null ? 0 : key.Long.Length + 24) + value.Length + 24;
      if (pending < ChargeStep)
        return;
      if (memory.TryReserve(pending))
      {
        reserved += pending;
        pending = 0;
      }
      else
        Spill();
    }

    /// <summary>Sorts the entries held, writes them as the next run and lets go of them.</summary>
    public void Spill()
    {
      var count = Count;
      if (count == 0)
        return;
      var keys = Keys.AsSpan(0, count);
      var values = Values.AsSpan(0, count);
      keys.Sort(values, static (x, y) => StoreKey.Compare(in x, in y));
      Writer ??= new SpillWriter(memory, EntryTypes);
      var stream = Writer.NewStream();
      var block = new DataChunk(EntryTypes, Writer.BlockRows);
      var keyBytes = new byte[256];
      for (var start = 0; start < count; start += Writer.BlockRows)
      {
        var n = Math.Min(Writer.BlockRows, count - start);
        var length = 0;
        for (var i = 0; i < n; ++i)
          length += keys[start + i].Length;
        if (keyBytes.Length < length)
          keyBytes = new byte[Math.Max(length, keyBytes.Length * 2)];
        var offset = 0;
        for (var i = 0; i < n; ++i)
        {
          var written = keys[start + i].CopyTo(keyBytes.AsSpan(offset));
          block.Columns[0].Bytes[i] = new BytesRef(keyBytes, offset, written);
          block.Columns[1].Bytes[i] = new BytesRef(values[start + i]);
          offset += written;
        }
        Writer.Write(stream, block.Columns, null, 0, n);
      }
      (Runs ??= []).Add(stream);
      keys.Clear();
      values.Clear();
      Count = 0;
      memory.Release(reserved);
      reserved = 0;
      pending = 0;
    }
  }

  /// <summary>The error of a unique index that two rows' entries collide in.</summary>
  static ZoneTreeSqlException UniqueFailed(TableDef table, IndexDef index) =>
      new(ZoneTreeSqlConstraint.Unique, index.HasExpressions
          ? $"UNIQUE constraint failed: index '{index.Name}'"
          : $"UNIQUE constraint failed: {string.Join(", ", index.Columns.Select(c => table.Name + "." + (c.Ordinal < table.Columns.Length ? table.Columns[c.Ordinal].Name : "rowid")))}");

  /// <summary>
  /// Writes the entries of a new index for every row, checking uniqueness.
  /// </summary>
  /// <remarks>
  /// The entries are gathered from a scan of the table, on several threads for a large table,
  /// then sorted: equal neighbours are duplicates of a unique index, and the sorted entries are
  /// written in large ascending batches. The index's key range is new and empty, so a batch
  /// fills whole B+tree leaves, and the written keys of the transaction stay in order. The
  /// writes are the transaction's like any other: invisible until the commit, and undone with
  /// a statement that fails. Under the session's memory budget, entries that do not fit it are
  /// sorted in runs on disk, which merge as a spilled sort's do (<see cref="WriteRuns"/>).
  /// </remarks>
  void Backfill(TableDef table, IndexDef index, bool ownWrites)
  {
    index.VirtualVersion = database.Catalog.Functions.Version;
    var prefix = new KeyBuilder();
    prefix.WriteInt64(table.StorageId);
    var lower = prefix.ToKey();
    var prefixLength = prefix.Length;
    prefix.AppendPrefixEnd();
    var upper = prefix.ToKey();
    using var memory = Session?.NewQueryMemory();
    using var buffers = new Disposables();
    var parts = ownWrites || temp ? null : GatherInParallel(table, index, lower, upper, prefixLength, memory, buffers);
    if (parts == null)
    {
      if (tx.SnapshotIsolation)
        tx.Writer.ProtectRange(in lower, in upper);
      var entries = new IndexEntries(table, memory);
      buffers.Add(entries);
      using (var it = tx.CreateIterator(false, 64, false))
        Gather(it, tx, index, lower, upper, prefixLength, entries);
      parts = [entries];
    }
    if (parts.Any(p => p.Runs != null))
    {
      WriteRuns(table, index, parts, memory);
      return;
    }
    // One scan already has contiguous entries. Only parallel scans need a combined copy.
    if (parts.Length == 1)
    {
      WriteEntries(table, index, parts[0].Keys, parts[0].Values, parts[0].Count);
      return;
    }
    var count = parts.Sum(p => p.Count);
    var keys = new StoreKey[count];
    var values = new byte[count][];
    var filled = 0;
    foreach (var part in parts)
    {
      Array.Copy(part.Keys, 0, keys, filled, part.Count);
      Array.Copy(part.Values, 0, values, filled, part.Count);
      filled += part.Count;
    }
    buffers.Dispose();
    WriteEntries(table, index, keys, values, count);
  }

  // Sort positions so the keys and values only move once, into the next write batch.
  void WriteEntries(TableDef table, IndexDef index, StoreKey[] keys, byte[][] values, int count)
  {
    if (count == 0)
      return;
    var order = new int[count];
    for (var i = 0; i < count; ++i)
      order[i] = i;
    ParallelSort.Sort(order, 0, count, (x, y) => StoreKey.Compare(in keys[x], in keys[y]), Degree);
    // Entries with a NULL hold their row's key, so only two rows' equal values are equal entries.
    if (index.Unique)
    {
      for (var i = 1; i < count; ++i)
      {
        if (StoreKey.Compare(in keys[order[i - 1]], in keys[order[i]]) == 0)
          throw UniqueFailed(table, index);
      }
    }
    // The entries of a new index have new keys: a large backfill merges them into the disk segment.
    if (count >= tx.IngestMinimumKeys)
      tx.EnableIngest();
    var batchSize = Math.Min(count, BackfillBatchSize);
    var batchKeys = ArrayPool<StoreKey>.Shared.Rent(batchSize);
    var batchValues = ArrayPool<byte[]>.Shared.Rent(batchSize);
    try
    {
      for (var start = 0; start < count; start += batchSize)
      {
        var length = Math.Min(batchSize, count - start);
        for (var i = 0; i < length; ++i)
        {
          var entry = order[start + i];
          batchKeys[i] = keys[entry];
          batchValues[i] = values[entry];
        }
        tx.PutMany(batchKeys.AsSpan(0, length), batchValues.AsSpan(0, length));
      }
    }
    finally
    {
      ArrayPool<StoreKey>.Shared.Return(batchKeys, clearArray: true);
      ArrayPool<byte[]>.Shared.Return(batchValues, clearArray: true);
    }
  }

  /// <summary>
  /// Writes the entries of a backfill that spilled: every part's entries still in memory go to a run
  /// too, and the runs merge k ways in key order into the ascending batches the in-memory sort writes.
  /// </summary>
  void WriteRuns(TableDef table, IndexDef index, IndexEntries[] parts, QueryMemory memory)
  {
    var context = new ExecContext { Database = database, Session = Session, Transaction = tx, Interruption = Interruption, Memory = memory };
    var owned = new Disposables();
    try
    {
      var sources = new List<MergeSource>();
      long count = 0;
      foreach (var part in parts)
      {
        part.Spill();
        owned.Add(part.Writer);
        foreach (var run in part.Runs ?? [])
        {
          sources.Add(new StreamSource(part.Writer, run));
          count += run.Rows;
        }
      }
      var order = new KeyOrder(0, [false], [false], [Collation.Binary]);
      var writer = new SpillWriter(memory, EntryTypes);
      owned.Add(writer);
      sources = RunMerger.Reduce(sources, order, writer, RunMerger.FanIn(memory, writer), context);
      var merger = new RunMerger(sources, order);
      if (count >= tx.IngestMinimumKeys)
        tx.EnableIngest();
      var batchKeys = new StoreKey[(int)Math.Min(count, BackfillBatchSize)];
      var batchValues = new byte[batchKeys.Length][];
      var chunk = new DataChunk(EntryTypes);
      var filled = 0;
      var previous = default(StoreKey);
      var first = true;
      while (merger.Fill(chunk, EntryTypes.Length, chunk.Columns[0].Capacity) > 0)
      {
        context.CheckCancellation();
        for (var r = 0; r < chunk.Count; ++r)
        {
          var key = StoreKey.From(chunk.Columns[0].Bytes[r].Span);
          if (index.Unique && !first && StoreKey.Compare(in previous, in key) == 0)
            throw UniqueFailed(table, index);
          previous = key;
          first = false;
          batchKeys[filled] = key;
          batchValues[filled] = chunk.Columns[1].Bytes[r].Span.ToArray();
          if (++filled == batchKeys.Length)
          {
            tx.PutMany(batchKeys.AsSpan(), batchValues.AsSpan());
            filled = 0;
          }
        }
      }
      if (filled > 0)
        tx.PutMany(batchKeys.AsSpan(0, filled), batchValues.AsSpan(0, filled));
    }
    finally
    {
      owned.Dispose();
    }
  }

  /// <summary>Adds the entries of the rows from the iterator's position up to the upper key.</summary>
  void Gather(ZoneTree.Transactional.ITransactionIterator<StoreKey, byte[]> it, Transaction reader, IndexDef index, StoreKey from, StoreKey upper, int prefixLength, IndexEntries entries)
  {
    var codec = entries.Codec;
    var row = entries.Row;
    // A plain index takes the row key suffix straight from storage. Only
    // the indexed columns need decoding. Predicates and expressions can
    // reference other columns, so they keep the full row.
    bool[] needed = null;
    if (index.Where == null && !index.HasExpressions)
    {
      needed = new bool[row.Length];
      foreach (var column in index.Columns)
        needed[column.Ordinal] = true;
    }
    if (needed == null && index.Table.HasVirtualColumns)
      needed = TableCodec.IndexedOrdinalsOf(index.Table, index);
    var virtuals = VirtualColumns.ForRead(index.Table, database.Catalog, needed);
    var hints = index.Unique ? database.Store.RowCache?.UniqueRowids : null;
    var count = 0;
    it.Seek(in from, in upper, false);
    while (it.Next())
    {
      var key = it.CurrentKey;
      if (StoreKey.Compare(in key, in upper) >= 0)
        break;
      if ((++count & 0xFFF) == 0)
        Interruption.Check();
      var value = it.CurrentValue;
      codec.DecodeRow(in key, value, row, reader, referenceUnindexed: needed == null, needed: needed, virtuals: virtuals);
      if (index.Where != null && !index.Partial.PrepareEntry(database, row))
        continue;
      var bytes = codec.KeyBytes(in key, out var length);
      codec.IndexEntry(index, row, bytes.AsSpan(prefixLength, length - prefixLength), out var entryKey, out var entryValue);
      hints?.Remember(index.Table, index, row, database.Options.OutOfRowThreshold);
      entries.Add(entryKey, entryValue);
    }
  }

  /// <summary>
  /// Gathers the entries on several threads, each part of the table's range in a read-only
  /// transaction at this transaction's snapshot, which protects the range as its own scan would.
  /// Null when the table is small, parallelism is off, or a commit came after the snapshot.
  /// </summary>
  IndexEntries[] GatherInParallel(TableDef table, IndexDef index, StoreKey lower, StoreKey upper, int prefixLength, QueryMemory memory, Disposables buffers)
  {
    var degree = Degree;
    if (degree <= 1 || ParallelScan.InWorker)
      return null;
    var context = new ExecContext { Database = database, Session = Session, Transaction = tx, Interruption = Interruption };
    var splits = RangeSplitter.Split(context, lower, upper, degree * 4);
    if (splits.Count == 0)
      return null;
    var workers = Math.Min(degree, splits.Count + 1);
    var transactions = ParallelScan.Snapshots(context, workers);
    if (transactions == null)
      return null;
    // A commit into the table after the snapshot would add a row the scan missed.
    tx.Writer.ProtectRange(in lower, in upper);
    var bounds = new StoreKey[splits.Count + 2];
    bounds[0] = lower;
    splits.CopyTo(bounds, 1);
    bounds[^1] = upper;
    var parts = new IndexEntries[workers];
    for (var w = 0; w < workers; ++w)
    {
      parts[w] = new IndexEntries(table, memory);
      buffers.Add(parts[w]);
    }
    ParallelScan.Run(context, transactions, splits.Count + 1, (w, p, worker) =>
    {
      using var it = worker.Transaction.CreateIterator(false, 64, false);
      Gather(it, worker.Transaction, index, bounds[p], bounds[p + 1], prefixLength, parts[w]);
    });
    return parts;
  }

  // A new child constraint changes the checks on parent writes. Replace the
  // parent definition so a writer that missed the new child fails at commit.
  void InvalidateParent(ForeignKeyDef fk)
  {
    if (!temp && catalog.Tables.TryGetValue(fk.ParentTable, out var parent))
      Replace(parent);
  }

  /// <summary>A copy of a table definition for this DDL to change; the old one becomes stale at publish.</summary>
  TableDef Replace(TableDef table)
  {
    if (Changed.IndexOf(table, firstChange) >= 0)
      return table;
    var copy = table.Clone();
    catalog.Tables[copy.Name] = copy;
    foreach (var index in copy.Indexes)
      catalog.Indexes[index.Name] = index;
    Changed.Add(copy);
    return copy;
  }

  // ───────────────────────────── CREATE VIEW ─────────────────────────────

  void CreateView(CreateViewStatement s)
  {
    var name = s.Name.Name;
    if (NameTaken(name))
    {
      if (s.IfNotExists && catalog.Views.ContainsKey(name))
        return;
      throw ZoneTreeSqlException.Error($"view {name} already exists");
    }
    // Built-in relations are resolved before user views.
    if (CatalogSnapshot.IsSchemaTable(name) || name.Equals("sqlite_sequence", StringComparison.OrdinalIgnoreCase))
      throw ZoneTreeSqlException.Error($"object name reserved for internal use: {name}");
    // Bind once to validate the query.
    var binder = new Binder(visible ?? catalog.Build(), sql, null, false);
    binder.Bind(new SelectStatement { Query = s.Query, Start = s.Query.Start, End = s.Query.End });
    var view = new ViewDef { Name = name, ObjectId = NextObjectId(), Columns = s.Columns, Query = s.Query, Sql = Text(s) };
    // The stored statement is reparsed on open; keep positions consistent by reparsing now.
    var reparsed = (CreateViewStatement)SqlParser.ParseOne(view.Sql);
    view.Query = reparsed.Query;
    catalog.Views[name] = view;
    WriteView(view);
  }

  // ───────────────────────────── CREATE TRIGGER ─────────────────────────────

  void CreateTrigger(CreateTriggerStatement s)
  {
    var name = s.Name.Name;
    if (catalog.Triggers.ContainsKey(name))
    {
      if (s.IfNotExists)
        return;
      throw ZoneTreeSqlException.Error($"trigger {name} already exists");
    }
    var table = (visible?.Tables ?? catalog.Tables).GetValueOrDefault(s.Table);
    var view = table == null ? (visible?.Views ?? catalog.Views).GetValueOrDefault(s.Table) : null;
    if (table == null && view == null)
      throw ZoneTreeSqlException.Error($"no such table: main.{s.Table}");
    if (view != null && s.Time != TriggerTime.InsteadOf)
      throw ZoneTreeSqlException.Error($"cannot create {(s.Time == TriggerTime.Before ? "BEFORE" : "AFTER")} trigger on view: main.{s.Table}");
    if (table != null && s.Time == TriggerTime.InsteadOf)
      throw ZoneTreeSqlException.Error($"cannot create INSTEAD OF trigger on table: {s.Table}");
    if (s.UpdateColumns != null)
      RequireUpdateColumns(s.UpdateColumns, table ?? new Binder(visible ?? catalog.Build(), view.Sql, null, false).ViewTable(view));
    var trigger = CatalogStore.TriggerFromSql(name, NextObjectId(), Text(s));
    if (temp)
      trigger.TargetId = table?.ObjectId ?? view.ObjectId;
    catalog.Triggers[name] = trigger;
    WriteTrigger(trigger);
    InvalidateTriggerTarget(s.Table);
  }

  // UPDATE OF is matched by spelling when the statement runs. An unknown
  // name would silently disable that part of the trigger.
  static void RequireUpdateColumns(List<string> columns, TableDef target)
  {
    foreach (var name in columns)
      if (target.FindColumn(name) == null && !(target.IsRowidTable && name.ToLowerInvariant() is "rowid" or "oid" or "_rowid_"))
        throw ZoneTreeSqlException.Error($"no such column: {target.Name}.{name} in UPDATE OF");
  }

  void InvalidateTriggerTarget(string name)
  {
    if (catalog.Tables.TryGetValue(name, out var table))
      Replace(table);
    else if (catalog.Views.TryGetValue(name, out var view))
      catalog.Views[name] = view.CopyMembers();
  }

  // ───────────────────────────── DROP ─────────────────────────────

  // DROP has an implicit DELETE for referential actions. Only referenced
  // tables need a scan. The dropped table's own DELETE triggers do not run.
  void ApplyDropActions(TableDef table)
  {
    if (Session?.ForeignKeys != true)
      return;
    var snapshot = catalog.Build();
    foreach (var other in snapshot.Tables.Values)
    {
      if (other == table || !other.ForeignKeys.Exists(f => string.Equals(f.ParentTable, table.Name, StringComparison.OrdinalIgnoreCase)))
        continue;
      var statement = new DeleteStatement { Table = new ObjectName { Name = table.Name } };
      var bound = new Binder(snapshot, sql, null, false).Bind(statement);
      var plan = (DeletePlan)new Planner(database, snapshot).Build(bound);
      using var memory = Session.NewQueryMemory();
      var context = new ExecContext
      {
        Database = database, Session = Session, Transaction = tx, ExecutionId = database.NextExecutionId(),
        Interruption = Interruption, Memory = memory, DroppingTableId = table.ObjectId,
      };
      new DmlExecutor(database).Delete(plan, context);
      if (context.ImmediateKeys != null)
        Session.CheckKeys(context, context.ImmediateKeys);
      break;
    }
  }

  void Drop(DropStatement s)
  {
    var name = s.Name.Name;
    switch (s.Kind)
    {
      case ObjectKind.Table:
        {
          if (!catalog.Tables.TryGetValue(name, out var table))
          {
            if (catalog.Views.ContainsKey(name))
              throw ZoneTreeSqlException.Error($"use DROP VIEW to delete view {name}");
            if (s.IfExists)
              return;
            throw ZoneTreeSqlException.Error($"no such table: {name}");
          }
          if (tx.SnapshotIsolation)
            tx.ProtectTable(table);
          ApplyDropActions(table);
          catalog.Tables.Remove(name);
          foreach (var trigger in catalog.Triggers.Values.Where(t => temp ? t.TargetId == table.ObjectId : string.Equals(t.Table, name, StringComparison.OrdinalIgnoreCase)).ToList())
          {
            catalog.Triggers.Remove(trigger.Name);
            DeleteObject(trigger.ObjectId);
          }
          foreach (var index in table.Indexes)
          {
            catalog.Indexes.Remove(index.Name);
            DeleteObject(index.ObjectId);
            DeleteStorage(index.StorageId);
          }
          DeleteObject(table.ObjectId);
          DeleteStorage(table.StorageId);
          DeleteStorage(table.OverflowStorageId);
          Changed.Add(table);
          break;
        }
      case ObjectKind.Index:
        {
          if (!catalog.Indexes.TryGetValue(name, out var index))
          {
            if (s.IfExists)
              return;
            throw ZoneTreeSqlException.Error($"no such index: {name}");
          }
          if (index.IsAutoIndex)
            throw ZoneTreeSqlException.Error("index associated with UNIQUE or PRIMARY KEY constraint cannot be dropped");
          var table = Replace(index.Table);
          table.Indexes.RemoveAll(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
          catalog.Indexes.Remove(name);
          DeleteObject(index.ObjectId);
          DeleteStorage(index.StorageId);
          break;
        }
      case ObjectKind.View:
        {
          if (!catalog.Views.TryGetValue(name, out var view))
          {
            if (catalog.Tables.ContainsKey(name))
              throw ZoneTreeSqlException.Error($"use DROP TABLE to delete table {name}");
            if (s.IfExists)
              return;
            throw ZoneTreeSqlException.Error($"no such view: {name}");
          }
          catalog.Views.Remove(name);
          DeleteObject(view.ObjectId);
          // Its INSTEAD OF triggers go with it.
          foreach (var trigger in catalog.Triggers.Values.Where(t => temp ? t.TargetId == view.ObjectId : string.Equals(t.Table, name, StringComparison.OrdinalIgnoreCase)).ToList())
          {
            catalog.Triggers.Remove(trigger.Name);
            DeleteObject(trigger.ObjectId);
          }
          break;
        }
      default:
        {
          if (!catalog.Triggers.TryGetValue(name, out var trigger))
          {
            if (s.IfExists)
              return;
            throw ZoneTreeSqlException.Error($"no such trigger: {name}");
          }
          catalog.Triggers.Remove(name);
          DeleteObject(trigger.ObjectId);
          InvalidateTriggerTarget(trigger.Table);
          break;
        }
    }
  }

  /// <summary>
  /// DELETE without a WHERE as SQLite's truncate optimization (docs/design.md §5.8): the
  /// table and its indexes get new storage ids, and the old ones are dropped. Returns the
  /// new definition.
  /// </summary>
  public TableDef Truncate(TableDef table)
  {
    var copy = Replace(table);
    DeleteStorage(copy.StorageId);
    copy.StorageId = database.AllocateTableStorageId(Record, copy.AutoIncrement);
    copy.CreatedSinceOpen = true;
    // The out-of-row chunks go with the rows.
    DeleteStorage(copy.OverflowStorageId);
    copy.OverflowStorageId = NextStorageId();
    WriteTable(copy);
    foreach (var index in copy.Indexes)
    {
      DeleteStorage(index.StorageId);
      index.StorageId = NextStorageId();
      WriteIndex(index);
    }
    SaveRecord();
    return copy;
  }

  /// <summary>Deletes every key of a storage object. Storage ids are never reused.</summary>
  void DeleteStorage(int storageId)
  {
    // The keys of a stored table or index go in the background after the commit: the
    // drop takes the same time for any size (Storage/StoragePurger.cs).
    if (!temp)
    {
      CatalogStore.WritePendingDrop(tx, storageId);
      return;
    }
    var b = new KeyBuilder();
    b.WriteInt64(storageId);
    var lower = b.ToKey();
    b.AppendPrefixEnd();
    var upper = b.ToKey();
    var keys = new List<(StoreKey, byte[])>();
    using (var it = tx.CreateIterator(false, 64, false))
    {
      it.Seek(in lower, in upper, false);
      while (it.Next())
      {
        var key = it.CurrentKey;
        if (StoreKey.Compare(in key, in upper) >= 0)
          break;
        keys.Add((key, it.CurrentValue));
      }
    }
    foreach (var (key, value) in keys)
      tx.Delete(in key, value);
  }

  // ───────────────────────────── ALTER TABLE ─────────────────────────────

  bool HasRows(TableDef table)
  {
    var b = new KeyBuilder();
    b.WriteInt64(table.StorageId);
    var lower = b.ToKey();
    b.AppendPrefixEnd();
    var upper = b.ToKey();
    using var it = tx.CreateIterator(false, 1, false);
    it.Seek(in lower, in upper, false);
    return it.Next() && StoreKey.Compare(it.CurrentKey, upper) < 0;
  }

  void Alter(AlterTableStatement s)
  {
    if (!catalog.Tables.TryGetValue(s.Table.Name, out var original))
      throw ZoneTreeSqlException.Error($"no such table: {s.Table.Name}");
    switch (s.Action)
    {
      case AlterTableAction.RenameTable:
        {
          if (NameTaken(s.NewName))
            throw ZoneTreeSqlException.Error($"there is already another table or index with this name: {s.NewName}");
          RequireTableName(s.NewName);
          RenameTable(original, s.NewName);
          break;
        }
      case AlterTableAction.AddColumn:
        {
          var table = Replace(original);
          if (tx.SnapshotIsolation)
            tx.ProtectTable(table);
          var cd = s.AddedColumn;
          if (table.FindColumn(cd.Name) != null)
            throw ZoneTreeSqlException.Error($"duplicate column name: {cd.Name}");
          CheckRowidShadowing(table, cd.Name);
          if (cd.Constraints.Any(c => c.Kind is ColumnConstraintKind.PrimaryKey or ColumnConstraintKind.Unique))
            throw ZoneTreeSqlException.Error("Cannot add a PRIMARY KEY or UNIQUE column");
          var column = BuildColumn(cd, table.Columns.Length, table.Name);
          column.ColumnId = table.NextColumnId++;
          if (column.Default != null && column.Default is not LiteralExpr && !(column.Default is UnaryExpr { Operand: LiteralExpr }))
            throw ZoneTreeSqlException.Error("Cannot add a column with non-constant default");
          var fillsExistingRows = false;
          if (column.Generated == null && (column.NotNull || column.Default != null) && HasRows(table))
          {
            fillsExistingRows = column.Default != null && !TableCodec.ConstantDefault(column).IsNull;
            if (column.NotNull && !fillsExistingRows)
              throw ZoneTreeSqlException.Error("Cannot add a NOT NULL column with default value NULL");
          }
          foreach (var cc in cd.Constraints)
          {
            if (cc.Kind == ColumnConstraintKind.References)
            {
              if (Session.ForeignKeys && fillsExistingRows)
                throw ZoneTreeSqlException.Error("Cannot add a REFERENCES column with a non-NULL default value");
              var fk = BuildForeignKey(cc.Name, [column.Ordinal], cc.ForeignKey);
              table.ForeignKeys.Add(fk);
              InvalidateParent(fk);
            }
            if (cc.Kind == ColumnConstraintKind.Check)
            {
              SqlNodes.RequireRowLocal(cc.Expression, "CHECK constraints");
              table.Checks.Add(new CheckDef { Name = cc.Name, Expression = cc.Expression, Sql = Text(cc.Expression) });
            }
          }
          table.Columns = [.. table.Columns, column];
          var version = table.Layouts.Keys.Max() + 1;
          table.BuildLayout(version);
          // The hidden rowid follows the declared columns. Move direct references
          // as well as rebinding expressions. The old snapshot still owns its key array.
          foreach (var index in table.Indexes)
          {
            index.Rebind();
            if (table.IsRowidTable && index.Columns.Any(c => !c.IsExpression && c.Ordinal == column.Ordinal))
            {
              index.Columns = index.Columns.Select(c => !c.IsExpression && c.Ordinal == column.Ordinal
                  ? c with { Ordinal = table.ColumnCount } : c).ToArray();
              WriteIndex(index);
            }
          }
          table.Sql = AppendColumnSql(table.Sql, DefinitionSql(cd));
          // Validate the definition even when the new CHECK only reads other
          // columns. The row check below binds just the expressions it needs.
          if (column.IsVirtual)
            Planner.BindGenerated(database.Catalog.Functions, table);
          if (column.GeneratedStored || column.IsVirtual && (column.NotNull ||
              cd.Constraints.Any(c => c.Kind == ColumnConstraintKind.References)) ||
              cd.Constraints.Any(c => c.Kind == ColumnConstraintKind.Check))
          {
            using var memory = Session.NewQueryMemory();
            var context = new ExecContext
            {
              Database = database, Session = Session, Transaction = tx, ExecutionId = database.NextExecutionId(),
              Interruption = Interruption, Memory = memory,
            };
            var schema = catalog.Build();
            var planner = new Planner(database, schema);
            new DmlExecutor(database).ValidateAddedColumn(table, planner, context);
            if (context.ImmediateKeys != null)
              Session.CheckKeys(context, context.ImmediateKeys, temp ? null : schema, temp ? schema : null);
          }
          WriteTable(table);
          break;
        }
      case AlterTableAction.DropColumn:
        {
          var table = Replace(original);
          var column = table.FindColumn(s.ColumnName) ?? throw ZoneTreeSqlException.Error($"no such column: \"{s.ColumnName}\"");
          if (column.IsPrimaryKey)
            throw ZoneTreeSqlException.Error($"cannot drop PRIMARY KEY column: \"{column.Name}\"");
          foreach (var i in table.Indexes)
          {
            if (i.IsAutoIndex && i.Columns.Any(c => c.Ordinal == column.Ordinal))
              throw ZoneTreeSqlException.Error($"cannot drop UNIQUE column: \"{column.Name}\"");
            if (!i.IsAutoIndex && (i.Columns.Any(c => c.Ordinal == column.Ordinal) || i.Include.Contains(column.Ordinal) || Names(i, column.Name)))
              throw ZoneTreeSqlException.Error($"error in index {i.Name} after drop column: no such column: {column.Name}");
          }
          if (table.Columns.Length == 1)
            throw ZoneTreeSqlException.Error($"cannot drop column \"{column.Name}\": no other columns exist");
          // The column's own CHECK and REFERENCES constraints go with it; others that name it fail the drop.
          var (ownChecks, ownReferences) = ColumnRenamer.ColumnConstraints(table.Sql, column.Name);
          var checks = new List<CheckDef>();
          foreach (var check in table.Checks)
          {
            // Consume each declaration once, even when another CHECK has the same text.
            if (ownChecks.Remove((check.Name, check.Sql)))
              continue;
            if (Mentions(check.Expression, column.Name))
              throw ZoneTreeSqlException.Error($"error in table {table.Name} after drop column: no such column: {column.Name}");
            checks.Add(check);
          }
          if (table.Columns.Any(c => c != column && c.Generated != null && Mentions(c.Generated, column.Name)))
            throw ZoneTreeSqlException.Error($"error in table {table.Name} after drop column: no such column: {column.Name}");
          var foreignKeys = new List<ForeignKeyDef>();
          foreach (var fk in table.ForeignKeys)
          {
            if (!fk.Columns.Contains(column.Ordinal))
              foreignKeys.Add(fk);
            else if (fk.Columns.Length != 1 || !ownReferences.Remove(fk.ParentTable))
              throw ZoneTreeSqlException.Error($"error in table {table.Name} after drop column: unknown column \"{column.Name}\" in foreign key definition");
          }
          var remaining = table.Columns.Where(c => c != column).ToArray();
          RequireWritableColumn(remaining);
          table.Sql = ColumnRenamer.DropColumn(table.Sql, column.Name);
          var map = new int[table.Columns.Length + 1];
          for (var i = 0; i < table.Columns.Length; ++i)
            map[i] = Array.IndexOf(remaining, table.Columns[i]);
          map[table.Columns.Length] = remaining.Length;
          for (var i = 0; i < remaining.Length; ++i)
            remaining[i].Ordinal = i;
          table.Columns = remaining;
          table.Key = table.Key.Select(k => k.Ordinal < 0 ? k : k with { Ordinal = map[k.Ordinal] }).ToArray();
          if (table.RowidColumn >= 0)
            table.RowidColumn = map[table.RowidColumn];
          table.Checks = checks;
          table.ForeignKeys = foreignKeys.Select(fk =>
          {
            var copy = fk.CopyMembers();
            copy.Columns = fk.Columns.Select(o => map[o]).ToArray();
            return copy;
          }).ToList();
          foreach (var index in table.Indexes)
          {
            index.Columns = index.Columns.Select(c => c.IsExpression ? c : c with { Ordinal = map[c.Ordinal] }).ToArray();
            index.Include = index.Include.Select(o => map[o]).ToArray();
            index.Rebind();
          }
          var version = table.Layouts.Keys.Max() + 1;
          table.BuildLayout(version);
          CheckDropDependencies(original.Columns[column.Ordinal]);
          WriteTable(table);
          foreach (var index in table.Indexes)
            WriteIndex(index);
          break;
        }
      case AlterTableAction.RenameColumn:
        {
          var table = Replace(original);
          var column = table.FindColumn(s.ColumnName) ?? throw ZoneTreeSqlException.Error($"no such column: \"{s.ColumnName}\"");
          if (table.FindColumn(s.NewName) != null)
            throw ZoneTreeSqlException.Error($"duplicate column name: {s.NewName}");
          if (column.Ordinal != table.RowidColumn)
            CheckRowidShadowing(table, s.NewName);
          RenameColumn(table, column, s.NewName);
          break;
        }
    }
  }

  // A new name can capture the hidden rowid when stored SQL is rebound.
  // Existing index entries and generated values would then disagree with it.
  static void CheckRowidShadowing(TableDef table, string name)
  {
    if (!table.IsRowidTable || name.ToLowerInvariant() is not ("rowid" or "oid" or "_rowid_"))
      return;
    if (table.Checks.Any(c => Mentions(c.Expression, name)) ||
        table.Columns.Any(c => c.Generated != null && Mentions(c.Generated, name)))
      throw ZoneTreeSqlException.Error($"column {name} would shadow the rowid used in table {table.Name}");
    foreach (var index in table.Indexes)
    {
      // Direct keys retain only their ordinal. Recover the alias from the
      // definition so dumping and restoring the index preserves its meaning.
      if (Names(index, name) || (index.Columns.Any(k => k.Ordinal == table.ColumnCount) &&
          ((CreateIndexStatement)SqlParser.ParseOne(index.Sql)).Columns.Any(k => Mentions(k.Expression, name))))
        throw ZoneTreeSqlException.Error($"column {name} would shadow the rowid used in index {index.Name}");
    }
  }

  void CheckDropDependencies(ColumnDef removed)
  {
    var before = visible ?? Session.Catalog;
    var main = before.Main ?? before;
    var local = before.Temp;
    var checkMain = !temp && (main.Views.Count != 0 || main.Triggers.Count != 0);
    var checkTemp = local != null && (local.Views.Count != 0 || local.Triggers.Count != 0);
    if (!checkMain && !checkTemp)
      return;
    // Stored definitions resolve in main. TEMP definitions can reference
    // either schema, including an explicitly qualified shadowed table.
    var next = catalog.Build();
    if (checkMain)
      CheckDropDependencies(removed, main, main, next);
    if (checkTemp)
      CheckDropDependencies(removed, local, before,
          ZoneTreeSqlSession.WithTemporary(temp ? main : next, temp ? next : local));
  }

  static void CheckDropDependencies(ColumnDef removed, CatalogSnapshot objects, CatalogSnapshot before, CatalogSnapshot after)
  {
    var name = removed.Name;
    var referenced = false;
    void OnColumn(ColumnExpr _, ColumnDef source) => referenced |= source == removed;

    foreach (var view in objects.Views.Values)
    {
      var query = new SelectStatement { Query = view.Query, Start = view.Query.Start, End = view.Query.End };
      referenced = false;
      try
      {
        new Binder(before, view.Sql, null, false) { OnColumn = OnColumn }.Bind(query);
      }
      catch (ZoneTreeSqlException)
      {
        continue; // An unrelated view might already be unresolved.
      }
      try
      {
        if (referenced)
          throw ZoneTreeSqlException.Error($"no such column: {name}");
        new Binder(after, view.Sql, null, false).Bind(query);
      }
      catch (ZoneTreeSqlException e)
      {
        throw ZoneTreeSqlException.Error($"error in view {view.Name} after drop column: {e.Message}");
      }
    }
    foreach (var trigger in objects.Triggers.Values)
    {
      referenced = false;
      if (!Binds(trigger, before, OnColumn, out _))
        continue;
      if (referenced)
        throw ZoneTreeSqlException.Error($"error in trigger {trigger.Name} after drop column: no such column: {name}");
      if (!Binds(trigger, after, null, out var message))
        throw ZoneTreeSqlException.Error($"error in trigger {trigger.Name} after drop column: {message}");
    }
  }

  static bool Mentions(Expr expr, string column) =>
      SqlNodes.Descendants(expr).Any(e => e is ColumnExpr c && string.Equals(c.Column, column, StringComparison.OrdinalIgnoreCase));

  /// <summary>Whether an index's expressions or WHERE name a column.</summary>
  static bool Names(IndexDef index, string column) =>
      (index.Expressions ?? []).Append(index.Where).SelectMany(SqlNodes.Descendants)
          .Any(e => e is ColumnExpr c && string.Equals(c.Column, column, StringComparison.OrdinalIgnoreCase));

  /// <summary>
  /// Renames a column and rewrites the stored SQL that names it: the table's statement,
  /// CHECK and generated expressions, indexes, and REFERENCES clauses of other tables.
  /// </summary>
  void RenameColumn(TableDef table, ColumnDef column, string newName)
  {
    var old = column.Name;
    // Views and triggers name the column through their own queries: binding them while the
    // column has its old name finds the references that resolve to it.
    var snapshot = visible ?? catalog.Build();
    // TEMP binding uses the visible pre-ALTER objects. The catalog builder
    // already owns a copy of the table and all its columns.
    var source = snapshot.FindTable(table.Name);
    var bound = RewriteDependencies(catalog, snapshot, source, source.Columns[column.Ordinal], newName);
    column.Name = newName;
    ValidateDependencies(bound, AfterRename());
    table.Sql = ColumnRenamer.Table(table.Sql, true, table.Name, old, newName);
    RewriteRowExpressions(table, old, newName, renameTable: false);
    RenameParentColumns(table, table.Name, old, newName);
    WriteTable(table);
    // Other tables' foreign keys name the parent's columns.
    foreach (var other in catalog.Tables.Values.ToList())
    {
      if (other.Name == table.Name || !other.ForeignKeys.Any(fk => References(fk, table.Name, old)))
        continue;
      var copy = Replace(other);
      RenameParentColumns(copy, table.Name, old, newName);
      copy.Sql = ColumnRenamer.Table(copy.Sql, false, table.Name, old, newName);
      WriteTable(copy);
    }
  }

  void RewriteRowExpressions(TableDef table, string old, string newName, bool renameTable)
  {
    foreach (var c in table.Columns)
    {
      if (c.GeneratedSql == null)
        continue;
      c.GeneratedSql = ColumnRenamer.Expression(c.GeneratedSql, old, newName, renameTable);
      c.Generated = CatalogStore.ParseExpression(c.GeneratedSql);
    }
    for (var i = 0; i < table.Checks.Count; ++i)
    {
      var check = table.Checks[i];
      var text = ColumnRenamer.Expression(check.Sql, old, newName, renameTable);
      table.Checks[i] = new CheckDef { Name = check.Name, Sql = text, Expression = CatalogStore.ParseExpression(text) };
    }
    foreach (var index in table.Indexes)
    {
      if (index.IsAutoIndex || index.Sql == null)
      {
        if (renameTable)
          WriteIndex(index);
        continue;
      }
      index.Sql = ColumnRenamer.Index(index.Sql, old, newName, renameTable);
      var statement = (CreateIndexStatement)SqlParser.ParseOne(index.Sql);
      index.Where = statement.Where;
      index.WhereSql = statement.Where == null ? null : index.Sql[statement.Where.Start..statement.Where.End];
      if (index.HasExpressions)
        index.Expressions = statement.Columns.Select((c, i) => index.Columns[i].IsExpression ? c.Expression : null).ToArray();
      index.Rebind();
      WriteIndex(index);
    }
  }

  static List<(int Start, int End, string Text)> TableEdits(Binder.TableReferences refs, string newName)
  {
    var edits = new List<(int, int, string)>(refs.Nodes.Count);
    var quoted = ColumnRenamer.QuoteTable(newName);
    foreach (var node in refs.Nodes)
    {
      var text = node switch
      {
        ObjectName n => Prefix(n.Schema) + quoted,
        ColumnExpr c => Prefix(c.Schema) + quoted + "." + ColumnRenamer.Quote(c.Column),
        ResultColumn => quoted + ".*",
        _ => throw new InvalidOperationException(),
      };
      edits.Add((node.Start, node.End, text));
    }
    return edits;

    static string Prefix(string schema) => schema == null ? "" : ColumnRenamer.Quote(schema) + ".";
  }

  /// <summary>
  /// Renames a table and rewrites the stored SQL that names it, as SQLite does: its
  /// statement and its indexes', REFERENCES clauses of every table, and the views and
  /// triggers that read or write it. A view or trigger that bound before must bind after.
  /// </summary>
  void RenameTable(TableDef original, string newName)
  {
    var old = original.Name;
    var snapshot = visible ?? catalog.Build();
    var bound = RewriteDependencies(catalog, snapshot, snapshot.FindTable(old), null, newName);
    var table = Replace(original);
    catalog.Tables.Remove(old);
    table.Name = newName;
    table.Sql = ColumnRenamer.RenameTable(table.Sql, old, newName);
    catalog.Tables[table.Name] = table;
    // Free generated names before another table can take the old name.
    // RewriteRowExpressions persists the new names with the table reference.
    var autoIndexNumber = 0;
    foreach (var index in table.Indexes)
    {
      if (!index.IsAutoIndex)
        continue;
      catalog.Indexes.Remove(index.Name);
      index.Name = AutoIndexName(newName, ref autoIndexNumber);
      catalog.Indexes.Add(index.Name, index);
    }
    RewriteRowExpressions(table, old, newName, renameTable: true);
    // REFERENCES clauses, of this table too.
    foreach (var other in catalog.Tables.Values.ToList())
    {
      if (!other.ForeignKeys.Any(fk => string.Equals(fk.ParentTable, old, StringComparison.OrdinalIgnoreCase)))
      {
        if (ReferenceEquals(other, table))
          WriteTable(table);
        continue;
      }
      var copy = Replace(other);
      for (var i = 0; i < copy.ForeignKeys.Count; ++i)
      {
        if (!string.Equals(copy.ForeignKeys[i].ParentTable, old, StringComparison.OrdinalIgnoreCase))
          continue;
        var fk = copy.ForeignKeys[i].CopyMembers();
        fk.ParentTable = newName;
        copy.ForeignKeys[i] = fk;
      }
      copy.Sql = ColumnRenamer.ReferencedTable(copy.Sql, old, newName);
      WriteTable(copy);
    }
    ValidateDependencies(bound, AfterRename());
  }

  CatalogSnapshot AfterRename() => temp
      ? ZoneTreeSqlSession.WithTemporary(visible.Main ?? visible, catalog.Build())
      : catalog.Build();

  CatalogSnapshot RenameTemporaryDependencies(AlterTableStatement statement)
  {
    var before = Session.Catalog;
    var temporary = before.Temp;
    if (temporary == null || temporary.Views.Count == 0 && temporary.Triggers.Count == 0)
      return null;
    var original = before.Main.FindTable(statement.Table.Name);
    var column = statement.Action == AlterTableAction.RenameColumn ? original.FindColumn(statement.ColumnName) : null;
    var builder = temporary.ToBuilder();
    var bound = RewriteDependencies(builder, before, original, column, statement.NewName);
    var result = builder.Build();
    ValidateDependencies(bound, ZoneTreeSqlSession.WithTemporary(catalog.Build(), result));
    return result;
  }

  // Bind all references against the old definitions before installing any edits.
  (List<ViewDef> Views, List<TriggerDef> Triggers) RewriteDependencies(CatalogBuilder objects,
      CatalogSnapshot before, TableDef table, ColumnDef column, string newName)
  {
    var views = new List<ViewDef>();
    var triggers = new List<TriggerDef>();
    foreach (var view in objects.Views.Values)
    {
      string text;
      if (column != null)
      {
        if (!RenamedInView(view, column, column.Name, newName, before, out text))
          continue;
      }
      else
      {
        var refs = new Binder.TableReferences(table);
        try
        {
          new Binder(before, view.Sql, null, false) { Renaming = refs }
              .Bind(new SelectStatement { Query = view.Query, Start = view.Query.Start, End = view.Query.End });
        }
        catch (ZoneTreeSqlException)
        {
          continue;
        }
        text = refs.Nodes.Count == 0 ? null : ColumnRenamer.Apply(view.Sql, TableEdits(refs, newName));
      }
      if (text == null)
        views.Add(view);
      else
      {
        var statement = (CreateViewStatement)SqlParser.ParseOne(text);
        views.Add(new ViewDef { Name = view.Name, ObjectId = view.ObjectId, Temporary = view.Temporary,
            Columns = statement.Columns, Query = statement.Query, Sql = text });
      }
    }
    foreach (var trigger in objects.Triggers.Values)
    {
      var refs = new Binder.TableReferences(table);
      var found = column == null ? null : new List<ColumnExpr>();
      if (!Binds(trigger, before, column == null ? null : Collector(column, column.Name, found), out _, refs))
        continue;
      var onTarget = trigger.Temporary ? trigger.TargetId == table.ObjectId :
          string.Equals(trigger.Table, table.Name, StringComparison.OrdinalIgnoreCase);
      string text;
      if (column != null)
        text = ColumnRenamer.Trigger(trigger.Sql, found, onTarget, refs.Nodes, column.Name, newName);
      else
      {
        var edits = TableEdits(refs, newName);
        if (onTarget)
          edits.AddRange(ColumnRenamer.TableAfterOn(trigger.Sql, table.Name, newName));
        text = edits.Count == 0 ? trigger.Sql : ColumnRenamer.Apply(trigger.Sql, edits);
      }
      if (text == trigger.Sql)
        triggers.Add(trigger);
      else
      {
        var renamed = CatalogStore.TriggerFromSql(trigger.Name, trigger.ObjectId, text);
        renamed.Temporary = trigger.Temporary;
        renamed.TargetId = trigger.TargetId;
        triggers.Add(renamed);
      }
    }
    foreach (var view in views)
    {
      if (objects.Views[view.Name] == view)
        continue;
      objects.Views[view.Name] = view;
      if (!view.Temporary)
        WriteView(view);
    }
    foreach (var trigger in triggers)
    {
      if (objects.Triggers[trigger.Name] == trigger)
        continue;
      objects.Triggers[trigger.Name] = trigger;
      if (!trigger.Temporary)
        WriteTrigger(trigger);
    }
    return (views, triggers);
  }

  // A view or trigger that bound before the rename must still bind after it.
  static void ValidateDependencies((List<ViewDef> Views, List<TriggerDef> Triggers) bound, CatalogSnapshot after)
  {
    foreach (var view in bound.Views)
    {
      try
      {
        new Binder(after, view.Sql, null, false).Bind(new SelectStatement { Query = view.Query, Start = view.Query.Start, End = view.Query.End });
      }
      catch (ZoneTreeSqlException e)
      {
        throw ZoneTreeSqlException.Error($"error in view {view.Name} after rename: {e.Message}");
      }
    }
    foreach (var trigger in bound.Triggers)
    {
      if (!Binds(trigger, after, null, out var message))
        throw ZoneTreeSqlException.Error($"error in trigger {trigger.Name} after rename: {message}");
    }
  }

  /// <summary>Collects the references that resolve to a column with its old name.</summary>
  static Action<ColumnExpr, ColumnDef> Collector(ColumnDef column, string old, List<ColumnExpr> found) => (c, source) =>
  {
    if (ReferenceEquals(source, column) && string.Equals(c.Column, old, StringComparison.OrdinalIgnoreCase) && !found.Contains(c))
      found.Add(c);
  };

  /// <summary>
  /// Binds a view, collecting the references to the column: false when it does not bind;
  /// sql is its statement with the column renamed, or null when it does not name it.
  /// </summary>
  static bool RenamedInView(ViewDef view, ColumnDef column, string old, string newName, CatalogSnapshot snapshot, out string sql)
  {
    sql = null;
    var found = new List<ColumnExpr>();
    try
    {
      new Binder(snapshot, view.Sql, null, false) { OnColumn = Collector(column, old, found) }
          .Bind(new SelectStatement { Query = view.Query, Start = view.Query.Start, End = view.Query.End });
    }
    catch (ZoneTreeSqlException)
    {
      return false;
    }
    if (found.Count > 0)
      sql = ColumnRenamer.Apply(view.Sql, ColumnRenamer.Renamed(found, newName));
    return true;
  }

  /// <summary>Binds a trigger's WHEN and body over its table or view; false, with the error, when it does not bind.</summary>
  static bool Binds(TriggerDef trigger, CatalogSnapshot snapshot, Action<ColumnExpr, ColumnDef> onColumn, out string message,
      Binder.TableReferences refs = null)
  {
    message = null;
    var targetSchema = trigger.Temporary && trigger.TargetId < ZoneTreeSqlDatabase.TemporaryIdStart
        ? snapshot.Main ?? snapshot : snapshot;
    var target = targetSchema.FindTable(trigger.Table);
    var targetView = target == null ? targetSchema.FindView(trigger.Table) : null;
    if (target == null && targetView == null)
      return false;
    Binder NewBinder()
    {
      var b = new Binder(snapshot, trigger.Sql, null, false) { OnColumn = onColumn, Renaming = refs };
      b.UseTriggerScope(target, trigger.Event);
      return b;
    }
    try
    {
      target ??= new Binder(snapshot, targetView.Sql, null, false).ViewTable(targetView);
      if (trigger.UpdateColumns != null)
        RequireUpdateColumns(trigger.UpdateColumns, target);
      if (trigger.When != null)
        NewBinder().BindStandaloneOuter(trigger.When);
      foreach (var step in trigger.Body)
        NewBinder().Bind(step);
      return true;
    }
    catch (ZoneTreeSqlException e)
    {
      message = e.Message;
      return false;
    }
  }

  static bool References(ForeignKeyDef fk, string parent, string column) =>
      string.Equals(fk.ParentTable, parent, StringComparison.OrdinalIgnoreCase) &&
      fk.ParentColumns != null && fk.ParentColumns.Any(c => string.Equals(c, column, StringComparison.OrdinalIgnoreCase));

  /// <summary>Renames a parent column in a table's foreign keys, on copies: the published ones stay.</summary>
  static void RenameParentColumns(TableDef table, string parent, string old, string newName)
  {
    for (var i = 0; i < table.ForeignKeys.Count; ++i)
    {
      var fk = table.ForeignKeys[i];
      if (!References(fk, parent, old))
        continue;
      var copy = fk.CopyMembers();
      copy.ParentColumns = fk.ParentColumns.Select(c => string.Equals(c, old, StringComparison.OrdinalIgnoreCase) ? newName : c).ToList();
      table.ForeignKeys[i] = copy;
    }
  }

  static string AppendColumnSql(string createSql, string columnSql)
  {
    if (createSql == null)
      return null;
    // Columns must precede any table constraints when the dump is replayed.
    var create = (CreateTableStatement)SqlParser.ParseOne(createSql);
    return create.Columns.Count == 0 ? createSql : createSql.Insert(create.Columns[^1].End, ", " + columnSql);
  }

  static string Quote(string name) =>
      name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') && !char.IsAsciiDigit(name[0]) ? name : "\"" + name.Replace("\"", "\"\"") + "\"";
}
