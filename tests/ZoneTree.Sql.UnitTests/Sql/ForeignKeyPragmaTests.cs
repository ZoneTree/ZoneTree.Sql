namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>PRAGMA foreign_key_list, foreign_key_check and write_concurrency, against SQLite 3.53.</summary>
public sealed class ForeignKeyPragmaTests : SqlTestBase
{
  [SetUp]
  public void CreateTables()
  {
    Exec("PRAGMA foreign_keys = OFF");
    Exec("CREATE TABLE p (id INTEGER PRIMARY KEY, a INTEGER, b INTEGER, UNIQUE (a, b))");
    Exec("CREATE TABLE c (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p ON DELETE CASCADE, x INTEGER, y INTEGER, " +
        "FOREIGN KEY (x, y) REFERENCES p (a, b) ON UPDATE SET NULL DEFERRABLE INITIALLY DEFERRED)");
  }

  [Test]
  public void ListsKeys()
  {
    Assert.That(Query("PRAGMA foreign_key_list(c)"), Is.EqualTo(
        "0|0|p|x|a|SET NULL|NO ACTION|NONE\n0|1|p|y|b|SET NULL|NO ACTION|NONE\n1|0|p|pid|NULL|NO ACTION|CASCADE|NONE"));
    Assert.That(Query("PRAGMA foreign_key_list(p)"), Is.EqualTo(""));
  }

  [Test]
  public void ChecksRows()
  {
    Exec("INSERT INTO p VALUES (1, 1, 1)");
    Exec("INSERT INTO c VALUES (1, 1, 1, 1), (2, 5, NULL, 3), (3, 1, 2, 2), (4, 9, 9, 9)");
    const string expected = "c|2|p|1\nc|3|p|0\nc|4|p|0\nc|4|p|1";
    Assert.That(Query("PRAGMA foreign_key_check"), Is.EqualTo(expected));
    Assert.That(Query("PRAGMA foreign_key_check(c)"), Is.EqualTo(expected));
    Assert.That(Query("SELECT * FROM pragma_foreign_key_check('c') ORDER BY rowid, fkid"), Is.EqualTo(expected));
    Assert.That(Query("PRAGMA foreign_key_check(p)"), Is.EqualTo(""));
    Exec("DELETE FROM c WHERE id > 1");
    Assert.That(Query("PRAGMA foreign_key_check"), Is.EqualTo(""));
  }

  [Test]
  public void WriteConcurrency()
  {
    Assert.That(Query("PRAGMA write_concurrency"), Is.EqualTo("optimistic"));
    Exec("PRAGMA write_concurrency = serialized");
    Assert.That(Query("PRAGMA write_concurrency"), Is.EqualTo("serialized"));
    Exec("BEGIN IMMEDIATE");
    Exec("INSERT INTO p VALUES (2, 2, 2)");
    // Switching while a transaction holds the writer gate still releases it.
    Exec("PRAGMA write_concurrency = optimistic");
    Exec("COMMIT");
    Exec("PRAGMA write_concurrency = serialized");
    Exec("INSERT INTO p VALUES (3, 3, 3)");
    Exec("PRAGMA write_concurrency = optimistic");
    Assert.That(Query("SELECT count(*) FROM p"), Is.EqualTo("2"));
    Assert.That(() => Exec("PRAGMA write_concurrency = fast"), Throws.TypeOf<ZoneTreeSqlException>());
  }

  [Test]
  public void ReportsActualRowidWhenEveryAliasIsShadowed()
  {
    Exec("CREATE TABLE shadow(rowid TEXT, oid BLOB, _rowid_ INTEGER, k INTEGER REFERENCES p(id)); " +
         "INSERT INTO shadow VALUES('wrong',X'00',99,1); BEGIN; INSERT INTO shadow VALUES(NULL,NULL,NULL,2)");
    Assert.That(Query("PRAGMA foreign_key_check(shadow)"), Is.EqualTo("shadow|1|p|0\nshadow|2|p|0"));
    Exec("ROLLBACK");
    Assert.That(Query("PRAGMA foreign_key_check(shadow)"), Is.EqualTo("shadow|1|p|0"));
  }

  [Test]
  public void ParentLookupUsesIndexOrderCollationAndParentTypes()
  {
    Exec("CREATE TABLE parent(a INTEGER,b TEXT COLLATE NOCASE,UNIQUE(b,a)); " +
         "CREATE TABLE child(a TEXT,b TEXT,FOREIGN KEY(a,b) REFERENCES parent(a,b)); " +
         "INSERT INTO parent VALUES(1,'A'); INSERT INTO child VALUES('01','a'),('1x','a'),(NULL,'b')");
    Assert.That(Query("PRAGMA foreign_key_check(child)"), Is.EqualTo("child|2|parent|0"));
    Exec("PRAGMA foreign_keys=ON; INSERT INTO child VALUES('1','a')");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO child VALUES('1','c')"));
  }

  [Test]
  public void MissingParentAndWithoutRowidAreReported()
  {
    Exec("CREATE TABLE child(x TEXT PRIMARY KEY, k INTEGER REFERENCES missing(id)) WITHOUT ROWID; " +
         "INSERT INTO child VALUES('one',1),('two',NULL)");
    Assert.That(Query("PRAGMA foreign_key_check(child)"), Is.EqualTo("child|NULL|missing|0"));
  }
}
