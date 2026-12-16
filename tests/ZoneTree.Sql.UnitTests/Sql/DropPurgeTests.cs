using ZoneTree.Sql.Storage;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>DROP TABLE and DROP INDEX leave their keys to the background purger.</summary>
public sealed class DropPurgeTests
{
  static long Keys(ZoneTreeSqlDatabase db, int storageId)
  {
    var b = new KeyBuilder();
    b.WriteInt64(storageId);
    var lower = b.ToKey();
    b.AppendPrefixEnd();
    var upper = b.ToKey();
    using var tx = new global::ZoneTree.Sql.Transactions.Transaction(db.Store, readOnly: true, snapshotIsolation: false, recordUndo: false);
    using var it = tx.CreateIterator(false, 0, false);
    it.Seek(in lower);
    long n = 0;
    while (it.Next() && StoreKey.Compare(it.CurrentKey, in upper) < 0)
      ++n;
    return n;
  }

  [Test]
  public void PurgesAfterTheDropCommits()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    s.Execute("CREATE INDEX t_v ON t (v)");
    s.Execute("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 25000)");
    var table = db.Catalog.Tables["t"].StorageId;
    var index = db.Catalog.Indexes["t_v"].StorageId;
    // A rolled-back drop leaves everything.
    s.Execute("BEGIN");
    s.Execute("DROP TABLE t");
    s.Execute("ROLLBACK");
    db.Purger.Wait();
    Assert.That(Keys(db, table), Is.EqualTo(25000));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t WHERE v = 'v7'"), Is.EqualTo(1L));
    s.Execute("DROP INDEX t_v");
    db.Purger.Wait();
    Assert.That(Keys(db, index), Is.EqualTo(0));
    Assert.That(Keys(db, table), Is.EqualTo(25000));
    s.Execute("DROP TABLE t");
    db.Purger.Wait();
    Assert.That(Keys(db, table), Is.EqualTo(0));
    // A new table of the same name starts empty, with its own storage.
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    Assert.That(db.Catalog.Tables["t"].StorageId, Is.Not.EqualTo(table));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(0L));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void ResumesAfterARestartAndStaysOutOfVacuumInto()
  {
    var root = Path.Combine(Path.GetTempPath(), "ztsql-purge-" + Guid.NewGuid().ToString("N"));
    try
    {
      int table;
      using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = Path.Combine(root, "db"), PurgeDroppedStorage = false }))
      using (var s = db.OpenSession())
      {
        s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
        s.Execute("CREATE TABLE keep (id INTEGER PRIMARY KEY)");
        // The large insert sends the subsequent DROP records through the
        // background writer in the same transaction.
        s.Execute("BEGIN");
        s.Execute("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 30000)");
        s.Execute("INSERT INTO keep VALUES (1)");
        table = db.Catalog.Tables["t"].StorageId;
        s.Execute("DROP TABLE t");
        s.Execute("COMMIT");
        Assert.That(Keys(db, table), Is.EqualTo(30000), "not purged yet");
        s.Execute("VACUUM INTO ?", Path.Combine(root, "copy"));
      }
      using (var copy = ZoneTreeSqlDatabase.Open(Path.Combine(root, "copy")))
      {
        Assert.That(Keys(copy, table), Is.EqualTo(0));
        using var s = copy.OpenSession();
        Assert.That(s.ExecuteScalar("SELECT count(*) FROM keep"), Is.EqualTo(1L));
      }
      using (var db = ZoneTreeSqlDatabase.Open(Path.Combine(root, "db")))
      {
        db.Purger.Wait();
        Assert.That(Keys(db, table), Is.EqualTo(0));
        using var s = db.OpenSession();
        Assert.That(s.ExecuteScalar("SELECT count(*) FROM keep"), Is.EqualTo(1L));
      }
    }
    finally
    {
      if (Directory.Exists(root))
        Directory.Delete(root, true);
    }
  }
}
