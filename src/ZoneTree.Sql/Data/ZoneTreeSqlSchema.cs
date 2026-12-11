using System.Data;
using System.Data.Common;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql;

/// <summary>
/// The ADO.NET schema collections: the standard ones, and the database's tables, columns,
/// views, indexes, index columns, foreign keys and triggers, from the connection's catalog
/// (TEMP objects included). Restrictions filter by catalog, schema, then names, in the
/// order <c>GetSchema("Restrictions")</c> lists; a null restriction matches anything.
/// </summary>
public sealed partial class ZoneTreeSqlConnection
{
  static readonly (string Name, string[] Restrictions)[] Collections =
  [
    (DbMetaDataCollectionNames.MetaDataCollections, []),
    (DbMetaDataCollectionNames.DataSourceInformation, []),
    (DbMetaDataCollectionNames.DataTypes, []),
    (DbMetaDataCollectionNames.ReservedWords, []),
    (DbMetaDataCollectionNames.Restrictions, []),
    ("Tables", ["Catalog", "Schema", "Table", "TableType"]),
    ("Columns", ["Catalog", "Schema", "Table", "Column"]),
    ("Views", ["Catalog", "Schema", "Table"]),
    ("Indexes", ["Catalog", "Schema", "Table", "Index"]),
    ("IndexColumns", ["Catalog", "Schema", "Table", "Index", "Column"]),
    ("ForeignKeys", ["Catalog", "Schema", "Table"]),
    ("Triggers", ["Catalog", "Schema", "Table", "Trigger"]),
  ];

  /// <summary>The MetaDataCollections collection: the schema collections this connection has.</summary>
  public override DataTable GetSchema() => GetSchema(DbMetaDataCollectionNames.MetaDataCollections);

  /// <summary>A schema collection, unfiltered. The name is matched without regard to case.</summary>
  public override DataTable GetSchema(string collectionName) => GetSchema(collectionName, null);

