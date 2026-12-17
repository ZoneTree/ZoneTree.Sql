using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Catalog;

/// <summary>
/// A collation: the three built in, or, from <see cref="Collations.FirstRegistered"/> up,
/// one an application registered, numbered in the process.
/// </summary>
internal enum Collation : byte
{
  Binary,
  NoCase,
  RTrim,
}

internal static class Collations
{
  /// <summary>The number of the first registered collation; stored ones are found by name.</summary>
  public const int FirstRegistered = 16;

  sealed class Registered(string name, ZoneTreeSqlCollation sortKey)
  {
    public readonly string Name = name;

    public ZoneTreeSqlCollation SortKey = sortKey;
  }

  static readonly object gate = new();

  static Registered[] registered = [];

  static Dictionary<string, Collation> byName = new(StringComparer.OrdinalIgnoreCase);

  static bool BuiltIn(string name, out Collation collation)
  {
    switch (name.ToUpperInvariant())
    {
      case "BINARY":
        collation = Collation.Binary;
        return true;
      case "NOCASE":
        collation = Collation.NoCase;
        return true;
      case "RTRIM":
        collation = Collation.RTrim;
        return true;
      default:
        collation = Collation.Binary;
        return false;
    }
  }

  /// <summary>A collation by name: built in, or registered by the application.</summary>
  public static bool TryParse(string name, out Collation collation)
  {
    if (BuiltIn(name, out collation))
      return true;
    if (byName.TryGetValue(name, out collation) && registered[(int)collation - FirstRegistered].SortKey != null)
      return true;
    collation = Collation.Binary;
    return false;
  }

  /// <summary>
  /// Registers a collation for the process. A name keeps its function: indexes store keys
  /// in its order, so registering a name again with another function is an error.
  /// </summary>
  public static void Register(string name, ZoneTreeSqlCollation sortKey)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(name);
    ArgumentNullException.ThrowIfNull(sortKey);
    if (BuiltIn(name, out _))
      throw new ArgumentException($"{name} is a built-in collation", nameof(name));
    lock (gate)
    {
      var collation = Resolve(name);
      var entry = registered[(int)collation - FirstRegistered];
      if (entry.SortKey != null && !ReferenceEquals(entry.SortKey, sortKey))
        throw new InvalidOperationException($"the collation {name} is already registered");
      entry.SortKey = sortKey;
    }
  }

  /// <summary>
  /// The number of a registered collation by name; a stored schema names one before the
  /// application registers it, and using it before then is an error.
  /// </summary>
  public static Collation Resolve(string name)
  {
    if (BuiltIn(name, out var builtIn))
      return builtIn;
    lock (gate)
    {
      if (byName.TryGetValue(name, out var found))
        return found;
      if (FirstRegistered + registered.Length > byte.MaxValue)
        throw ZoneTreeSqlException.Error("too many collations");
      var collation = (Collation)(FirstRegistered + registered.Length);
      registered = [.. registered, new Registered(name, null)];
      byName = new(byName, StringComparer.OrdinalIgnoreCase) { [name] = collation };
      return collation;
    }
  }

  public static bool IsRegistered(Collation collation) => (int)collation >= FirstRegistered;

  /// <summary>The key of text under a registered collation: its byte order is the collation's.</summary>
  public static byte[] SortKey(Collation collation, ReadOnlySpan<byte> text)
  {
    var entry = registered[(int)collation - FirstRegistered];
    var sortKey = entry.SortKey ?? throw ZoneTreeSqlException.Error($"no such collation sequence: {entry.Name}");
    return sortKey(text);
  }

  public static string Name(this Collation collation) => collation switch
  {
    Collation.Binary => "BINARY",
    Collation.NoCase => "NOCASE",
    Collation.RTrim => "RTRIM",
    _ => registered[(int)collation - FirstRegistered].Name,
  };
}

internal sealed class ColumnDef
{
  public string Name { get; set; }

  /// <summary>The position of the column in the table.</summary>
  public int Ordinal { get; set; }

  /// <summary>The stable id of the column, never reused within its table.</summary>
  public int ColumnId { get; set; }

  public SqlType Type { get; set; }

  /// <summary>The type name as declared, e.g. VARCHAR(20).</summary>
  public string DeclaredType { get; set; }

  public bool NotNull { get; set; }

  public ConflictAction NotNullAction { get; set; }

  public Collation Collation { get; set; }

  // An explicit cast of a numeric column to TEXT can inherit its
  // declared collation. Numeric keys themselves always use binary order.
  public Collation KeyCollation => Type == SqlType.Text ? Collation : Collation.Binary;

  /// <summary>The DEFAULT expression, or null.</summary>
  public Expr Default { get; set; }

  public string DefaultSql { get; set; }

