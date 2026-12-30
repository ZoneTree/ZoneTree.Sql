using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class SerializabilityRegressionTests
{
  // The competing session commits after input evaluation and before the
  // first write. The function only controls the order of the two operations.
  [TestCase("UPDATE counter SET n=interleave_once(n)+1 WHERE id=1")]
  [TestCase("UPDATE counter SET n=interleave_once((SELECT n FROM counter WHERE id=1))+1 WHERE id=1")]
  [TestCase("UPDATE counter SET n=interleave_once(CASE WHEN EXISTS(SELECT 1 FROM counter WHERE n=10) THEN 10 ELSE 110 END)+1 WHERE id=1")]
  [TestCase("UPDATE counter SET n=interleave_once(CASE WHEN 10 IN (SELECT n FROM counter) THEN 10 ELSE 110 END)+1 WHERE id=1")]
  [TestCase("WITH q AS MATERIALIZED (SELECT n AS prior_n FROM counter WHERE id=1) " +
            "UPDATE counter SET n=interleave_once(q.prior_n)+1 FROM q WHERE id=1")]
  public void RetryReadsTheNewSnapshot(string sql)
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    a.Execute("CREATE TABLE counter(id INTEGER PRIMARY KEY, n INTEGER NOT NULL); INSERT INTO counter VALUES(1,10)");
    var seen = new List<long>();
    long otherChanges = 0;
    db.CreateFunction("interleave_once", 1, SqlType.Integer, args =>
    {
      var input = args[0];
      seen.Add(input.Int64);
      if (seen.Count == 1)
        otherChanges = b.Execute("UPDATE counter SET n=n+100 WHERE id=1");
      return input;
    }, deterministic: false);

    var changes = a.Execute(sql);
    using var observer = db.OpenSession();
    Assert.That(otherChanges, Is.EqualTo(1));
    Assert.That(changes, Is.EqualTo(1));
    Assert.That(seen, Has.Count.GreaterThanOrEqualTo(2));
    Assert.That(seen[0], Is.EqualTo(10));
    Assert.That(observer.ExecuteScalar("SELECT n FROM counter WHERE id=1"), Is.EqualTo(111),
        $"Both writes succeeded. Inputs [{string.Join(", ", seen)}]");
    Assert.That(seen[^1], Is.EqualTo(110));
  }

  [Test]
  public void DiscardedAttemptsDoNotConsumeTheNextAttemptsMemoryBudget()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    // Changing an indexed column buffers both row images. The limit fits
    // one attempt with room to spare, but not two accumulated reservations.
    a.Execute("""
        CREATE TABLE counter(id INTEGER PRIMARY KEY, n INTEGER UNIQUE, payload BLOB);
        INSERT INTO counter VALUES(1,10,zeroblob(8192));
        """);
    var calls = 0;
    db.CreateFunction("interleave_once", 1, SqlType.Integer, args =>
    {
      if (++calls == 1)
        b.Execute("UPDATE counter SET n=n+100 WHERE id=1");
      return args[0];
    }, deterministic: false);
    a.QueryMemoryLimit = 24 * 1024;
    Assert.That(a.Execute("UPDATE counter SET n=interleave_once(n)+1"), Is.EqualTo(1));
    Assert.That(calls, Is.GreaterThanOrEqualTo(2));
    Assert.That(b.ExecuteScalar("SELECT n FROM counter"), Is.EqualTo(111));
    a.QueryMemoryLimit = 4096;
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => a.Execute("UPDATE counter SET n=n+1")).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Assert.That(b.ExecuteScalar("SELECT n FROM counter"), Is.EqualTo(111));
  }

  [TestCase("paid=0")]
  [TestCase("id IN (SELECT id FROM reservations WHERE paid=0)")]
  [TestCase("EXISTS(SELECT 1 FROM reservations WHERE id=1 AND paid=0)")]
  public void RetryCannotDeleteANowPaidReservation(string predicate)
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    var calls = 0;
    long paid = 0;
    db.CreateFunction("confirm_payment", 1, SqlType.Integer, args =>
    {
      if (++calls == 1)
        paid = b.Execute("UPDATE reservations SET paid=1 WHERE id=1");
      return args[0];
    }, deterministic: false);
    a.Execute("""
        CREATE TABLE reservations(id INTEGER PRIMARY KEY, paid INTEGER NOT NULL);
        INSERT INTO reservations VALUES(1,0);
        CREATE TRIGGER before_cancel BEFORE DELETE ON reservations BEGIN
          SELECT confirm_payment(OLD.id);
        END;
        """);
    var deleted = a.Execute($"DELETE FROM reservations WHERE id=1 AND {predicate}");
    using var observer = db.OpenSession();
    Assert.That(paid, Is.EqualTo(1));
    Assert.That(observer.ExecuteScalar("SELECT paid FROM reservations WHERE id=1"), Is.EqualTo(1));
    Assert.That(deleted, Is.Zero);
  }

  [TestCase("BEGIN", false)]
  [TestCase("BEGIN", true)]
  [TestCase("BEGIN ISOLATION LEVEL SNAPSHOT", false)]
  [TestCase("BEGIN ISOLATION LEVEL SNAPSHOT", true)]
  public void ParentDeleteCannotOrphanAnUncommittedChild(string begin, bool rebuild)
  {
    // Keep retired entries around so cleanup cannot cause an incidental conflict.
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, PurgeDroppedStorage = false });
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    a.Execute("""
        CREATE TABLE p(id INTEGER PRIMARY KEY, k TEXT);
        CREATE UNIQUE INDEX uk ON p(k);
        CREATE TABLE c(k TEXT REFERENCES p(k));
        INSERT INTO p VALUES(1,'x');
        """);
    // Reuse the same parent lookup across transactions.
    using var insert = a.Prepare("INSERT INTO c VALUES('x')");
    a.Execute("BEGIN");
    insert.Execute();
    a.Execute("ROLLBACK");
    insert.Reset();
    a.Execute(begin);
    insert.Execute();
    if (rebuild)
      b.Execute("REINDEX uk");
    Assert.That(b.Execute("DELETE FROM p WHERE id=1"), Is.EqualTo(1));
    AssertConflict(db, a);
    using var observer = db.OpenSession();
    Assert.That(observer.ExecuteScalar("SELECT count(*) FROM c"), Is.Zero);
  }

  [TestCase("BEGIN")]
  [TestCase("BEGIN ISOLATION LEVEL SNAPSHOT")]
  public void ChildInsertThroughRebuiltIndexConflictsWithPendingParentDelete(string begin)
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, PurgeDroppedStorage = false });
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    a.Execute("""
        CREATE TABLE p(id INTEGER PRIMARY KEY);
        CREATE TABLE c(pid INTEGER REFERENCES p(id));
        CREATE INDEX ix ON c(pid);
        INSERT INTO p VALUES(1);
        """);
    a.Execute(begin);
    Assert.That(a.Execute("DELETE FROM p WHERE id=1"), Is.EqualTo(1));
    b.Execute("REINDEX ix; INSERT INTO c VALUES(1)");
    AssertConflict(db, a);
    using var observer = db.OpenSession();
    Assert.That(observer.ExecuteScalar("SELECT id FROM p"), Is.EqualTo(1));
  }

  [TestCase(true)]
  [TestCase(false)]
  public void OwnOrUnrelatedRebuildDoesNotInvalidateAParentLookup(bool own)
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    a.Execute("""
        CREATE TABLE p(k INTEGER);
        CREATE UNIQUE INDEX uk ON p(k);
        CREATE TABLE c(k INTEGER REFERENCES p(k));
        CREATE TABLE unrelated(k INTEGER);
        CREATE INDEX ix ON unrelated(k);
        INSERT INTO p VALUES(1);
        BEGIN;
        INSERT INTO c VALUES(1);
        """);
    if (own)
      a.Execute("REINDEX uk");
    else
      b.Execute("REINDEX ix");
    a.Execute("COMMIT");
    Assert.That(b.ExecuteScalar("SELECT count(*) FROM c JOIN p ON c.k=p.k"), Is.EqualTo(1));
  }

  // Neither session would disable its own service if it saw the other
  // already disabled. Only the secondary index supplies A's first read.
  [TestCase("CREATE INDEX ix ON service(active)", "SELECT count(*) FROM service WHERE active=1", false)]
  [TestCase("CREATE INDEX ix ON service(active)", "SELECT count(*) FROM service WHERE active=1", true)]
  [TestCase("CREATE UNIQUE INDEX ix ON service(active)", "SELECT 1 WHERE NOT EXISTS(SELECT 1 FROM service WHERE active=0)", true)]
  public void AWriteCannotRelyOnARetiredIndex(string index, string check, bool rebuild)
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, PurgeDroppedStorage = false });
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    a.Execute($"""
        CREATE TABLE service(active INTEGER NOT NULL);
        {index};
        CREATE TABLE backup(active INTEGER);
        INSERT INTO service VALUES(1);
        INSERT INTO backup VALUES(1);
        BEGIN;
        """);
    Assert.That(a.ExecuteScalar(check), Is.EqualTo(1));
    if (rebuild)
      b.Execute("REINDEX ix");
    Assert.That(b.Execute("UPDATE service SET active=0 WHERE EXISTS (SELECT 1 FROM backup WHERE active=1)"), Is.EqualTo(1));
    Assert.That(a.Execute("UPDATE backup SET active=0"), Is.EqualTo(1));
    var error = Assert.Throws<ZoneTreeSqlException>(() => a.Execute("COMMIT"));
    Assert.That(error.Code, Is.AnyOf(ZoneTreeSqlErrorCode.Busy, ZoneTreeSqlErrorCode.Schema));
    Assert.That(b.ExecuteScalar("SELECT active FROM backup"), Is.EqualTo(1));
  }

  [TestCase("BEGIN", true, true)]
  [TestCase("BEGIN", false, true)]
  [TestCase("BEGIN ISOLATION LEVEL SNAPSHOT", true, false)]
  [TestCase("BEGIN", true, true, "SELECT * FROM pragma_foreign_key_check('child')")]
  [TestCase("BEGIN", false, true, "SELECT * FROM pragma_foreign_key_check")]
  [TestCase("BEGIN ISOLATION LEVEL SNAPSHOT", true, false, "SELECT * FROM pragma_foreign_key_check()")]
  public void ForeignKeyCheckTracksTheRelationsItReads(string begin, bool replaceParentIndex, bool conflict,
      string check = "PRAGMA foreign_key_check(child)")
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, PurgeDroppedStorage = false });
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    a.Execute("""
        CREATE TABLE parent(k INTEGER);
        CREATE UNIQUE INDEX uk ON parent(k);
        CREATE TABLE child(k INTEGER REFERENCES parent(k));
        CREATE TABLE audit(broken INTEGER);
        INSERT INTO audit VALUES(0);
        PRAGMA foreign_keys=OFF;
        INSERT INTO child VALUES(1);
        PRAGMA foreign_keys=ON;
        """);
    a.Execute(begin);
    Assert.That(a.ExecuteScalar(check), Is.EqualTo("child"));
    b.Execute("BEGIN");
    Assert.That(b.ExecuteScalar("SELECT broken FROM audit"), Is.EqualTo(0));
    if (replaceParentIndex)
      b.Execute("REINDEX uk; INSERT INTO parent VALUES(1)");
    else
      b.Execute("DROP TABLE child; CREATE TABLE child(k INTEGER REFERENCES parent(k))");
    b.Execute("COMMIT");
    Assert.That(b.ExecuteScalar(check), Is.Null);
    a.Execute("UPDATE audit SET broken=1");
    if (conflict)
      Assert.That(Assert.Throws<ZoneTreeSqlException>(() => a.Execute("COMMIT")).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Schema));
    else
      a.Execute("COMMIT");
    Assert.That(b.ExecuteScalar("SELECT broken FROM audit"), Is.EqualTo(conflict ? 0 : 1));
  }

  [TestCase("SELECT active FROM service")]
  [TestCase("SELECT active FROM service WHERE id=1")]
  public void AWriteCannotRelyOnARetiredTable(string check)
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, PurgeDroppedStorage = false });
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    a.Execute("""
        CREATE TABLE service(id INTEGER PRIMARY KEY, active INTEGER);
        CREATE TABLE backup(active INTEGER);
        INSERT INTO service VALUES(1,1);
        INSERT INTO backup VALUES(1);
        BEGIN;
        """);
    Assert.That(a.ExecuteScalar(check), Is.EqualTo(1));
    b.Execute("""
        BEGIN;
        DROP TABLE service;
        CREATE TABLE service(id INTEGER PRIMARY KEY, active INTEGER);
        INSERT INTO service SELECT 1,1-active FROM backup;
        COMMIT;
        """);
    Assert.That(a.Execute("UPDATE backup SET active=0"), Is.EqualTo(1));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => a.Execute("COMMIT")).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Schema));
    Assert.That(b.ExecuteScalar("SELECT active FROM backup"), Is.EqualTo(1));
  }

  [TestCase("BEGIN", true)]
  [TestCase("BEGIN ISOLATION LEVEL SNAPSHOT", false)]
  public void OnlySerializableWritesDependOnOrdinaryIndexJoinReads(string begin, bool conflict)
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, PurgeDroppedStorage = false });
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    a.Execute("""
        CREATE TABLE service(k INTEGER);
        INSERT INTO service SELECT value FROM generate_series(1,1000);
        CREATE INDEX ix ON service(k);
        CREATE TABLE backup(k INTEGER);
        INSERT INTO backup VALUES(1);
        ANALYZE;
        """);
    const string sql = "SELECT count(*) FROM backup JOIN service USING(k)";
    using (var plan = a.Prepare("EXPLAIN QUERY PLAN " + sql))
    {
      var indexJoin = false;
      while (plan.Step())
        indexJoin |= plan.GetValue(3).ToString().Contains("INDEX JOIN service");
      Assert.That(indexJoin, Is.True);
    }
    a.Execute(begin);
    Assert.That(a.ExecuteScalar(sql), Is.EqualTo(1));
    b.Execute("REINDEX ix; DELETE FROM service WHERE k IN (SELECT k FROM backup)");
    a.Execute("DELETE FROM backup WHERE k=1");
    if (conflict)
      Assert.That(Assert.Throws<ZoneTreeSqlException>(() => a.Execute("COMMIT")).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Schema));
    else
      a.Execute("COMMIT");
    Assert.That(b.ExecuteScalar("SELECT count(*) FROM backup"), Is.EqualTo(conflict ? 1 : 0));
  }

  static void AssertConflict(ZoneTreeSqlDatabase db, ZoneTreeSqlSession writer)
  {
    ZoneTreeSqlException error = null;
    try
    {
      writer.Execute("COMMIT");
    }
    catch (ZoneTreeSqlException e)
    {
      error = e;
    }
    using var observer = db.OpenSession();
    Assert.That(observer.ExecuteScalar("PRAGMA foreign_key_check"), Is.Null);
    Assert.That(error?.Code, Is.AnyOf(ZoneTreeSqlErrorCode.Busy, ZoneTreeSqlErrorCode.Schema));
  }
}
