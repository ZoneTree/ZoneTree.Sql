namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class ReferenceActionTests(string storage) : SqlTestBase(storage)
{
  [TestCase("BINARY", "NOCASE", "A")]
  [TestCase("NOCASE", "BINARY", "")]
  public void CascadeUsesParentComparison(string parent, string child, string expected)
  {
    Exec($"CREATE TABLE p(k TEXT COLLATE {parent} UNIQUE); CREATE TABLE c(k TEXT COLLATE {child} REFERENCES p(k) ON DELETE CASCADE)");
    Exec("INSERT INTO p VALUES('a')");
    if (parent == "BINARY")
      Exec("INSERT INTO p VALUES('A')");
    Exec("INSERT INTO c VALUES('A'); DELETE FROM p WHERE k='a'");
    Assert.That(Query("SELECT k FROM c"), Is.EqualTo(expected));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void DeferredParentUsesItsOwnComparison()
  {
    Exec("""
        CREATE TABLE p(k TEXT COLLATE NOCASE UNIQUE);
        CREATE TABLE c(k TEXT REFERENCES p(k) DEFERRABLE INITIALLY DEFERRED);
        INSERT INTO p VALUES('a'); INSERT INTO c VALUES('A');
        BEGIN; DELETE FROM p;
        """);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT"));
    Exec("ROLLBACK");
  }

  [TestCase("STORED")]
  [TestCase("VIRTUAL")]
  public void DerivedChildKeyIsCheckedOnUpdate(string mode)
  {
    Exec($"""
        CREATE TABLE p(id INTEGER PRIMARY KEY); INSERT INTO p VALUES(1);
        CREATE TABLE c(k INTEGER,pid INTEGER GENERATED ALWAYS AS (k+1) {mode} REFERENCES p(id));
        INSERT INTO c(k) VALUES(0);
        """);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE c SET k=9"));
    Assert.That(Query("SELECT k,pid FROM c"), Is.EqualTo("0|1"));
  }
}