  /// <summary>The position of the column in the primary key, or -1.</summary>
  public int PrimaryKeyPosition { get; set; } = -1;

  /// <summary>The scale of DECIMAL(p, s), or -1.</summary>
  public int DecimalScale { get; set; } = -1;

  public int DecimalPrecision { get; set; } = -1;

  /// <summary>GENERATED ALWAYS AS expression, or null.</summary>
  public Expr Generated { get; set; }

  public bool GeneratedStored { get; set; }

  public bool IsVirtual => Generated != null && !GeneratedStored;

  public string GeneratedSql { get; set; }

  public bool IsPrimaryKey => PrimaryKeyPosition >= 0;

  public ColumnDef CopyMembers() => (ColumnDef)MemberwiseClone();
}

/// <summary>
/// A column of a key: of the primary key or of an index.
/// </summary>
internal readonly record struct KeyColumn(int Ordinal, bool Descending, Collation Collation)
{
  /// <summary>The ordinal of an index column that is an expression over the row.</summary>
  public const int ExpressionOrdinal = -1;

  public bool IsExpression => Ordinal == ExpressionOrdinal;
}

internal sealed class IndexDef
{
  /// <summary>A TEMP object: one session's, kept out of the stored catalog, dropped when the session closes.</summary>
  public bool Temporary { get; set; }

  public string Name { get; set; }

  public int ObjectId { get; set; }

  public int StorageId { get; set; }

  public TableDef Table { get; set; }

  // Shared by all schema versions, without retaining an old catalog.
  public Expressions.FunctionRegistry Functions { get; init; }

  public KeyColumn[] Columns { get; set; }

  public bool Unique { get; set; }

  public ConflictAction UniqueAction { get; set; }

  /// <summary>True when a UNIQUE or PRIMARY KEY constraint created the index.</summary>
  public bool IsAutoIndex { get; set; }

  public static string AutoName(string table, int number) => $"sqlite_autoindex_{table}_{number}";

  /// <summary>The partial-index predicate, or null.</summary>
  public Expr Where { get; set; }

  public string WhereSql { get; set; }

  // Survives catalog copies. A reopened index binds after the application
  // has had a chance to register its deterministic functions again.
  public long PredicateVersion = -1;

  // A virtual key, included value or predicate input can depend on functions
  // indirectly. A rebuilt index starts at the registry version of its backfill.
  public long VirtualVersion = -1;

  /// <summary>
  /// The INCLUDE columns, kept with the definition. Entries do not store their
  /// values, so writes, builds and reads of the index ignore them.
  /// </summary>
  public int[] Include { get; set; } = [];

  /// <summary>
  /// The expressions of the expression columns, by key position, null for plain columns;
  /// null when the index has none. Kept in the CREATE INDEX statement.
  /// </summary>
  public Expr[] Expressions { get; set; }

  public bool HasExpressions => Expressions != null;

  IndexKeyExpressions keyExpressions;
  PartialIndex partial;

  public PartialIndex Partial =>
      partial ?? Interlocked.CompareExchange(ref partial, new PartialIndex(this), null) ?? partial;

  /// <summary>The expression columns bound over the table and compiled, made when first needed.</summary>
  public IndexKeyExpressions KeyExpressions =>
      keyExpressions ?? Interlocked.CompareExchange(ref keyExpressions, new IndexKeyExpressions(this), null) ?? keyExpressions;

  /// <summary>The type of a key column: its column's, or its expression's.</summary>
  public SqlType KeyType(int position)
  {
    var c = Columns[position];
    if (c.IsExpression)
      return KeyExpressions.Types[position];
    return c.Ordinal == Table.Columns.Length ? SqlType.Integer : Table.Columns[c.Ordinal].Type;
  }

  /// <summary>The CREATE INDEX statement, or null for an automatic index.</summary>
  public string Sql { get; set; }

  /// <summary>Binds the expression columns again when next needed: the table's columns changed.</summary>
  public void Rebind()
  {
    keyExpressions = null;
    partial = null;
  }

  /// <summary>A copy that binds its expressions again: the table's columns may change.</summary>
  public IndexDef CopyMembers()
  {
    var copy = (IndexDef)MemberwiseClone();
    copy.Rebind();
    return copy;
  }
}

internal sealed class CheckDef
{
  public string Name { get; set; }

  public string Sql { get; set; }

  public Expr Expression { get; set; }
}

internal sealed class ForeignKeyDef
{
  // Preserved by CopyMembers across ALTER, distinct after DROP and CREATE.
  internal readonly object Identity = new();

  public string Name { get; set; }

  public int[] Columns { get; set; }

  public string ParentTable { get; set; }

