namespace ZoneTree.Sql.Catalog;

/// <summary>
/// An immutable view of the schema. A DDL commit publishes a new snapshot.
/// </summary>
internal sealed class CatalogSnapshot
{
  public static readonly CatalogSnapshot Empty = new(
      new Dictionary<string, TableDef>(StringComparer.OrdinalIgnoreCase),
      new Dictionary<string, IndexDef>(StringComparer.OrdinalIgnoreCase),
      new Dictionary<string, ViewDef>(StringComparer.OrdinalIgnoreCase),
      0,
      new Dictionary<string, TriggerDef>(StringComparer.OrdinalIgnoreCase));

  public IReadOnlyDictionary<string, TableDef> Tables { get; }

  public IReadOnlyDictionary<string, IndexDef> Indexes { get; }

  public IReadOnlyDictionary<string, ViewDef> Views { get; }

  public IReadOnlyDictionary<string, TriggerDef> Triggers { get; }

  /// <summary>Increments with every published change.</summary>
  public long Version { get; }

  // A session overlay retains both source maps for qualified references.
  public CatalogSnapshot Main { get; }

  public CatalogSnapshot Temp { get; }

  // Catalog inspections must include main tables hidden by TEMP name lookup.
  public IEnumerable<TableDef> AllTables =>
      Main == null ? Tables.Values : Main.Tables.Values.Concat(Temp.Tables.Values);

  public IEnumerable<ViewDef> AllViews =>
      Main == null ? Views.Values : Main.Views.Values.Concat(Temp.Views.Values);

  public static bool IsSchemaTable(string name) =>
      name.ToLowerInvariant() is "sqlite_schema" or "sqlite_master" or "sqlite_temp_schema" or "sqlite_temp_master";

  public CatalogSnapshot ForSchema(string schema)
  {
    if (schema == null)
      return this;
    return IsTemporarySchema(schema) ? Temp ?? Empty : Main ?? this;
  }

  public static bool IsTemporarySchema(string schema)
  {
    if (schema.Equals("main", StringComparison.OrdinalIgnoreCase))
      return false;
    if (schema.Equals("temp", StringComparison.OrdinalIgnoreCase) || schema.Equals("temporary", StringComparison.OrdinalIgnoreCase))
      return true;
    throw ZoneTreeSqlException.Error($"unknown database {schema}");
  }

  /// <summary>The functions the application registered on the database; every snapshot of it shares them.</summary>
  public Expressions.FunctionRegistry Functions { get; init; }

  readonly Dictionary<int, TriggerDef[]> triggersByTable;

  public CatalogSnapshot(
      Dictionary<string, TableDef> tables,
      Dictionary<string, IndexDef> indexes,
      Dictionary<string, ViewDef> views,
      long version,
      Dictionary<string, TriggerDef> triggers = null,
      CatalogSnapshot main = null,
      CatalogSnapshot temp = null)
  {
    Tables = tables;
    Indexes = indexes;
    Views = views;
    Version = version;
    triggers ??= new Dictionary<string, TriggerDef>(StringComparer.OrdinalIgnoreCase);
    Triggers = triggers;
    Main = main;
    Temp = temp;
    // A TEMP trigger can target a main table. Name shadowing must neither
    // redirect that trigger nor suppress another trigger with the same name.
    var all = main == null ? triggers.Values.AsEnumerable() : main.Triggers.Values.Concat(temp.Triggers.Values);
    var stored = main ?? this;
    triggersByTable = all.GroupBy(t => t.Temporary ? t.TargetId :
            stored.FindTable(t.Table)?.ObjectId ?? stored.FindView(t.Table)?.ObjectId ?? -1)
        .ToDictionary(g => g.Key, g => g.OrderBy(t => t.ObjectId).ToArray());
  }

  public TriggerDef[] TriggersOf(int objectId) => triggersByTable.TryGetValue(objectId, out var t) ? t : [];

  public TableDef FindTable(string name) => Tables.TryGetValue(name, out var t) ? t : null;

  public ViewDef FindView(string name) => Views.TryGetValue(name, out var v) ? v : null;

  public IndexDef FindIndex(string name) => Indexes.TryGetValue(name, out var i) ? i : null;

  /// <summary>Copies the snapshot's maps for a change.</summary>
  public CatalogBuilder ToBuilder() => new(this);
}

internal sealed class CatalogBuilder
{
  public Dictionary<string, TableDef> Tables { get; }

  public Dictionary<string, IndexDef> Indexes { get; }

  public Dictionary<string, ViewDef> Views { get; }

  public Dictionary<string, TriggerDef> Triggers { get; }

  readonly long version;

  readonly Expressions.FunctionRegistry functions;

  public CatalogBuilder(CatalogSnapshot snapshot, Expressions.FunctionRegistry functions = null)
  {
    this.functions = functions ?? snapshot.Functions;
    Tables = new Dictionary<string, TableDef>(snapshot.Tables, StringComparer.OrdinalIgnoreCase);
    Indexes = new Dictionary<string, IndexDef>(snapshot.Indexes, StringComparer.OrdinalIgnoreCase);
    Views = new Dictionary<string, ViewDef>(snapshot.Views, StringComparer.OrdinalIgnoreCase);
    Triggers = new Dictionary<string, TriggerDef>(snapshot.Triggers, StringComparer.OrdinalIgnoreCase);
    version = snapshot.Version;
  }

  public CatalogSnapshot Build(CatalogSnapshot main = null, CatalogSnapshot temp = null) =>
      new(Tables, Indexes, Views, version + 1, Triggers, main, temp) { Functions = functions };
}
