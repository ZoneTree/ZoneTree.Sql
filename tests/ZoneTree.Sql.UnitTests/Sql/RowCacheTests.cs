namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class RowCacheTests : SqlTestBase
{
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