  /// <summary>The referenced column names, or null for the parent's primary key.</summary>
  public List<string> ParentColumns { get; set; }

  public ForeignKeyAction OnDelete { get; set; }

  public ForeignKeyDef CopyMembers() => (ForeignKeyDef)MemberwiseClone();

  public ForeignKeyAction OnUpdate { get; set; }

  public bool Deferred { get; set; }
}

internal abstract class RelationDef
{
  /// <summary>A TEMP object: one session's, kept out of the stored catalog, dropped when the session closes.</summary>
  public bool Temporary { get; set; }

  public string Name { get; set; }

  public int ObjectId { get; set; }

  /// <summary>The commit timestamp of the last DDL on this table or view.</summary>
  public long Version { get; set; }

  public void RequireVisible(long snapshotTimestamp)
  {
    if (Version > snapshotTimestamp)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Schema, $"the schema of {Name} changed after the transaction began");
  }

  /// <summary>Cleared when a DDL replaces this definition.</summary>
  public volatile bool IsCurrent = true;
}

internal sealed class TableDef : RelationDef
{
  public int StorageId { get; set; }

  /// <summary>This table's storage started empty during this open. A reopened table must
  /// recover its rowid counter from disk, so this flag is never persisted.</summary>
  public bool CreatedSinceOpen { get; set; }

  /// <summary>
  /// The storage id of the table's out-of-row values: chunks keyed by (this id, row key, column id,
  /// chunk number) (docs/design.md §3.1). Every table has one, so a column added later needs no DDL
  /// on storage, and an empty one costs nothing. A truncate gives it a new id with the table's.
  /// </summary>
  public int OverflowStorageId { get; set; }

  public ColumnDef[] Columns { get; set; }

  /// <summary>
  /// The key columns. A table without a declared primary key, or with an
  /// INTEGER PRIMARY KEY, is keyed by its rowid: one Integer key column.
  /// </summary>
  public KeyColumn[] Key { get; set; }

  public ConflictAction PrimaryKeyAction { get; set; }

  /// <summary>
  /// True when the key is a rowid: the table has no primary key (a hidden rowid)
  /// or its primary key is one INTEGER column (the rowid alias).
  /// </summary>
  public bool IsRowidTable { get; set; }

  /// <summary>The ordinal of the INTEGER PRIMARY KEY column, or -1 for a hidden rowid.</summary>
  public int RowidColumn { get; set; } = -1;

  public bool AutoIncrement { get; set; }

  public List<IndexDef> Indexes { get; set; } = [];

  public List<CheckDef> Checks { get; set; } = [];

  public List<ForeignKeyDef> ForeignKeys { get; set; } = [];

  /// <summary>The next column id to assign.</summary>
  public int NextColumnId { get; set; }

  /// <summary>Every layout a stored row may use, by schema version.</summary>
  public Dictionary<int, RowLayout> Layouts { get; set; } = [];

  public RowLayout Layout { get; set; }

  /// <summary>For each position of the current layout, the column ordinal it stores.</summary>
  public int[] StoredOrdinals { get; set; }

  /// <summary>For each column ordinal, its position in the current layout, or -1 for a key column.</summary>
  public int[] LayoutPositionOfOrdinal { get; set; }

  /// <summary>For each column ordinal, its position in the key, or -1.</summary>
  public int[] KeyPositionOfOrdinal { get; set; }

  public string Sql { get; set; }

  /// <summary>
  /// For a view's stand-in in DML through INSTEAD OF triggers, the view: the table has its
  /// columns and no storage. Null for a table.
  /// </summary>
  public ViewDef View { get; set; }

  public int ColumnCount => Columns.Length;

  /// <summary>For key comparisons, the rowid slot and its INTEGER PRIMARY KEY name the same column.</summary>
  public int ResolveRowidAlias(int ordinal) => ordinal == ColumnCount && RowidColumn >= 0 ? RowidColumn : ordinal;

  public bool HasVirtualColumns { get; private set; }

  /// <summary>NOT NULL checks in conflict resolution order, excluding the separately handled rowid.</summary>
  public ColumnDef[] NotNullColumns { get; private set; } = [];

