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
  public void NumericPredicatesUseWhereTruthDuringIndexBuildAndWrites()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t(k INTEGER, active INTEGER); INSERT INTO t VALUES(1,2),(1,0),(1,NULL)");
    s.Execute("CREATE UNIQUE INDEX ix ON t(k) WHERE active");
    var error = Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO t VALUES(1,-1)"));
    Assert.That(error.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.Unique));
    s.Execute("UPDATE t SET active=0 WHERE active; INSERT INTO t VALUES(1,-1)");
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t WHERE active"), Is.EqualTo(1L));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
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

  [TestCase("")]
  [TestCase("TEMP")]
  public void ChangingAPredicateFunctionRequiresRebuildingTheIndex(string schema)
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    const string create = "CREATE UNIQUE INDEX ix ON t(v) WHERE active(v)>0";
    db.CreateFunction("active", 1, Types.SqlType.Integer, _ => Types.SqlValue.Integer(0));
    s.Execute($"CREATE {schema} TABLE t(v INTEGER); {create}; INSERT INTO t VALUES(1)");
    db.CreateFunction("unrelated", 1, Types.SqlType.Integer, _ => Types.SqlValue.Integer(1));
    s.Execute("INSERT INTO t VALUES(2)");
    db.CreateFunction("ACTIVE", 1, Types.SqlType.Integer, _ => Types.SqlValue.Integer(1));
    Assert.That(() => s.Execute("INSERT INTO t VALUES(2)"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("ix"));
    s.Execute("CREATE TABLE unrelated(a INTEGER)");
    Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO t VALUES(1)"));
    s.Execute($"DROP INDEX ix; {create}");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO t VALUES(1)")).Constraint,
        Is.EqualTo(ZoneTreeSqlConstraint.Unique));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void ReopenedPartialIndexRequiresADeterministicFunction()
  {
    var path = Path.Combine(Path.GetTempPath(), $"partial-{Guid.NewGuid():N}.ztdb");
    var options = new ZoneTreeSqlOptions { DataDirectory = path, SingleFile = true };
    try
    {
      using (var db = ZoneTreeSqlDatabase.Open(options))
      using (var s = db.OpenSession())
      {
        db.CreateFunction("active", 1, Types.SqlType.Integer, a => a[0]);
        s.Execute("CREATE TABLE t(v INTEGER); CREATE UNIQUE INDEX ix ON t(v) WHERE active(v)>0; INSERT INTO t VALUES(1)");
      }
      using (var db = ZoneTreeSqlDatabase.Open(options))
      using (var s = db.OpenSession())
      {
        db.CreateFunction("active", 1, Types.SqlType.Integer, a => a[0], deterministic: false);
        Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO t VALUES(2)"));
        db.CreateFunction("active", 1, Types.SqlType.Integer, a => a[0]);
        s.Execute("INSERT INTO t VALUES(2)");
        Assert.That(Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO t VALUES(1)")).Constraint,
            Is.EqualTo(ZoneTreeSqlConstraint.Unique));
      }
    }
    finally
    {
      File.Delete(path);
    }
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
