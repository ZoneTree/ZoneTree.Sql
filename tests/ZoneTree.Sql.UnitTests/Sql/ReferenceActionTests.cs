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
}
