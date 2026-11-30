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
      0);

  public IReadOnlyDictionary<string, TableDef> Tables { get; }

  public IReadOnlyDictionary<string, IndexDef> Indexes { get; }

  public IReadOnlyDictionary<string, ViewDef> Views { get; }

  /// <summary>Increments with every published change.</summary>
  public long Version { get; }

  public CatalogSnapshot(
      Dictionary<string, TableDef> tables,
      Dictionary<string, IndexDef> indexes,
      Dictionary<string, ViewDef> views,
      long version)
  {
    Tables = tables;
    Indexes = indexes;
    Views = views;
    Version = version;
  }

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

  readonly long version;

  public CatalogBuilder(CatalogSnapshot snapshot)
  {
    Tables = new Dictionary<string, TableDef>(snapshot.Tables, StringComparer.OrdinalIgnoreCase);
    Indexes = new Dictionary<string, IndexDef>(snapshot.Indexes, StringComparer.OrdinalIgnoreCase);
    Views = new Dictionary<string, ViewDef>(snapshot.Views, StringComparer.OrdinalIgnoreCase);
    version = snapshot.Version;
  }

  public CatalogSnapshot Build() => new(Tables, Indexes, Views, version + 1);
}
