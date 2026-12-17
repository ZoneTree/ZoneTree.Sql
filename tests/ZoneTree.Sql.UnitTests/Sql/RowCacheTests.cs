namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class RowCacheTests : SqlTestBase
{
  [TestCase(true)]
  [TestCase(false)]
  public void OverlappingCommitIntervalsDiscardTheInsertFilter(bool finishFirst)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, code TEXT UNIQUE)");
    var tree = Database.Store.Tree;
    var id = Database.Catalog.Tables["t"].Indexes.Single().StorageId;
    var cache = new Transactions.CommitCache();
    var builder = new Storage.KeyBuilder();
    builder.WriteInt64(id);
    var key = builder.ToKey();
    using var reader = tree.BeginReadOnlyTransaction();
    var snapshot = reader.SnapshotTimestamp;
    var filter = Transactions.InsertFilter.Create(tree, id);
    cache.Begin(filter, tree, snapshot);
    cache.End(filter, snapshot);
    Assert.That(cache.Take(tree, snapshot, id, key), Is.SameAs(filter));
    Assert.That(cache.Take(tree, snapshot, id, key), Is.Null);
    cache.Begin(filter, tree, snapshot);
    cache.Begin(null, tree, snapshot);
    cache.End(finishFirst ? filter : null, snapshot + 1);
    cache.End(finishFirst ? null : filter, snapshot + 2);
    Assert.That(cache.Take(tree, snapshot + 2, id, key), Is.Null);
  }

  [Test]
  public void UniqueTextHintsMustMatchTheFullStoredValue()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, email TEXT NOT NULL UNIQUE, name TEXT)");
    var email = "test\0ñ@example.org";
    Exec("INSERT INTO t VALUES (1, ?, 'first'), (2, ?, 'second')", email, "test\0x@example.org");
    var hints = Database.Store.RowCache.UniqueRowids;
    var index = Database.Catalog.Tables["t"].Indexes.Single();
    var hash = Storage.UniqueRowidHints.Hash(index.StorageId, System.Text.Encoding.UTF8.GetBytes(email));
    Assert.That(hints.Find(hash), Is.EqualTo(1));
    using var get = Session.Prepare("SELECT id, name FROM t WHERE email = ?1");
    foreach (var id in new[] { 2, 99, 1 })
    {
      // Simulate a collision, a deleted row and a hit on the same statement.
      hints.Add(hash, id);
      get.Bind(1, email);
      Assert.That(get.Step(), Is.True);
      Assert.That(get.GetInt64(0), Is.EqualTo(1));
      Assert.That(get.GetString(1), Is.EqualTo("first"));
      Assert.That(get.Step(), Is.False);
      Assert.That(hints.Find(hash), Is.EqualTo(1));
      get.Reset();
    }
    get.BindNull(1);
    Assert.That(get.Step(), Is.False);
    get.Reset();
    get.Bind(1, "test");
    Assert.That(get.Step(), Is.False);
  }

  [Test]
  public void UniqueIndexBackfillPopulatesRowidHints()
  {
    Exec("CREATE TABLE t(email TEXT NOT NULL, name TEXT)");
    Exec("INSERT INTO t VALUES('abc', 'first'), ('def', 'second')");
    Exec("CREATE UNIQUE INDEX ix ON t(email)");
    var index = Database.Catalog.Tables["t"].Indexes.Single();
    var hash = Storage.UniqueRowidHints.Hash(index.StorageId, "def"u8);
    Assert.That(Database.Store.RowCache.UniqueRowids.Find(hash), Is.EqualTo(2));
    Assert.That(Query("SELECT name FROM t WHERE email = ?", "def"), Is.EqualTo("second"));
  }

  [TestCase(0)]
  [TestCase(1)]
  [TestCase(64)]
  public void ConcurrentUniqueTextReadsSurviveDisabledGrowingAndFullCaches(int capacity)
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, RowCacheSize = capacity });
    using var s = db.OpenSession();
    s.Execute("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, email TEXT NOT NULL, n INTEGER);
        INSERT INTO t SELECT value, 'mail' || value, 2 * value FROM generate_series(1, 1024);
        CREATE UNIQUE INDEX ix ON t(email);
        """);
    Parallel.For(0, 4, worker =>
    {
      using var reader = db.OpenSession();
      using var get = reader.Prepare("SELECT id, n FROM t WHERE email = ?");
      for (var i = 0; i < 1024; ++i)
      {
        var id = 1 + (i * 43 + worker * 257) % 1024;
        get.Bind(1, "mail" + id);
        Assert.That(get.Step(), Is.True);
        Assert.That(get.GetInt64(0), Is.EqualTo(id));
        Assert.That(get.GetInt64(1), Is.EqualTo(id * 2));
        get.Reset();
      }
    });
  }

  [Test]
  public void ReassignedUniqueTextRespectsSnapshotsAndRollbacks()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, email TEXT NOT NULL UNIQUE, name TEXT)");
    Exec("INSERT INTO t VALUES(1, 'a', 'old'), (2, 'b', 'new')");
    const string sql = "SELECT id, name FROM t WHERE email = ?";
    using var other = Database.OpenSession();
    Exec("BEGIN READ ONLY");
    Assert.That(Query(sql, "a"), Is.EqualTo("1|old"));
    other.Execute("BEGIN; UPDATE t SET email='c' WHERE id=1; UPDATE t SET email='a' WHERE id=2; COMMIT");
    Assert.That(Query(sql, "a"), Is.EqualTo("1|old"));
    Assert.That(Query(sql, "c"), Is.Empty);
    Exec("COMMIT");
    Assert.That(Query(sql, "a"), Is.EqualTo("2|new"));
    Exec("BEGIN; UPDATE t SET email='b' WHERE id=2; UPDATE t SET email='a' WHERE id=1");
    Assert.That(Query(sql, "a"), Is.EqualTo("1|old"));
    Assert.That(other.ExecuteScalar(sql, "a"), Is.EqualTo(2L));
    Exec("ROLLBACK");
    Assert.That(Query(sql, "a"), Is.EqualTo("2|new"));
    Exec("DELETE FROM t WHERE id=2; INSERT INTO t VALUES (2,'d','reused')");
    Assert.That(Query(sql, "a"), Is.Empty);
    Assert.That(Query(sql, "d"), Is.EqualTo("2|reused"));
  }

  [Test]
  public void UniqueTextLookupFallsBackForOverflowOlderLayoutsAndWideRowids()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, email TEXT NOT NULL UNIQUE)");
    Exec("INSERT INTO t VALUES(1,'old')");
    Exec("ALTER TABLE t ADD COLUMN v TEXT DEFAULT 'default'");
    var large = new string('a', 8192);
    Exec("INSERT INTO t VALUES(2, ?, 'overflow'), (3,'', 'empty')", large);
    const string sql = "SELECT id, v FROM t WHERE email = ?";
    foreach (var id in new long[] { long.MinValue, -1, 0, uint.MaxValue, (long)uint.MaxValue + 1, long.MaxValue })
    {
      Exec("INSERT INTO t VALUES(?, ?, 'value')", id, id.ToString());
      Assert.That(Query(sql, id.ToString()), Is.EqualTo($"{id}|value"));
    }
    Assert.That(Query(sql, "old"), Is.EqualTo("1|default"));
    Assert.That(Query(sql, large), Is.EqualTo("2|overflow"));
    Assert.That(Query(sql, ""), Is.EqualTo("3|empty"));
  }

  [Test]
  public void ConcurrentSamplesRespectBothCacheBypassThresholds()
  {
    var cache = new Storage.RowCache(128);
    void Sample(int hits)
    {
      Parallel.For(0, 1024, i => cache.Record(i < hits));
    }

    Sample(103);
    Assert.That(cache.IsBypassed, Is.False);
    Sample(102);
    Assert.That(cache.IsBypassed, Is.True);
    Sample(204);
    Assert.That(cache.IsBypassed, Is.True);
    Sample(205);
    Assert.That(cache.IsBypassed, Is.False);
  }

  void CreateAndFill()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER, k TEXT UNIQUE)");
    for (var i = 1; i <= 10; ++i)
      Exec("INSERT INTO t VALUES (?, ?, ?)", i, i * 10, "k" + i);
  }

  [Test]
  public void IndexedAutocommitsReuseDeletedKeysAcrossSnapshots()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, code TEXT NOT NULL UNIQUE, n INTEGER UNIQUE, note TEXT);
        CREATE INDEX ix ON t(n DESC, code);
        INSERT INTO t VALUES(1,'old',10,'before');
        BEGIN READ ONLY;
        """);
    const string byId = "SELECT code FROM t WHERE id=1";
    const string byUnique = "SELECT id FROM t WHERE n=10";
    for (var i = 0; i < 4; ++i)
    {
      Assert.That(Query(byId), Is.EqualTo("old"));
      Assert.That(Query(byUnique), Is.EqualTo("1"));
    }
    using var other = Database.OpenSession();
    other.Execute("DELETE FROM t WHERE id=1");
    other.Execute("INSERT INTO t VALUES (1,'new',NULL,repeat('a',8192))");
    other.Execute("INSERT INTO t VALUES (2,'old',10,'after')");
    Assert.That(other.ExecuteScalar(byId), Is.EqualTo("new"));
    Assert.That(other.ExecuteScalar(byUnique), Is.EqualTo(2L));
    Assert.That(Query(byId), Is.EqualTo("old"));
    Assert.That(Query(byUnique), Is.EqualTo("1"));
    Exec("COMMIT");
    Assert.That(Query(byId), Is.EqualTo("new"));
    Assert.That(Query(byUnique), Is.EqualTo("2"));
    Assert.That(Query("SELECT length(note) FROM t WHERE code='new'"), Is.EqualTo("8192"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(3,'ok',30,''),(4,'new',40,'')"));
    Assert.That(Query("SELECT id FROM t WHERE n=30"), Is.Empty);
    Exec("INSERT OR REPLACE INTO t VALUES(3,'old',20,'replaced')");
    Assert.That(Query(byUnique), Is.Empty);
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [TestCase(0)]
  [TestCase(1)]
  [TestCase(31)]
  public void PointDeletesInvalidateUniqueKeysAmongNonuniqueIndexes(int otherIndexes)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, code INTEGER, n INTEGER)");
    for (var i = 0; i < otherIndexes; ++i)
      Exec($"CREATE INDEX ix{i} ON t(n)");
    Exec("CREATE UNIQUE INDEX ux ON t(code)");
    Exec("INSERT INTO t VALUES(1,10,7)");
    const string byCode = "SELECT id FROM t WHERE code=10";
    for (var i = 0; i < 4; ++i)
    {
      Assert.That(Query(byCode), Is.EqualTo("1"));
      Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
    Exec("UPDATE t SET n=8 WHERE id=1");
    Assert.That(Query("SELECT id FROM t WHERE n=7"), Is.Empty);
    Assert.That(Query("SELECT id FROM t WHERE n=8"), Is.EqualTo("1"));
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
    Exec("DELETE FROM t WHERE id=1");
    Exec("INSERT INTO t VALUES(2,10,9)");
    Assert.That(Query(byCode), Is.EqualTo("2"));
    Assert.That(Query("SELECT id FROM t WHERE n=8"), Is.Empty);
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void WritesInvalidateCachedRows()
  {
    CreateAndFill();
    for (var i = 0; i < 4; ++i)
    {
      Assert.That(Query("SELECT v FROM t WHERE id = 5"), Is.EqualTo("50"));
      Assert.That(Query("SELECT id FROM t WHERE k = 'k5'"), Is.EqualTo("5"));
    }
    Exec("UPDATE t SET v = 51 WHERE id = 5");
    Assert.That(Query("SELECT v FROM t WHERE id = 5"), Is.EqualTo("51"));
    Exec("UPDATE t SET k = 'k55' WHERE id = 5");
    Assert.That(Query("SELECT id FROM t WHERE k = 'k5'"), Is.EqualTo(""));
    Assert.That(Query("SELECT id FROM t WHERE k = 'k55'"), Is.EqualTo("5"));
    Exec("DELETE FROM t WHERE id = 5");
    Assert.That(Query("SELECT v FROM t WHERE id = 5"), Is.EqualTo(""));
    Exec("INSERT INTO t VALUES (5, 500, 'k5')");
    Assert.That(Query("SELECT v FROM t WHERE id = 5"), Is.EqualTo("500"));
  }

  [Test]
  public void LargeTransactionsInvalidateEverything()
  {
    Exec("CREATE TABLE big (id INTEGER PRIMARY KEY, v INTEGER)");
    Exec("BEGIN");
    for (var i = 1; i <= 3000; ++i)
      Exec("INSERT INTO big VALUES (?, ?)", i, i);
    Exec("COMMIT");
    for (var r = 0; r < 3; ++r)
    {
      for (var i = 1; i <= 3000; i += 7)
        Assert.That(Query("SELECT v FROM big WHERE id = ?", i), Is.EqualTo(i.ToString()));
    }
    Assert.That(Exec("UPDATE big SET v = v + 1"), Is.EqualTo(3000));
    for (var i = 1; i <= 3000; i += 7)
      Assert.That(Query("SELECT v FROM big WHERE id = ?", i), Is.EqualTo((i + 1).ToString()));
  }

  [Test]
  public void RolledBackWritesLeaveTheCacheValid()
  {
    CreateAndFill();
    for (var i = 0; i < 4; ++i)
      Assert.That(Query("SELECT v FROM t WHERE id = 3"), Is.EqualTo("30"));
    Exec("BEGIN");
    Exec("UPDATE t SET v = 31 WHERE id = 3");
    Exec("ROLLBACK");
    Assert.That(Query("SELECT v FROM t WHERE id = 3"), Is.EqualTo("30"));
  }

  [Test]
  public void SnapshotsSeeTheirOwnVersion()
  {
    CreateAndFill();
    using var other = Database.OpenSession();
    for (var i = 0; i < 4; ++i)
      Assert.That(Query("SELECT v FROM t WHERE id = 7"), Is.EqualTo("70"));
    Exec("BEGIN READ ONLY");
    Assert.That(Query("SELECT v FROM t WHERE id = 7"), Is.EqualTo("70"));
    other.Execute("UPDATE t SET v = 71 WHERE id = 7");
    // A newer snapshot caches the new version; the old snapshot must not use it.
    for (var i = 0; i < 4; ++i)
      Assert.That(Scalar(other, "SELECT v FROM t WHERE id = 7"), Is.EqualTo(71));
    Assert.That(Query("SELECT v FROM t WHERE id = 7"), Is.EqualTo("70"));
    Exec("COMMIT");
    Assert.That(Query("SELECT v FROM t WHERE id = 7"), Is.EqualTo("71"));
  }

  [Test]
  public void ConcurrentTransfersKeepTheSum()
  {
    Exec("CREATE TABLE accounts (id INTEGER PRIMARY KEY, balance INTEGER NOT NULL)");
    const int accounts = 8;
    for (var i = 0; i < accounts; ++i)
      Exec("INSERT INTO accounts VALUES (?, 1000)", i);
    var stop = DateTime.UtcNow.AddSeconds(2);
    var failures = 0;
    var reads = 0L;
    var transfers = 0L;
    var threads = new List<Thread>();
    for (var w = 0; w < 2; ++w)
    {
      var seed = w;
      threads.Add(new Thread(() =>
      {
        using var s = Database.OpenSession();
        var random = new Random(seed);
        while (DateTime.UtcNow < stop)
        {
          var from = random.Next(accounts);
          var to = (from + 1 + random.Next(accounts - 1)) % accounts;
          try
          {
            s.Execute("BEGIN");
            s.Execute("UPDATE accounts SET balance = balance - 1 WHERE id = ?", from);
            s.Execute("UPDATE accounts SET balance = balance + 1 WHERE id = ?", to);
            s.Execute("COMMIT");
            Interlocked.Increment(ref transfers);
          }
          catch (ZoneTreeSqlException)
          {
            if (s.InTransaction)
              s.Execute("ROLLBACK");
          }
        }
      }));
    }
    for (var r = 0; r < 3; ++r)
    {
      threads.Add(new Thread(() =>
      {
        using var s = Database.OpenSession();
        using var get = s.Prepare("SELECT balance FROM accounts WHERE id = ?");
        while (DateTime.UtcNow < stop)
        {
          s.Execute("BEGIN READ ONLY");
          long sum = 0;
          for (var i = 0; i < accounts; ++i)
          {
            get.Bind(1, i);
            if (get.Step())
              sum += get.GetInt64(0);
            get.Reset();
          }
          s.Execute("COMMIT");
          Interlocked.Increment(ref reads);
          if (sum != accounts * 1000)
            Interlocked.Increment(ref failures);
        }
      }));
    }
    foreach (var t in threads)
      t.Start();
    foreach (var t in threads)
      t.Join();
    Assert.That(transfers, Is.GreaterThan(0));
    Assert.That(reads, Is.GreaterThan(0));
    Assert.That(failures, Is.Zero, $"{failures} of {reads} snapshots saw a partial transfer");
    Assert.That(Query("SELECT sum(balance) FROM accounts"), Is.EqualTo((accounts * 1000).ToString()));
  }

  static long Scalar(ZoneTreeSqlSession session, string sql)
  {
    using var s = session.Prepare(sql);
    Assert.That(s.Step(), Is.True);
    var v = s.GetInt64(0);
    s.Reset();
    return v;
  }
}

public sealed class ScanCacheBudgetTests
{
  [Test]
  public void ScansSwitchIteratorsPastTheBudget()
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, ScanCacheBudget = 300 });
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    s.Execute("BEGIN");
    for (var i = 1; i <= 5000; ++i)
      s.Execute("INSERT INTO t VALUES (?, ?)", i, "value " + i);
    s.Execute("COMMIT");
    foreach (var (sql, first, step) in new[] { ("SELECT id FROM t", 1L, 1L), ("SELECT id FROM t ORDER BY id DESC", 5000L, -1L), ("SELECT id FROM t WHERE id > 100", 101L, 1L) })
    {
      using var q = s.Prepare(sql);
      var expected = first;
      long count = 0;
      while (q.Step())
      {
        Assert.That(q.GetInt64(0), Is.EqualTo(expected), sql);
        expected += step;
        ++count;
      }
      Assert.That(count, Is.EqualTo(step > 0 ? 5001 - first : first), sql);
    }
  }

  [Test]
  public void ScansOfSeveralRangesSwitchIteratorsBetweenRanges([Values] bool descending)
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, ScanCacheBudget = 300 });
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (a INTEGER, b INTEGER, v TEXT, PRIMARY KEY (a, b))");
    s.Execute("BEGIN");
    for (var a = 1; a <= 4; ++a)
    {
      for (var b = 1; b <= 300; ++b)
        s.Execute("INSERT INTO t VALUES (?, ?, ?)", a, b, "value " + b);
    }
    s.Execute("COMMIT");
    // Each range is read in one batch, so the budget runs out where a range ends.
    var order = descending ? "DESC" : "";
    using var q = s.Prepare($"SELECT a, b FROM t WHERE a IN (1, 3, 4) ORDER BY a {order}, b {order}");
    var expected = new List<(long, long)>();
    foreach (var a in descending ? new[] { 4, 3, 1 } : new[] { 1, 3, 4 })
    {
      for (var b = 1; b <= 300; ++b)
        expected.Add((a, descending ? 301 - b : b));
    }
    var actual = new List<(long, long)>();
    while (q.Step())
      actual.Add((q.GetInt64(0), q.GetInt64(1)));
    Assert.That(actual, Is.EqualTo(expected));
  }
}
