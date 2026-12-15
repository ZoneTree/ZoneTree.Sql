namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class StoredFilterTests : SqlTestBase
{
  [Test]
  public void IntersectsBoundsOnEveryExecutionWithoutOverflow()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
    Exec("INSERT INTO t VALUES (1, ?), (2, -1), (3, 0), (4, 1), (5, ?), (6, NULL)", long.MinValue, long.MaxValue);
    using var q = Session.Prepare("SELECT id FROM t WHERE ?1 <= v AND v <= ?2 AND v >= ?3");
    long[] Read(long low, long high, long? other)
    {
      q.Reset();
      q.Bind(1, low);
      q.Bind(2, high);
      if (other.HasValue)
        q.Bind(3, other.Value);
      else
        q.BindNull(3);
      var ids = new List<long>();
      while (q.Step())
        ids.Add(q.GetInt64(0));
      return [.. ids];
    }

    Assert.That(Read(long.MinValue, long.MaxValue, long.MinValue), Is.EqualTo(new long[] { 1, 2, 3, 4, 5 }));
    Assert.That(Read(-1, 1, 0), Is.EqualTo(new long[] { 3, 4 }));
    Assert.That(Read(1, -1, -2), Is.Empty);
    Assert.That(Read(0, 1, null), Is.Empty);
    Assert.That(Read(long.MinValue, long.MinValue, long.MinValue), Is.EqualTo(new long[] { 1 }));
    Assert.That(Query("SELECT id FROM t WHERE v > ?", long.MaxValue), Is.Empty);
    Assert.That(Query("SELECT id FROM t WHERE v < ?", long.MinValue), Is.Empty);
    Assert.That(Query("SELECT id FROM t WHERE v > ? AND ? > v", long.MinValue, long.MaxValue), Is.EqualTo("2\n3\n4"));
  }

  [Test]
  public void TimestampRangeSkipsNullsAndReadsPastTheOverflowBitmap()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, note TEXT, created TIMESTAMP)");
    var low = new DateTime(2016, 1, 1);
    var high = low.AddYears(1);
    var note = new string('x', 8192);
    Exec("INSERT INTO t VALUES (1, 'a', NULL, ?), (2, NULL, ?, ?), (3, 'c', NULL, ?), (4, 'd', ?, NULL)",
        low, note, high.AddDays(-1), high, note);
    const string Range = " FROM t WHERE created >= ? AND created < ?";
    Assert.That(Query("SELECT name, id, name" + Range, low, high), Is.EqualTo("a|1|a\nNULL|2|NULL"));
    Assert.That(Query("SELECT id, note" + Range + " ORDER BY id DESC", low, high), Is.EqualTo($"2|{note}\n1|NULL"));
    Assert.That(Query("SELECT id" + Range, high, high.AddDays(1)), Is.EqualTo("3"));
  }

  [Test]
  public void MixedLayoutsFilterOnAddedColumnsAndPreviousSlots()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
    Exec("INSERT INTO t VALUES (1, 7), (2, NULL), (3, -1)");
    Exec("ALTER TABLE t ADD COLUMN score INTEGER DEFAULT 8");
    Exec("INSERT INTO t VALUES (4, 7, NULL), (5, 7, 9), (6, 7, 10)");
    Assert.That(Query("SELECT id FROM t WHERE score >= 8 AND score < 10"), Is.EqualTo("1\n2\n3\n5"));
    Assert.That(Query("SELECT id FROM t WHERE score <> 10 AND v > 0"), Is.EqualTo("1\n5"));
    Assert.That(Query("SELECT id, score FROM t WHERE v = 7 ORDER BY score DESC LIMIT 2"), Is.EqualTo("6|10\n5|9"));
    Exec("ALTER TABLE t ADD COLUMN flag BOOLEAN");
    Assert.That(Query("SELECT id FROM t WHERE flag = TRUE"), Is.Empty);
  }

  [TestCase(0)]
  [TestCase(100)]
  [TestCase(long.MaxValue)]
  public void TopNIncludesLateNullsTiesAndOlderRowsAfterTheHeapFills(long cacheBudget)
  {
    Database.Options.ScanCacheBudget = cacheBudget;
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, active INTEGER, note TEXT)");
    Exec("INSERT INTO t VALUES (5000, 1, 'old')");
    Exec("ALTER TABLE t ADD COLUMN score INTEGER DEFAULT 5");
    // The first batch fills the heap with zeroes. The old layout is in the last batch.
    Exec("INSERT INTO t SELECT value, 1, NULL, 0 FROM generate_series(1, 4096)");
    var note = new string('x', 8192);
    Exec("UPDATE t SET score = NULL WHERE id = 3000");
    Exec("UPDATE t SET score = ?, note = ?, active = 0 WHERE id = 3100", long.MaxValue, note);
    Exec("UPDATE t SET score = ? WHERE id = 3200", long.MinValue);

    Assert.That(Query("SELECT id FROM t ORDER BY score DESC NULLS FIRST, id DESC LIMIT 4"),
        Is.EqualTo("3000\n3100\n5000\n4096"));
    Assert.That(Query("SELECT id FROM t ORDER BY score ASC NULLS LAST, id DESC LIMIT 2"),
        Is.EqualTo("3200\n4096"));
    Assert.That(Query("SELECT id FROM t WHERE active = 1 ORDER BY score DESC NULLS LAST, id DESC LIMIT 2"),
        Is.EqualTo("5000\n4096"));
    Assert.That(Query("SELECT note FROM t ORDER BY score DESC NULLS LAST LIMIT 1"), Is.EqualTo(note));
  }

  [TestCase(0)]
  [TestCase(100)]
  [TestCase(long.MaxValue)]
  public void ReverseRangePreservesBoundsAcrossEmptyBatches(long cacheBudget)
  {
    Database.Options.ScanCacheBudget = cacheBudget;
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
    Exec("INSERT INTO t SELECT value, value % 3000 FROM generate_series(1, 10000)");
    Assert.That(Query("SELECT id FROM t WHERE id >= 2 AND id < 9001 AND v >= 0 AND v < 2 ORDER BY id DESC"),
        Is.EqualTo("9000\n6001\n6000\n3001\n3000"));
  }
}
