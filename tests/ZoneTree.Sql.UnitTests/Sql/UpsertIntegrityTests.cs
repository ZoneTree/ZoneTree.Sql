namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class UpsertIntegrityTests(string storage) : SqlTestBase(storage)
{
  [TestCase("CASCADE")]
  [TestCase("RESTRICT")]
  public void UpsertEnforcesBothSidesOfAReference(string action)
  {
    Exec($"""
        CREATE TABLE p(id INTEGER PRIMARY KEY);
        CREATE TABLE c(id INTEGER PRIMARY KEY,pid INTEGER REFERENCES p(id) ON UPDATE {action});
        INSERT INTO p VALUES(1); INSERT INTO c VALUES(10,1);
        """);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO c VALUES(10,99) ON CONFLICT(id) DO UPDATE SET pid=excluded.pid"));
    const string move = "INSERT INTO p VALUES(1) ON CONFLICT(id) DO UPDATE SET id=2";
    if (action == "CASCADE")
    {
      Exec(move);
      Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("2"));
    }
    else
      Assert.Throws<ZoneTreeSqlException>(() => Exec(move));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void UpsertRunsUpdateTriggersAndComputesCheckedGeneratedValues()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER,y INTEGER AS (x*2) STORED CHECK(y<10));
        INSERT INTO t(id,x) VALUES(1,2);
        CREATE TABLE audit(op TEXT);
        CREATE TRIGGER bi BEFORE INSERT ON t BEGIN INSERT INTO audit VALUES('bi'); END;
        CREATE TRIGGER bu BEFORE UPDATE ON t BEGIN INSERT INTO audit VALUES('bu'); END;
        CREATE TRIGGER au AFTER UPDATE ON t BEGIN INSERT INTO audit VALUES('au'); END;
        """);
    const string sql = "INSERT INTO t(id,x) VALUES(1,2) ON CONFLICT(id) DO UPDATE SET x=";
    Assert.Throws<ZoneTreeSqlException>(() => Exec(sql + "6"));
    Assert.That(Query(sql + "3 RETURNING x,y"), Is.EqualTo("3|6"));
    Assert.That(Query("SELECT op FROM audit ORDER BY rowid"), Is.EqualTo("bi\nbu\nau"));
  }
}
