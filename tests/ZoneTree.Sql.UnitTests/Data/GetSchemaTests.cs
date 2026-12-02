using System.Data;
using System.Data.Common;

namespace ZoneTree.Sql.UnitTests.Data;

/// <summary>ADO.NET schema collections from the connection's catalog.</summary>
public sealed class GetSchemaTests
{
  static ZoneTreeSqlConnection Open()
  {
    var c = new ZoneTreeSqlConnection("Data Source=:memory:");
    c.Open();
    c.NativeSession.Execute("CREATE TABLE p (id INTEGER PRIMARY KEY, name TEXT NOT NULL COLLATE NOCASE DEFAULT 'x')");
    c.NativeSession.Execute("CREATE TABLE c (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p (id) ON DELETE CASCADE)");
    c.NativeSession.Execute("CREATE UNIQUE INDEX p_name ON p (name DESC)");
    c.NativeSession.Execute("CREATE INDEX c_expr ON c (pid + 1)");
    c.NativeSession.Execute("CREATE VIEW v AS SELECT name FROM p");
    c.NativeSession.Execute("CREATE TRIGGER t1 AFTER INSERT ON c BEGIN SELECT 1; END");
    return c;
  }

  static string Rows(DataTable t, params string[] columns) =>
      string.Join("\n", t.Rows.Cast<DataRow>().Select(r => string.Join("|", columns.Select(c => r[c] is DBNull ? "NULL" : Convert.ToString(r[c], System.Globalization.CultureInfo.InvariantCulture)))));

  [Test]
  public void Standard()
  {
    using var c = Open();
    var collections = c.GetSchema();
    Assert.That(Rows(collections, "CollectionName"), Does.Contain("Tables").And.Contain("IndexColumns").And.Contain("ForeignKeys"));
    Assert.That(c.GetSchema(DbMetaDataCollectionNames.DataSourceInformation).Rows[0][DbMetaDataColumnNames.DataSourceProductName], Is.EqualTo("ZoneTree.Sql"));
    Assert.That(Rows(c.GetSchema("DataTypes"), "TypeName"), Does.Contain("INTEGER").And.Contain("TEXT"));
    Assert.That(Rows(c.GetSchema("ReservedWords"), "ReservedWord"), Does.Contain("SELECT"));
    Assert.That(Rows(c.GetSchema("Restrictions"), "CollectionName", "RestrictionName", "RestrictionNumber"), Does.Contain("Columns|Table|3"));
    Assert.That(() => c.GetSchema("Nope"), Throws.ArgumentException);
  }

  [Test]
  public void Catalog()
  {
    using var c = Open();
    Assert.That(Rows(c.GetSchema("Tables"), "TABLE_NAME", "TABLE_TYPE"), Is.EqualTo("c|BASE TABLE\np|BASE TABLE\nv|VIEW"));
    Assert.That(Rows(c.GetSchema("Tables", [null, null, null, "VIEW"]), "TABLE_NAME"), Is.EqualTo("v"));
    Assert.That(Rows(c.GetSchema("Columns", [null, null, "p"]), "COLUMN_NAME", "ORDINAL_POSITION", "IS_NULLABLE", "DATA_TYPE", "PRIMARY_KEY", "COLLATION_NAME", "COLUMN_DEFAULT"),
        Is.EqualTo("id|1|YES|INTEGER|True|BINARY|NULL\nname|2|NO|TEXT|False|NOCASE|'x'"));
    Assert.That(Rows(c.GetSchema("Views"), "TABLE_NAME", "VIEW_DEFINITION"), Is.EqualTo("v|CREATE VIEW v AS SELECT name FROM p"));
    Assert.That(Rows(c.GetSchema("Indexes", ["main", null, "p"]), "INDEX_NAME", "UNIQUE", "ORIGIN"), Is.EqualTo("p_name|True|c"));
    Assert.That(Rows(c.GetSchema("IndexColumns"), "INDEX_NAME", "COLUMN_NAME", "ORDINAL_POSITION", "SORT_ORDER", "COLLATION_NAME"),
        Is.EqualTo("c_expr|NULL|1|ASC|BINARY\np_name|name|1|DESC|NOCASE"));
    Assert.That(Rows(c.GetSchema("ForeignKeys"), "TABLE_NAME", "COLUMN_NAME", "REFERENCED_TABLE_NAME", "REFERENCED_COLUMN_NAME", "DELETE_RULE", "UPDATE_RULE"),
        Is.EqualTo("c|pid|p|id|CASCADE|NO ACTION"));
    Assert.That(Rows(c.GetSchema("Triggers"), "TRIGGER_NAME", "TABLE_NAME", "TIMING", "EVENT"), Is.EqualTo("t1|c|AFTER|INSERT"));
    // Another catalog matches nothing.
    Assert.That(c.GetSchema("Tables", ["other"]).Rows, Is.Empty);
  }
}