  /// <summary>
  /// A schema collection, filtered by restriction values in the order <c>GetSchema("Restrictions")</c>
  /// lists them; a null value matches anything. An unknown collection or too many restrictions
  /// throw <see cref="ArgumentException"/>.
  /// </summary>
  public override DataTable GetSchema(string collectionName, string[] restrictionValues)
  {
    ArgumentNullException.ThrowIfNull(collectionName);
    var entry = Array.Find(Collections, c => string.Equals(c.Name, collectionName, StringComparison.OrdinalIgnoreCase));
    if (entry.Name == null)
      throw new ArgumentException($"The schema collection {collectionName} is not supported.", nameof(collectionName));
    restrictionValues ??= [];
    if (restrictionValues.Length > entry.Restrictions.Length)
      throw new ArgumentException($"{entry.Name} takes at most {entry.Restrictions.Length} restrictions.", nameof(restrictionValues));
    string R(int i) => i < restrictionValues.Length ? restrictionValues[i] : null;
    bool Match(int i, string value) => R(i) == null || string.Equals(R(i), value, StringComparison.OrdinalIgnoreCase);
    // Catalog "main" (also for TEMP objects, as SQLite's temp schema is searched first) and no schema.
    bool Scope() => Match(0, "main") && (R(1) == null || R(1).Length == 0);
    switch (entry.Name)
    {
      case "MetaDataCollections":
        {
          var t = Table(entry.Name, Column("CollectionName", typeof(string)), Column("NumberOfRestrictions", typeof(int)), Column("NumberOfIdentifierParts", typeof(int)));
          foreach (var (name, restrictions) in Collections)
            t.Rows.Add(name, restrictions.Length, name is "Tables" or "Views" or "Indexes" or "Triggers" ? 1 : name is "Columns" or "IndexColumns" ? 2 : 0);
          return t;
        }
      case "Restrictions":
        {
          var t = Table(entry.Name, Column("CollectionName", typeof(string)), Column("RestrictionName", typeof(string)), Column("RestrictionDefault", typeof(string)), Column("RestrictionNumber", typeof(int)));
          foreach (var (name, restrictions) in Collections)
          {
            for (var i = 0; i < restrictions.Length; ++i)
              t.Rows.Add(name, restrictions[i], null, i + 1);
          }
          return t;
        }
      case "DataSourceInformation":
        {
          var t = Table(entry.Name, Column(DbMetaDataColumnNames.DataSourceProductName, typeof(string)), Column(DbMetaDataColumnNames.DataSourceProductVersion, typeof(string)),
              Column(DbMetaDataColumnNames.ParameterMarkerFormat, typeof(string)), Column(DbMetaDataColumnNames.ParameterMarkerPattern, typeof(string)),
              Column(DbMetaDataColumnNames.ParameterNameMaxLength, typeof(int)), Column(DbMetaDataColumnNames.QuotedIdentifierPattern, typeof(string)),
              Column(DbMetaDataColumnNames.IdentifierCase, typeof(IdentifierCase)), Column(DbMetaDataColumnNames.QuotedIdentifierCase, typeof(IdentifierCase)),
              Column(DbMetaDataColumnNames.StatementSeparatorPattern, typeof(string)), Column(DbMetaDataColumnNames.StringLiteralPattern, typeof(string)),
              Column(DbMetaDataColumnNames.SupportedJoinOperators, typeof(SupportedJoinOperators)));
          t.Rows.Add("ZoneTree.Sql", ServerVersion, "{0}", @"[:@$][\p{Lo}\p{Lu}\p{Ll}\p{Lm}_][\p{Lo}\p{Lu}\p{Ll}\p{Lm}\p{Nd}_]*", 255,
              "\"(([^\"]|\"\")*)\"", IdentifierCase.Insensitive, IdentifierCase.Insensitive, ";", "'(([^']|'')*)'",
              SupportedJoinOperators.Inner | SupportedJoinOperators.LeftOuter | SupportedJoinOperators.RightOuter | SupportedJoinOperators.FullOuter);
          return t;
        }
      case "DataTypes":
        {
          var t = Table(entry.Name, Column(DbMetaDataColumnNames.TypeName, typeof(string)), Column(DbMetaDataColumnNames.ProviderDbType, typeof(int)),
              Column(DbMetaDataColumnNames.DataType, typeof(string)), Column(DbMetaDataColumnNames.IsNullable, typeof(bool)));
          foreach (var (type, clr, db) in new (SqlType, Type, DbType)[]
          {
            (SqlType.Integer, typeof(long), DbType.Int64), (SqlType.Real, typeof(double), DbType.Double), (SqlType.Text, typeof(string), DbType.String),
            (SqlType.Blob, typeof(byte[]), DbType.Binary), (SqlType.Boolean, typeof(bool), DbType.Boolean), (SqlType.Decimal, typeof(decimal), DbType.Decimal),
            (SqlType.Date, typeof(DateOnly), DbType.Date), (SqlType.Time, typeof(TimeOnly), DbType.Time), (SqlType.Timestamp, typeof(DateTime), DbType.DateTime),
            (SqlType.Uuid, typeof(Guid), DbType.Guid),
          })
            t.Rows.Add(type.DeclaredName(), (int)db, clr.FullName, true);
          return t;
        }
      case "ReservedWords":
        {
          var t = Table(entry.Name, Column(DbMetaDataColumnNames.ReservedWord, typeof(string)));
          foreach (var keyword in Enum.GetValues<Keyword>())
          {
            if (keyword != Keyword.None && KeywordTable.IsReserved(keyword))
              t.Rows.Add(keyword.ToString().ToUpperInvariant());
          }
          return t;
        }
    }
    var catalog = NativeSession.Catalog;
    switch (entry.Name)
    {
      case "Tables":
        {
          var t = Table(entry.Name, Column("TABLE_CATALOG", typeof(string)), Column("TABLE_SCHEMA", typeof(string)), Column("TABLE_NAME", typeof(string)), Column("TABLE_TYPE", typeof(string)),
              Column("TEMPORARY", typeof(bool)), Column("WITHOUT_ROWID", typeof(bool)), Column("SQL", typeof(string)));
          if (Scope())
          {
            foreach (var table in catalog.Tables.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
              if (Match(2, table.Name) && Match(3, "BASE TABLE"))
                t.Rows.Add("main", null, table.Name, "BASE TABLE", table.Temporary, !table.IsRowidTable, table.Sql);
            }
            foreach (var view in catalog.Views.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
              if (Match(2, view.Name) && Match(3, "VIEW"))
                t.Rows.Add("main", null, view.Name, "VIEW", view.Temporary, false, view.Sql);
            }
          }
          return t;
        }
      case "Columns":
        {
          var t = Table(entry.Name, Column("TABLE_CATALOG", typeof(string)), Column("TABLE_SCHEMA", typeof(string)), Column("TABLE_NAME", typeof(string)), Column("COLUMN_NAME", typeof(string)),
              Column("ORDINAL_POSITION", typeof(int)), Column("COLUMN_DEFAULT", typeof(string)), Column("IS_NULLABLE", typeof(string)), Column("DATA_TYPE", typeof(string)),
              Column("PRIMARY_KEY", typeof(bool)), Column("COLLATION_NAME", typeof(string)), Column("GENERATED", typeof(string)));
          if (Scope())
          {
            foreach (var table in catalog.Tables.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
              if (!Match(2, table.Name))
                continue;
              foreach (var c in table.Columns)
              {
                if (Match(3, c.Name))
                {
                  t.Rows.Add("main", null, table.Name, c.Name, c.Ordinal + 1, c.DefaultSql, c.NotNull ? "NO" : "YES", c.DeclaredType ?? c.Type.DeclaredName(),
                      c.IsPrimaryKey, c.Collation.Name(), c.GeneratedSql);
                }
              }
            }
          }
          return t;
        }
      case "Views":
        {
          var t = Table(entry.Name, Column("TABLE_CATALOG", typeof(string)), Column("TABLE_SCHEMA", typeof(string)), Column("TABLE_NAME", typeof(string)), Column("VIEW_DEFINITION", typeof(string)));
          if (Scope())
          {
            foreach (var view in catalog.Views.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
              if (Match(2, view.Name))
                t.Rows.Add("main", null, view.Name, view.Sql);
            }
          }
          return t;
        }
      case "Indexes":
        {
          var t = Table(entry.Name, Column("TABLE_CATALOG", typeof(string)), Column("TABLE_SCHEMA", typeof(string)), Column("TABLE_NAME", typeof(string)), Column("INDEX_NAME", typeof(string)),
              Column("UNIQUE", typeof(bool)), Column("ORIGIN", typeof(string)), Column("PARTIAL", typeof(bool)), Column("SQL", typeof(string)));
          if (Scope())
          {
            foreach (var (table, index) in Indexes(catalog))
            {
              if (Match(2, table.Name) && Match(3, index.Name))
                t.Rows.Add("main", null, table.Name, index.Name, index.Unique, index.IsAutoIndex ? "u" : "c", index.Where != null, index.Sql);
            }
          }
          return t;
        }
      case "IndexColumns":
        {
          var t = Table(entry.Name, Column("TABLE_CATALOG", typeof(string)), Column("TABLE_SCHEMA", typeof(string)), Column("TABLE_NAME", typeof(string)), Column("INDEX_NAME", typeof(string)),
              Column("COLUMN_NAME", typeof(string)), Column("ORDINAL_POSITION", typeof(int)), Column("SORT_ORDER", typeof(string)), Column("COLLATION_NAME", typeof(string)));
          if (Scope())
          {
            foreach (var (table, index) in Indexes(catalog))
            {
              if (!Match(2, table.Name) || !Match(3, index.Name))
                continue;
              for (var i = 0; i < index.Columns.Length; ++i)
              {
                var c = index.Columns[i];
                // An expression column has no name, as PRAGMA index_info reports it.
                var name = c.IsExpression ? null : c.Ordinal < table.Columns.Length ? table.Columns[c.Ordinal].Name : "rowid";
                if (R(4) == null || name != null && Match(4, name))
                  t.Rows.Add("main", null, table.Name, index.Name, name, i + 1, c.Descending ? "DESC" : "ASC", c.Collation.Name());
              }
            }
          }
          return t;
        }
      case "ForeignKeys":
        {
          var t = Table(entry.Name, Column("TABLE_CATALOG", typeof(string)), Column("TABLE_SCHEMA", typeof(string)), Column("TABLE_NAME", typeof(string)), Column("CONSTRAINT_NAME", typeof(string)),
              Column("COLUMN_NAME", typeof(string)), Column("ORDINAL_POSITION", typeof(int)), Column("REFERENCED_TABLE_NAME", typeof(string)), Column("REFERENCED_COLUMN_NAME", typeof(string)),
              Column("UPDATE_RULE", typeof(string)), Column("DELETE_RULE", typeof(string)), Column("DEFERRED", typeof(bool)));
          if (Scope())
          {
            foreach (var table in catalog.Tables.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
              if (!Match(2, table.Name))
                continue;
              foreach (var fk in table.ForeignKeys)
              {
                for (var i = 0; i < fk.Columns.Length; ++i)
                {
                  t.Rows.Add("main", null, table.Name, fk.Name, table.Columns[fk.Columns[i]].Name, i + 1, fk.ParentTable, fk.ParentColumns?[i],
                      Rule(fk.OnUpdate), Rule(fk.OnDelete), fk.Deferred);
                }
              }
            }
          }
          return t;
        }
      default:
        {
          var t = Table(entry.Name, Column("TABLE_CATALOG", typeof(string)), Column("TABLE_SCHEMA", typeof(string)), Column("TABLE_NAME", typeof(string)), Column("TRIGGER_NAME", typeof(string)),
              Column("TIMING", typeof(string)), Column("EVENT", typeof(string)), Column("SQL", typeof(string)));
          if (Scope())
          {
            foreach (var trigger in catalog.Triggers.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
              if (Match(2, trigger.Table) && Match(3, trigger.Name))
              {
                t.Rows.Add("main", null, trigger.Table, trigger.Name,
                    trigger.Time switch { TriggerTime.Before => "BEFORE", TriggerTime.After => "AFTER", _ => "INSTEAD OF" },
                    trigger.Event.ToString().ToUpperInvariant(), trigger.Sql);
              }
            }
          }
          return t;
        }
    }
  }

  static IEnumerable<(TableDef Table, IndexDef Index)> Indexes(CatalogSnapshot catalog) =>
      catalog.Tables.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
          .SelectMany(t => t.Indexes.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Select(i => (t, i)));

  static string Rule(ForeignKeyAction action) => action switch
  {
    ForeignKeyAction.Restrict => "RESTRICT",
    ForeignKeyAction.SetNull => "SET NULL",
    ForeignKeyAction.SetDefault => "SET DEFAULT",
    ForeignKeyAction.Cascade => "CASCADE",
    _ => "NO ACTION",
  };

  static DataTable Table(string name, params DataColumn[] columns)
  {
    var t = new DataTable(name) { Locale = System.Globalization.CultureInfo.InvariantCulture };
    t.Columns.AddRange(columns);
    return t;
  }

  /// <summary>A column of a schema table. Callers name the type with typeof, which the trimmer keeps.</summary>
  static DataColumn Column(string name,
      [System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(
          System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicFields |
          System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicProperties)] Type type) => new(name, type);
}
