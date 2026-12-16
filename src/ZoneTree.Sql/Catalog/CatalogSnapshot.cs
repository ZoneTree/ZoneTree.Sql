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
  public CatalogSnapshot Main { get; init; }

  public CatalogSnapshot Temp { get; init; }

  public CatalogSnapshot ForSchema(string schema)
  {
    if (schema == null)
      return this;
    if (schema.Equals("main", StringComparison.OrdinalIgnoreCase))
      return Main ?? this;
    if (schema.Equals("temp", StringComparison.OrdinalIgnoreCase) || schema.Equals("temporary", StringComparison.OrdinalIgnoreCase))
      return Temp ?? Empty;
    throw ZoneTreeSqlException.Error($"unknown database {schema}");
  }

  /// <summary>The functions the application registered on the database; every snapshot of it shares them.</summary>
  public Expressions.FunctionRegistry Functions { get; init; }

  readonly Dictionary<string, TriggerDef[]> triggersByTable;

  public CatalogSnapshot(
      Dictionary<string, TableDef> tables,
      Dictionary<string, IndexDef> indexes,
      Dictionary<string, ViewDef> views,
      long version,
      Dictionary<string, TriggerDef> triggers = null)
  {
    Tables = tables;
    Indexes = indexes;
    Views = views;
    Version = version;
    triggers ??= new Dictionary<string, TriggerDef>(StringComparer.OrdinalIgnoreCase);
    Triggers = triggers;
    triggersByTable = triggers.Values
        .GroupBy(t => t.Table, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.OrderBy(t => t.ObjectId).ToArray(), StringComparer.OrdinalIgnoreCase);
  }

  public TriggerDef[] TriggersOf(string table) => triggersByTable.TryGetValue(table, out var t) ? t : [];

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

  public CatalogBuilder(CatalogSnapshot snapshot)
  {
    functions = snapshot.Functions;
    Tables = new Dictionary<string, TableDef>(snapshot.Tables, StringComparer.OrdinalIgnoreCase);
    Indexes = new Dictionary<string, IndexDef>(snapshot.Indexes, StringComparer.OrdinalIgnoreCase);
    Views = new Dictionary<string, ViewDef>(snapshot.Views, StringComparer.OrdinalIgnoreCase);
    Triggers = new Dictionary<string, TriggerDef>(snapshot.Triggers, StringComparer.OrdinalIgnoreCase);
    version = snapshot.Version;
  }

  public CatalogSnapshot Build(CatalogSnapshot main = null, CatalogSnapshot temp = null) =>
      new(Tables, Indexes, Views, version + 1, Triggers) { Functions = functions, Main = main, Temp = temp };
}
