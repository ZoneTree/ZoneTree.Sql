using ZoneTree.Sql.Storage;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>DELETE without a WHERE swaps the table's storage, as SQLite's truncate optimization.</summary>
public sealed class TruncateTests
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

  static void Fill(ZoneTreeSqlSession s, int rows)
  {
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT NOT NULL, w INTEGER)");
    s.Execute("CREATE INDEX t_v ON t (v)");
    s.Execute("CREATE UNIQUE INDEX t_w ON t (w)");
    s.Execute($"INSERT INTO t SELECT value, 'v' || value, value * 2 FROM generate_series(1, {rows})");
  }

  /// <summary>In memory; parallel forces the count of deleted rows, and queries, into partitions.</summary>
  static ZoneTreeSqlDatabase Open(bool parallel) => parallel
      ? ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, MaxDegreeOfParallelism = 4, ForceParallelPartitions = 7 })
      : ZoneTreeSqlDatabase.OpenInMemory();

  static int[] Storage(ZoneTreeSqlDatabase db, string table)
  {
    var t = db.Catalog.Tables[table];
    return [t.StorageId, .. t.Indexes.Select(i => i.StorageId)];
  }

  [TestCase(false)]
  [TestCase(true)]
  public void SwapsTheStorageAndCountsTheRows(bool parallel)
  {
    using var db = Open(parallel);
    using var s = db.OpenSession();
    Fill(s, 5000);
    var old = Storage(db, "t");
    using var lookup = s.Prepare("SELECT count(*) FROM t WHERE v = 'v7'");
    Assert.That(lookup.Step() && lookup.GetInt64(0) == 1, Is.True);
    lookup.Reset();
    Assert.That(s.Execute("DELETE FROM t"), Is.EqualTo(5000));
    Assert.That(s.ExecuteScalar("SELECT changes()"), Is.EqualTo(5000L));
    Assert.That(Storage(db, "t").Intersect(old), Is.Empty);
    db.Purger.Wait();
    foreach (var id in old)
      Assert.That(Keys(db, id), Is.EqualTo(0));
    // A statement prepared before plans again against the new storage.
    Assert.That(lookup.Step() && lookup.GetInt64(0) == 0, Is.True);
    lookup.Reset();
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(0L));
    // Rowids start again at 1, as in SQLite, and the indexes work.
    s.Execute("INSERT INTO t (v, w) VALUES ('a', 1)");
    Assert.That(s.ExecuteScalar("SELECT id FROM t WHERE v = 'a'"), Is.EqualTo(1L));
    Assert.That(() => s.Execute("INSERT INTO t (v, w) VALUES ('b', 1)"), Throws.InstanceOf<ZoneTreeSqlException>());
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void CountsTheRowsInParallelFromDiskSegments()
  {
    var root = Path.Combine(Path.GetTempPath(), "ztsql-truncate-" + Guid.NewGuid().ToString("N"));
    try
    {
      using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = root, MaxDegreeOfParallelism = 4, ParallelScanThreshold = 1 });
      using var s = db.OpenSession();
      Fill(s, 100_000);
      // On disk, the splits come from the disk segments; rows written since sit in memory.
      s.Execute("VACUUM");
      s.Execute("UPDATE t SET w = -w WHERE id % 1000 = 0");
      s.Execute("DELETE FROM t WHERE id > 99000");
      s.Execute("INSERT INTO t SELECT value, 'n' || value, value * 2 FROM generate_series(200001, 200500)");
      var old = Storage(db, "t");
      Assert.That(s.Execute("DELETE FROM t"), Is.EqualTo(99_500));
      Assert.That(Storage(db, "t").Intersect(old), Is.Empty);
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(0L));
    }
    finally
    {
      if (Directory.Exists(root))
        Directory.Delete(root, true);
    }
  }

  [Test]
  public void CountsFromTheNarrowestIndexEvenOneOnTheRowid()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    // The table has no INTEGER PRIMARY KEY: the index's key column is the rowid itself.
    s.Execute("CREATE TABLE r (a TEXT, b TEXT)");
    s.Execute("CREATE INDEX r_a ON r (a)");
    s.Execute("CREATE INDEX r_rowid ON r (rowid)");
    s.Execute("INSERT INTO r SELECT 'x' || value, 'y' FROM generate_series(1, 3000)");
    var old = Storage(db, "r");
    Assert.That(s.Execute("DELETE FROM r"), Is.EqualTo(3000));
    Assert.That(Storage(db, "r").Intersect(old), Is.Empty);
  }

  [Test]
  public void AutoincrementContinuesAfterTheLargestId()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE a (id INTEGER PRIMARY KEY AUTOINCREMENT, v INTEGER)");
    s.Execute("INSERT INTO a (v) SELECT value FROM generate_series(1, 3000)");
    var old = Storage(db, "a");
    Assert.That(s.Execute("DELETE FROM a"), Is.EqualTo(3000));
    Assert.That(Storage(db, "a").Intersect(old), Is.Empty);
    s.Execute("INSERT INTO a (v) VALUES (0)");
    Assert.That(s.ExecuteScalar("SELECT id FROM a"), Is.EqualTo(3001L));
  }

  [Test]
  public void AutoincrementStaysAboveAfterARestart()
  {
    var root = Path.Combine(Path.GetTempPath(), "ztsql-truncate-" + Guid.NewGuid().ToString("N"));
    try
    {
      using (var db = ZoneTreeSqlDatabase.Open(root))
      using (var s = db.OpenSession())
      {
        s.Execute("CREATE TABLE a (id INTEGER PRIMARY KEY AUTOINCREMENT, v INTEGER)");
        s.Execute("INSERT INTO a (v) SELECT value FROM generate_series(1, 3000)");
      }
      using (var db = ZoneTreeSqlDatabase.Open(root))
      using (var s = db.OpenSession())
      {
        Assert.That(s.Execute("DELETE FROM a"), Is.EqualTo(3000));
        s.Execute("INSERT INTO a (v) VALUES (0)");
        Assert.That((long)s.ExecuteScalar("SELECT id FROM a"), Is.GreaterThan(3000L));
      }
      using (var db = ZoneTreeSqlDatabase.Open(root))
      using (var s = db.OpenSession())
      {
        Assert.That(s.ExecuteScalar("SELECT count(*) FROM a"), Is.EqualTo(1L));
        s.Execute("INSERT INTO a (v) VALUES (1)");
        Assert.That(s.ExecuteScalar("SELECT count(DISTINCT id) FROM a WHERE id > 3000"), Is.EqualTo(2L));
      }
    }
    finally
    {
      if (Directory.Exists(root))
        Directory.Delete(root, true);
    }
  }

  [Test]
  public void DeletesRowByRowWhenItCannotSwap()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    Fill(s, 3000);
    var old = Storage(db, "t");
    // A WHERE, RETURNING or LIMIT keeps the storage.
    Assert.That(s.Execute("DELETE FROM t WHERE id > 2500"), Is.EqualTo(500));
    Assert.That(Storage(db, "t"), Is.EqualTo(old));
    // Inside an explicit transaction.
    s.Execute("BEGIN");
    Assert.That(s.Execute("DELETE FROM t"), Is.EqualTo(2500));
    s.Execute("ROLLBACK");
    Assert.That(Storage(db, "t"), Is.EqualTo(old));
    // While another session holds a transaction open: its snapshot still reads the table.
    using (var reader = db.OpenSession())
    {
      reader.Execute("BEGIN");
      Assert.That(reader.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(2500L));
      Assert.That(s.Execute("DELETE FROM t"), Is.EqualTo(2500));
      Assert.That(Storage(db, "t"), Is.EqualTo(old));
      Assert.That(reader.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(2500L));
      reader.Execute("COMMIT");
    }
    // Fewer rows than the threshold.
    s.Execute($"INSERT INTO t SELECT value, 'v' || value, value * 2 FROM generate_series(1, {ZoneTreeSqlSession.TruncateMinimumRows - 1})");
    Assert.That(s.Execute("DELETE FROM t"), Is.EqualTo(ZoneTreeSqlSession.TruncateMinimumRows - 1));
    Assert.That(Storage(db, "t"), Is.EqualTo(old));
  }

  [Test]
  public void ADeleteTriggerFiresForEveryRow()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    Fill(s, 2000);
    s.Execute("CREATE TABLE log (n INTEGER)");
    s.Execute("INSERT INTO log VALUES (0)");
    s.Execute("CREATE TRIGGER t_del AFTER DELETE ON t BEGIN UPDATE log SET n = n + 1; END");
    var old = Storage(db, "t");
    Assert.That(s.Execute("DELETE FROM t"), Is.EqualTo(2000));
    Assert.That(Storage(db, "t"), Is.EqualTo(old));
    Assert.That(s.ExecuteScalar("SELECT n FROM log"), Is.EqualTo(2000L));
  }

  [Test]
  public void AReferencedParentKeepsItsKeysEnforced()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("PRAGMA foreign_keys = ON");
    Fill(s, 2000);
    s.Execute("CREATE TABLE c (id INTEGER PRIMARY KEY, t_id INTEGER REFERENCES t (id))");
    s.Execute("INSERT INTO c VALUES (1, 5)");
    var old = Storage(db, "t");
    Assert.That(() => s.Execute("DELETE FROM t"), Throws.InstanceOf<ZoneTreeSqlException>());
    Assert.That(Storage(db, "t"), Is.EqualTo(old));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(2000L));
    // A child table swaps: deleting children never breaks a key.
    s.Execute("INSERT INTO c SELECT value + 1, value FROM generate_series(1, 1999)");
    var child = Storage(db, "c");
    Assert.That(s.Execute("DELETE FROM c"), Is.EqualTo(2000));
    Assert.That(Storage(db, "c").Intersect(child), Is.Empty);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void AWriterOfTheOldStorageFailsAndRunsAgain(bool parallel)
  {
    using var db = Open(parallel);
    using var s = db.OpenSession();
    using var writer = db.OpenSession();
    Fill(s, 5000);
    // An autocommit writer that prepared against the old storage plans again.
    using var insert = writer.Prepare("INSERT INTO t (v, w) VALUES (?1, ?2)");
    insert.Bind(1, "before");
    insert.Bind(2, -1);
    insert.Execute();
    Assert.That(s.Execute("DELETE FROM t"), Is.EqualTo(5001));
    insert.Bind(1, "after");
    insert.Bind(2, -2);
    insert.Execute();
    Assert.That(s.ExecuteScalar("SELECT group_concat(v) FROM t"), Is.EqualTo("after"));
    // Concurrent autocommit writers and truncates: every count matches the rows it removed.
    long inserted = 0, removed = 0;
    using var stop = new CancellationTokenSource();
    var writers = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
    {
      using var session = db.OpenSession();
      using var add = session.Prepare("INSERT INTO t (v, w) VALUES (?1, ?2)");
      long n = 0;
      for (var i = 0; !stop.IsCancellationRequested; ++i)
      {
        add.Bind(1, $"w{w}-{i}");
        add.Bind(2, (long)w * 10_000_000 + i + 10);
        add.Execute();
        ++n;
      }
      return n;
    })).ToArray();
    try
    {
      for (var round = 0; round < 10; ++round)
      {
        while ((long)s.ExecuteScalar("SELECT count(*) FROM t") < 2 * ZoneTreeSqlSession.TruncateMinimumRows)
          Thread.Sleep(1);
        var before = db.Catalog.Tables["t"].StorageId;
        removed += s.Execute("DELETE FROM t");
        Assert.That(db.Catalog.Tables["t"].StorageId, Is.Not.EqualTo(before), "every round swaps");
      }
    }
    finally
    {
      stop.Cancel();
      inserted = Task.WhenAll(writers).Result.Sum();
    }
    var left = (long)s.ExecuteScalar("SELECT count(*) FROM t");
    Assert.That(removed + left, Is.EqualTo(inserted + 1), "the row inserted after the first delete counts too");
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }
}
