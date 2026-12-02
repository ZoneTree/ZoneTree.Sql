namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>A partial unique index constrains only the rows its condition matches, as in SQLite.</summary>
public sealed class PartialUniqueIndexTests
{
  static ZoneTreeSqlSession Setup(ZoneTreeSqlDatabase db)
  {
    var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, email TEXT, active INTEGER)");
    s.Execute("CREATE UNIQUE INDEX t_ea ON t (email) WHERE active = 1");
    // Rows outside the condition share an email freely.
    s.Execute("INSERT INTO t VALUES (1, 'a', 0), (2, 'a', 0), (3, 'a', 1)");
    return s;
  }

  [Test]
  public void RowsOutsideTheConditionDoNotConflict()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = Setup(db);
    Assert.That(() => s.Execute("INSERT INTO t VALUES (4, 'a', 1)"),
        Throws.InstanceOf<ZoneTreeSqlException>().With.Message.EqualTo("UNIQUE constraint failed: t.email"));
    // REPLACE of a row outside the condition replaces nothing.
    s.Execute("INSERT OR REPLACE INTO t VALUES (5, 'a', 0)");
    s.Execute("UPDATE t SET email = 'b' WHERE id = 2");
    Assert.That(s.ExecuteScalar("SELECT group_concat(id || email || active, ',') FROM (SELECT * FROM t ORDER BY id)"), Is.EqualTo("1a0,2b0,3a1,5a0"));
  }

  [Test]
  public void ARowThatEntersTheConditionIsChecked()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = Setup(db);
    // Only active changes, but the row enters the index.
    Assert.That(() => s.Execute("UPDATE t SET active = 1 WHERE id = 1"),
        Throws.InstanceOf<ZoneTreeSqlException>().With.Message.EqualTo("UNIQUE constraint failed: t.email"));
    // It may enter once the other row leaves.
    s.Execute("UPDATE t SET active = 0 WHERE id = 3");
    s.Execute("UPDATE t SET active = 1 WHERE id = 1");
    Assert.That(s.ExecuteScalar("SELECT id FROM t WHERE email = 'a' AND active = 1"), Is.EqualTo(1L));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }
}
