using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class RangeCacheTests(string storage) : SqlTestBase(storage)
{
  void Fill()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, grp INTEGER, label TEXT, n INTEGER);
        CREATE INDEX ix ON t(grp);
        INSERT INTO t SELECT value, value%3, CASE WHEN value%5<>0 THEN 'r'||value END, value*7
          FROM generate_series(1,1200);
        """);
    Database.Checkpoint();
  }

  [TestCase("ASC")]
  [TestCase("DESC")]
  public void AFilterCanResumeBeyondTheFirstPageInEitherDirection(string order)
  {
    Fill();
    var ids = Enumerable.Range(1, 1200).Where(i => i % 3 == 1);
    if (order == "DESC")
      ids = ids.Reverse();
    var expected = ids.Where(i => i % 17 == 0).ToArray();
    using var q = Session.Prepare($"""
        SELECT id,label FROM t INDEXED BY ix WHERE grp=1 AND n%17=0 ORDER BY id {order} LIMIT ? OFFSET ?
        """);
    foreach (var limit in new[] { 10, 10, 10, 10, 3, 10, -1, 1000 })
    {
      q.Bind(1, limit);
      q.Bind(2, 2);
      var actual = new List<long>();
      while (q.Step())
      {
        var id = q.GetInt64(0);
        actual.Add(id);
        Assert.That(q.GetValue(1).IsNull ? null : q.GetString(1), Is.EqualTo(id % 5 == 0 ? null : $"r{id}"));
      }
      Assert.That(actual, Is.EqualTo(expected.Skip(2).Take(limit < 0 ? int.MaxValue : limit)));
      q.Reset();
    }
  }

  [Test]
  public void WarmPrimaryAndSecondaryRangesRespectSnapshotsPhantomsAndRollbacks()
  {
    Fill();
    using var other = Database.OpenSession();
    const string primary = "SELECT id,label FROM t WHERE id>=2 ORDER BY id LIMIT 3";
    const string secondary = "SELECT id,label FROM t INDEXED BY ix WHERE grp=1 ORDER BY id LIMIT 3";
    void CheckOld()
    {
      Assert.That(Query(primary), Is.EqualTo("2|r2\n3|r3\n4|r4"));
      Assert.That(Query(secondary), Is.EqualTo("1|r1\n4|r4\n7|r7"));
    }
    Exec("BEGIN READ ONLY");
    for (var i = 0; i < 5; ++i)
      CheckOld();
    other.Execute("BEGIN; UPDATE t SET grp=1,label='new' WHERE id=2; DELETE FROM t WHERE id=1; INSERT INTO t VALUES(0,1,'zero',0); COMMIT");
    for (var i = 0; i < 5; ++i)
      Assert.That(other.ExecuteScalar(secondary), Is.EqualTo(0L));
    CheckOld();
    Exec("COMMIT");
    Assert.That(Query(primary), Is.EqualTo("2|new\n3|r3\n4|r4"));
    Assert.That(Query(secondary), Is.EqualTo("0|zero\n2|new\n4|r4"));
    Exec("BEGIN; UPDATE t SET label='own' WHERE id=2; DELETE FROM t WHERE id=0");
    Assert.That(Query(secondary), Is.EqualTo("2|own\n4|r4\n7|r7"));
    Exec("ROLLBACK");
    Assert.That(Query(secondary), Is.EqualTo("0|zero\n2|new\n4|r4"));
  }

  [Test]
  public void ParallelReadersUseTheirOwnVectorsAndExecuteExpressionsEveryTime()
  {
    Fill();
    var calls = 0;
    Database.CreateFunction("observe", 1, SqlType.Integer, args =>
    {
      Interlocked.Increment(ref calls);
      return args[0];
    }, deterministic: false);
    Parallel.For(0, 8, worker =>
    {
      using var s = Database.OpenSession();
      var desc = worker % 2 == 0;
      using var q = s.Prepare("SELECT observe(id), n, label FROM t INDEXED BY ix WHERE grp=? ORDER BY id " +
          (desc ? "DESC" : "ASC") + " LIMIT 40");
      for (var i = 0; i < 30; ++i)
      {
        var grp = i % 3;
        q.Bind(1, grp);
        var first = grp == 0 ? 3 : grp;
        for (var r = 0; r < 40; ++r)
        {
          Assert.That(q.Step(), Is.True);
          var id = first + 3 * (desc ? 399 - r : r);
          Assert.That(q.GetInt64(0), Is.EqualTo(id));
          Assert.That(q.GetInt64(1), Is.EqualTo(id * 7));
          Assert.That(q.GetValue(2).IsNull ? null : q.GetString(2), Is.EqualTo(id % 5 == 0 ? null : $"r{id}"));
        }
        Assert.That(q.Step(), Is.False);
        q.Reset();
      }
    });
    Assert.That(calls, Is.EqualTo(8 * 30 * 40));
  }

  [Test]
  public void RebindingBoundsAndChangingTheProjectionKeepsLongKeysNullsAndOverflowIntact()
  {
    Exec("""
        CREATE TABLE t(k TEXT PRIMARY KEY, category TEXT, a TEXT, b INTEGER, d REAL) WITHOUT ROWID;
        CREATE INDEX ix ON t(category);
        INSERT INTO t VALUES('a','long shared prefix 1','one',NULL,0.5),
            ('b','long shared prefix 1',NULL,2,NULL),('c','long shared prefix 2','other',4,1.5),
            ('d','long shared prefix 3',repeat('x',8192),8,2.5);
        """);
    const string sql = "SELECT k,a,b,d FROM t INDEXED BY ix WHERE category=? ORDER BY k LIMIT 8";
    for (var pass = 0; pass < 5; ++pass)
    {
      Assert.That(Query(sql, "long shared prefix 1"), Is.EqualTo("a|one|NULL|0.5\nb|NULL|2|NULL"));
      Assert.That(Query(sql, "long shared prefix 2"), Is.EqualTo("c|other|4|1.5"));
      Assert.That(Query(sql, "long shared prefix 3"), Is.EqualTo($"d|{new string('x', 8192)}|8|2.5"));
      Assert.That(Query(sql, "long shared prefix 4"), Is.Empty);
      Assert.That(Query("SELECT k FROM t INDEXED BY ix WHERE category=? ORDER BY k LIMIT 8",
          "long shared prefix 1"), Is.EqualTo("a\nb"));
    }
    Exec("ALTER TABLE t ADD COLUMN extra INTEGER DEFAULT 22");
    Assert.That(Query("SELECT extra FROM t WHERE category='long shared prefix 1' ORDER BY k LIMIT 8"), Is.EqualTo("22\n22"));
  }

  [Test]
  public void PrimaryRangeCanResumeAfterAnUnboundedRebind()
  {
    Fill();
    using var q = Session.Prepare("SELECT id FROM t WHERE id >= 17 ORDER BY id DESC LIMIT ?");
    foreach (var limit in new[] { 50, 50, 50, -1, 50, 0, 17, 100, 100, 100, -1 })
    {
      var id = 1200;
      q.Bind(1, limit);
      while (q.Step())
        Assert.That(q.GetInt64(0), Is.EqualTo(id--));
      Assert.That(1200 - id, Is.EqualTo(limit < 0 ? 1184 : limit));
      q.Reset();
    }
  }

  [Test]
  public void OnlyMatchingBoundsDirectionColumnsAndSnapshotCanReuseAPage()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, label TEXT)");
    var layout = Database.Catalog.Tables["t"].Layout;
    var cache = new RangeCache(RangeCache.MinimumRows);
    var lower = StoreKey.From("a long common prefix 1"u8);
    var upper = StoreKey.From("a long common prefix 9"u8);
    var key = new RangeCache.Key(3, layout, false, (lower, upper), 3);
    SqlType[] types = [SqlType.Integer, SqlType.Text];
    var chunk = new DataChunk(types, 2) { Count = 2 };
    chunk.Columns[0].I64[0] = 123;
    chunk.Columns[1].Bytes[0] = BytesRef.FromString("test");
    chunk.Columns[1].SetNull(1);
    var output = new DataChunk(types, 4);
    Assert.That(cache.TryRead(key, 2, output, out _, out var bucket), Is.False);
    Assert.That(bucket, Is.Negative);
    Assert.That(cache.TryRead(key, 2, output, out _, out bucket), Is.False);
    Assert.That(bucket, Is.Not.Negative);
    cache.Add(bucket, key, chunk, default);
    chunk.Columns[0].I64[0] = 0;
    chunk.Columns[1].Bytes[0].Array[0] = 0;
    Assert.That(cache.TryRead(key, 4, output, out var last, out _), Is.True);
    Assert.That(last.IsDefault, Is.True);
    Assert.That(output.Count, Is.EqualTo(2));
    Assert.That(output.Columns[0].I64[0], Is.EqualTo(123));
    Assert.That(output.Columns[1].Bytes[0].ToUtf16(), Is.EqualTo("test"));
    Assert.That(output.Columns[1].IsNull(1), Is.True);
    foreach (var other in new[]
    {
      new RangeCache.Key(4, layout, false, (lower, upper), 3),
      new RangeCache.Key(3, layout, true, (lower, upper), 3),
      new RangeCache.Key(3, layout, false, (lower, upper), 1),
      new RangeCache.Key(3, layout, false, (lower, StoreKey.From("a long common prefix 8"u8)), 3),
    })
      Assert.That(cache.TryRead(other, 2, output, out _, out _), Is.False);
  }
}
