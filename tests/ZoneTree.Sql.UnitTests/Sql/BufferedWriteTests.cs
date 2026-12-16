namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class BufferedWriteTests(string storage) : SqlTestBase(storage)
{
  const string Seed = "CREATE TABLE t(id INTEGER PRIMARY KEY, k INTEGER UNIQUE); INSERT INTO t VALUES(1,10),(2,20);";

  [Test]
  public void ReplaceDoesNotResurrectAQueuedRow()
  {
    Exec(Seed);
    Assert.That(Exec("UPDATE OR REPLACE t SET k=k+10"), Is.EqualTo(1));
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo("1|20"));
    Assert.That(Query("SELECT id FROM t WHERE k=20"), Is.EqualTo("1"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(3,20)"));
  }

  [TestCase("DELETE FROM t WHERE id=2", "1|11")]
  [TestCase("UPDATE t SET k=30 WHERE id=2", "1|11\n2|31")]
  public void UpdateRefreshesTargetsChangedByATrigger(string change, string expected)
  {
    Exec(Seed + $"CREATE TRIGGER u AFTER UPDATE ON t WHEN NEW.id=1 BEGIN {change}; END;");
    Exec("UPDATE t SET k=k+1");
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo(expected));
    Assert.That(Query("SELECT id FROM t WHERE k=30"), Is.Empty);
  }

  [Test]
  public void DeleteRemovesTheCurrentIndexEntry()
  {
    Exec(Seed + "CREATE TRIGGER d AFTER DELETE ON t WHEN OLD.id=1 BEGIN UPDATE t SET k=30 WHERE id=2; END;");
    Exec("DELETE FROM t");
    Assert.That(Query("SELECT id FROM t WHERE k=30"), Is.Empty);
  }

  [Test]
  public void CascadeDeletesEachRowOnce()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,pid INTEGER REFERENCES t(id) ON DELETE CASCADE);
        INSERT INTO t VALUES(1,NULL),(2,1);
        CREATE TABLE log(x INTEGER);
        CREATE TRIGGER d AFTER DELETE ON t BEGIN INSERT INTO log VALUES(OLD.id); END;
        """);
    Exec("DELETE FROM t");
    Assert.That(Query("SELECT x FROM log ORDER BY rowid"), Is.EqualTo("2\n1"));
  }

  [Test]
  public void BeforeDeleteChangeCannotBypassReferences()
  {
    Exec(Seed + """
        CREATE TABLE c(pid INTEGER REFERENCES t(id) ON DELETE RESTRICT);
        INSERT INTO c VALUES(1);
        CREATE TRIGGER d BEFORE DELETE ON t BEGIN UPDATE t SET k=k+1 WHERE id=OLD.id; END;
        """);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("DELETE FROM t WHERE id=1"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void RefreshingAnUnindexedValuePreservesLaterNullsInTheBatch()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, k INTEGER);
        INSERT INTO t VALUES(1,10),(2,20),(3,NULL),(4,40);
        CREATE TRIGGER u AFTER UPDATE ON t WHEN NEW.id=1
        BEGIN UPDATE t SET k=30 WHERE id=2; END;
        """);
    Exec("UPDATE t SET k=k+1");
    Assert.That(Query("SELECT id,k FROM t ORDER BY id"), Is.EqualTo("1|11\n2|31\n3|NULL\n4|41"));
  }
}
