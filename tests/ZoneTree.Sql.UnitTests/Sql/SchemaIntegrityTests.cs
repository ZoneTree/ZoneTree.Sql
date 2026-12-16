namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class SchemaIntegrityTests(string storage) : SqlTestBase(storage)
{
  [Test]
  public void AddedReferenceIsRegisteredAndEnforced()
  {
    Exec("""
        CREATE TABLE p(id INTEGER PRIMARY KEY); INSERT INTO p VALUES(1);
        CREATE TABLE c(id INTEGER PRIMARY KEY); INSERT INTO c VALUES(10);
        ALTER TABLE c ADD COLUMN pid INTEGER REFERENCES p(id) ON DELETE CASCADE;
        """);
    Assert.That(Query("PRAGMA foreign_key_list(c)"), Does.Contain("p|pid|id|NO ACTION|CASCADE"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO c VALUES(11,99)"));
    Exec("UPDATE c SET pid=1; DELETE FROM p");
    Assert.That(Query("SELECT * FROM c"), Is.Empty);
  }

  [Test]
  public void AddingReferenceCannotInvalidateExistingRows()
  {
    Exec("CREATE TABLE p(id INTEGER PRIMARY KEY); CREATE TABLE c(id INTEGER PRIMARY KEY); INSERT INTO c VALUES(1)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE c ADD COLUMN pid INTEGER DEFAULT 99 REFERENCES p(id)"));
    Assert.That(Query("SELECT * FROM c"), Is.EqualTo("1"));
  }
}
