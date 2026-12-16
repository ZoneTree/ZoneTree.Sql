namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class MixedForeignKeyTests(string storage) : SqlTestBase(storage)
{

  const string Setup = "CREATE TABLE p(id INTEGER PRIMARY KEY); INSERT INTO p VALUES(1); " +
      "CREATE TABLE c(pid TEXT REFERENCES p(id) ";

  [TestCase("CASCADE", "")]
  [TestCase("SET NULL", "NULL")]
  public void ChildActionsUseParentConversion(string action, string expected)
  {
    Exec(Setup + $"ON DELETE {action}); INSERT INTO c VALUES('01'); DELETE FROM p");
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo(expected));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [TestCase("RESTRICT")]
  [TestCase("NO ACTION")]
  public void CannotDeleteParentOfEquivalentTextKey(string action)
  {
    Exec(Setup + $"ON DELETE {action}); INSERT INTO c VALUES('01')");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("DELETE FROM p"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void DeferredParentDeleteFindsNoncanonicalChildValue()
  {
    Exec(Setup + "DEFERRABLE INITIALLY DEFERRED); INSERT INTO c VALUES('01'); BEGIN; DELETE FROM p");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT"));
    Exec("ROLLBACK");
  }

  [Test]
  public void InvalidTextDoesNotMatchByLossyCast()
  {
    Exec(Setup + "ON DELETE CASCADE); PRAGMA foreign_keys=OFF; INSERT INTO c VALUES('01'),('1x'); " +
         "PRAGMA foreign_keys=ON; DELETE FROM p");
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("1x"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.EqualTo("c|2|p|0"));
  }

  [Test]
  public void UpdateCascadeUsesParentValueThenConvertsToChildType()
  {
    Exec(Setup + "ON UPDATE CASCADE); INSERT INTO c VALUES('01'); UPDATE p SET id=2");
    Assert.That(Query("SELECT pid FROM c"), Is.EqualTo("2"));
  }
}