  public ColumnDef FindColumn(string name)
  {
    foreach (var c in Columns)
    {
      if (string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
        return c;
    }
    return null;
  }

  /// <summary>
  /// The type of key position i: the column's type, or Integer for a hidden rowid.
  /// </summary>
  public SqlType KeyType(int i) => Key[i].Ordinal < 0 ? SqlType.Integer : Columns[Key[i].Ordinal].Type;

  /// <summary>
  /// Creates a new layout version from the current columns and makes it current. Key
  /// columns are stored in the key only; a key column with a non-binary collation also
  /// keeps its original value in the row, because the key holds the collated form.
  /// </summary>
  public void BuildLayout(int version)
  {
    var stored = new List<int>();
    var keyPositions = KeyPositions();
    foreach (var c in Columns)
    {
      if (c.IsVirtual)
        continue;
      var keyPos = keyPositions[c.Ordinal];
      if (keyPos >= 0 && Key[keyPos].Collation == Collation.Binary)
        continue;
      stored.Add(c.Ordinal);
    }
    var ids = stored.Select(o => Columns[o].ColumnId).ToArray();
    var types = stored.Select(o => Columns[o].Type).ToArray();
    Layouts[version] = new RowLayout(version, ids, types);
    BuildDerived(version);
  }

  int[] KeyPositions()
  {
    var positions = new int[Columns.Length];
    Array.Fill(positions, -1);
    for (var k = 0; k < Key.Length; ++k)
    {
      if (Key[k].Ordinal >= 0 && Key[k].Ordinal < Columns.Length)
        positions[Key[k].Ordinal] = k;
    }
    return positions;
  }

  /// <summary>Builds the maps between column ordinals, key positions and the current layout.</summary>
  public void BuildDerived(int version)
  {
    Layout = Layouts[version];
    HasVirtualColumns = false;
    var inputs = 0;
    var generated = 0;
    foreach (var column in Columns)
    {
      HasVirtualColumns |= column.IsVirtual;
      if (!column.NotNull || column.Ordinal == RowidColumn)
        continue;
      if (column.Generated == null)
        ++inputs;
      else
        ++generated;
    }
    // Generated values depend on inputs that a NOT NULL policy can
    // replace. Check inputs first, retaining declaration order in each group.
    NotNullColumns = inputs + generated == 0 ? [] : new ColumnDef[inputs + generated];
    if (NotNullColumns.Length != 0)
    {
      var next = 0;
      var nextGenerated = inputs;
      foreach (var column in Columns)
        if (column.NotNull && column.Ordinal != RowidColumn)
          NotNullColumns[column.Generated == null ? next++ : nextGenerated++] = column;
    }
    KeyPositionOfOrdinal = KeyPositions();
    LayoutPositionOfOrdinal = new int[Columns.Length];
    Array.Fill(LayoutPositionOfOrdinal, -1);
    StoredOrdinals = new int[Layout.Count];
    for (var p = 0; p < Layout.Count; ++p)
    {
      var ordinal = Array.FindIndex(Columns, c => c.ColumnId == Layout.ColumnIds[p]);
      StoredOrdinals[p] = ordinal;
      if (ordinal >= 0)
        LayoutPositionOfOrdinal[ordinal] = p;
    }
  }

  /// <summary>
  /// A copy for a DDL to change: new column, index, constraint and layout objects, so
  /// the published snapshot is never mutated.
  /// </summary>
  public TableDef Clone()
  {
    var copy = (TableDef)MemberwiseClone();
    copy.IsCurrent = true;
    copy.Columns = Columns.Select(c => (ColumnDef)c.CopyMembers()).ToArray();
    copy.Key = (KeyColumn[])Key.Clone();
    copy.Checks = [.. Checks];
    copy.ForeignKeys = [.. ForeignKeys];
    copy.Layouts = new Dictionary<int, RowLayout>(Layouts);
    copy.Indexes = Indexes.Select(i =>
    {
      var index = i.CopyMembers();
      index.Table = copy;
      index.Columns = (KeyColumn[])i.Columns.Clone();
      return index;
    }).ToList();
    copy.BuildDerived(Layout.Version);
    return copy;
  }

  public IndexDef FindIndex(string name)
  {
    foreach (var index in Indexes)
    {
      if (string.Equals(index.Name, name, StringComparison.OrdinalIgnoreCase))
        return index;
    }
    return null;
  }
}

internal sealed class ViewDef : RelationDef
{
  public ViewDef CopyMembers() => (ViewDef)MemberwiseClone();

  public List<string> Columns { get; set; }

  public SelectQuery Query { get; set; }

  public string Sql { get; set; }
}

internal sealed class TriggerDef
{
  /// <summary>A TEMP trigger's target at creation, independent of later name resolution.</summary>
  public int TargetId { get; set; }

  /// <summary>A TEMP object: one session's, kept out of the stored catalog, dropped when the session closes.</summary>
  public bool Temporary { get; set; }

  public string Name { get; set; }

  public int ObjectId { get; set; }

  public string Table { get; set; }

  public TriggerTime Time { get; set; }

  public TriggerEvent Event { get; set; }

  /// <summary>UPDATE OF columns, or null for any update.</summary>
  public List<string> UpdateColumns { get; set; }

  public Expr When { get; set; }

  public List<Statement> Body { get; set; }

  public string Sql { get; set; }
}
