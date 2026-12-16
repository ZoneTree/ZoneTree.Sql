namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class ReplacementCascadeTests(string storage) : SqlTestBase(storage)
{

  const string Setup = "CREATE TABLE p(id INTEGER PRIMARY KEY, k TEXT UNIQUE); " +
      "CREATE TABLE c(pid INTEGER REFERENCES p(id) ON DELETE CASCADE); " +
      "INSERT INTO p VALUES(1,'a'); INSERT INTO c VALUES(1); ";

  [TestCase("INSERT INTO p VALUES(3,'a')", "REPLACE INTO p VALUES(2,'a')")]
  [TestCase("INSERT INTO p VALUES(2,'z')", "REPLACE INTO p VALUES(2,'a')")]
  [TestCase("INSERT INTO p VALUES(1,'z')", "REPLACE INTO p VALUES(1,'a')")]
  public void CascadeCannotReclaimACheckedKey(string trigger, string replace)
  {
    Exec(Setup + $"CREATE TRIGGER d AFTER DELETE ON c BEGIN {trigger}; END; BEGIN");
    Assert.Throws<ZoneTreeSqlException>(() => Exec(replace));
    Exec("COMMIT");
    Assert.That(Query("SELECT * FROM p"), Is.EqualTo("1|a"));
    Assert.That(Query("SELECT * FROM c"), Is.EqualTo("1"));
    Assert.That(Query("SELECT id FROM p WHERE k='z'"), Is.Empty);
  }

  [Test]
  public void CascadeCanStillInsertADifferentRow()
  {
    Exec(Setup + "CREATE TRIGGER d AFTER DELETE ON c BEGIN INSERT INTO p VALUES(1,'b'); END; " +
         "REPLACE INTO p VALUES(2,'a')");
    Assert.That(Query("SELECT * FROM p ORDER BY id"), Is.EqualTo("1|b\n2|a"));
  }
}
