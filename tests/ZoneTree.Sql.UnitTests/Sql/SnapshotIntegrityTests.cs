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

  const string Parent = "CREATE TABLE p(id INTEGER PRIMARY KEY); " +
      "CREATE TABLE c(pid INTEGER REFERENCES p(id)); INSERT INTO p VALUES(1); BEGIN ISOLATION LEVEL SNAPSHOT";

  [TestCase("INSERT INTO c VALUES(1)", "DELETE FROM p")]
  [TestCase("DELETE FROM p", "INSERT INTO c VALUES(1)")]
  [TestCase("DROP TABLE p", "INSERT INTO c VALUES(1)")]
  public void SnapshotCannotCommitAnOrphan(string first, string concurrent)
  {
    Exec(Parent);
    using var other = Database.OpenSession();
    Exec(first);
    other.Execute(concurrent);
    var ex = Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT"));
    Assert.That(ex.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Busy));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void UnrelatedParentRowDoesNotConflictWithRowidCheck()
  {
    Exec(Parent);
    using var other = Database.OpenSession();
    Exec("INSERT INTO c VALUES(1)");
    other.Execute("INSERT INTO p VALUES(2)");
    Exec("COMMIT");
    Assert.That(Query("SELECT * FROM c"), Is.EqualTo("1"));
  }

  [Test]
  public void SnapshotAlsoProtectsUniqueParentKeys()
  {
    Exec("CREATE TABLE p(x TEXT UNIQUE); CREATE TABLE c(x TEXT REFERENCES p(x)); " +
         "INSERT INTO p VALUES('x'); BEGIN ISOLATION LEVEL SNAPSHOT; INSERT INTO c VALUES('x')");
    using var other = Database.OpenSession();
    other.Execute("DELETE FROM p");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }
}
