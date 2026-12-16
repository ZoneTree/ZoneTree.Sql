namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class SnapshotIntegrityTests(string storage) : SqlTestBase(storage)
{

  [TestCase("CREATE UNIQUE INDEX ux ON t(k)", true)]
  [TestCase("CREATE UNIQUE INDEX ux ON t(k)", false)]
  [TestCase("ALTER TABLE t ADD COLUMN v INTEGER AS(k+1) STORED NOT NULL", true)]
  [TestCase("ALTER TABLE t ADD COLUMN v INTEGER AS(k+1) STORED NOT NULL", false)]
  [TestCase("ALTER TABLE t ADD COLUMN a INTEGER DEFAULT 0 CHECK(k<15)", false)]
  [TestCase("ALTER TABLE t ADD COLUMN a INTEGER NOT NULL", false)]
  public void SnapshotCannotPublishSchemaThatMissedARow(string ddl, bool insertFirst)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, k INTEGER); BEGIN ISOLATION LEVEL SNAPSHOT");
    Assert.That(Query("SELECT * FROM t"), Is.Empty);
    using var other = Database.OpenSession();
    if (insertFirst)
      other.Execute("INSERT INTO t VALUES(2,20)");
    Exec(ddl);
    if (!insertFirst)
      other.Execute("INSERT INTO t VALUES(2,20)");
    var ex = Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT"));
    Assert.That(ex.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Busy));
    Assert.That(Query("SELECT * FROM t WHERE k=20"), Is.EqualTo("2|20"));
    Assert.That(Query("PRAGMA index_list(t)"), Is.Empty);
  }
}
