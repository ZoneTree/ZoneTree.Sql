using ZoneTree.Sql.Storage;
using Storage = ZoneTree.Sql.Storage;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Rows written and not merged to disk yet count in row estimates and split into parallel partitions, so a table
/// just loaded is planned and scanned as one on disk would be.
/// </summary>
public sealed class FreshRowsTests
{
  const int RowCount = 200_000;

  [Test]
  public void NewTablesStartEmptyAndReopenedTablesRecoverTheLargestRowid()
  {
    var root = Path.Combine(Path.GetTempPath(), "ztsql-rowid-" + Guid.NewGuid().ToString("N"));
    try
    {
      using (var db = ZoneTreeSqlDatabase.Open(root))
      using (var s = db.OpenSession())
      {
        s.Execute("""
            BEGIN;
            CREATE TABLE a (id INTEGER PRIMARY KEY);
            INSERT INTO a SELECT value FROM generate_series(1, 10000);
            CREATE TABLE b (id INTEGER PRIMARY KEY, v TEXT);
            CREATE INDEX b_v ON b(v);
            INSERT INTO b(v) VALUES ('first');
            INSERT INTO b VALUES (80, 'explicit');
            CREATE TABLE c AS SELECT v FROM b;
            COMMIT;
            """);
        Assert.That(s.ExecuteScalar("SELECT id FROM b WHERE v = 'first'"), Is.EqualTo(1L));
        Assert.That(s.ExecuteScalar("SELECT max(rowid) FROM c"), Is.EqualTo(2L));
      }
      using (var db = ZoneTreeSqlDatabase.Open(root))
      using (var s = db.OpenSession())
      {
        s.Execute("INSERT INTO b(v) VALUES ('next'); INSERT INTO c VALUES ('next')");
        Assert.That(s.ExecuteScalar("SELECT id FROM b WHERE v = 'next'"), Is.EqualTo(81L));
        Assert.That(s.ExecuteScalar("SELECT rowid FROM c WHERE v = 'next'"), Is.EqualTo(3L));
        Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO b VALUES (80, 'duplicate')"));
      }
    }
    finally
    {
      if (Directory.Exists(root))
        Directory.Delete(root, true);
    }
  }

  static readonly string[] Queries =
  [
    "SELECT count(*), sum(v), min(v), max(v) FROM t",
    "SELECT g, count(*), sum(v), max(s) FROM t GROUP BY g ORDER BY g",
    "SELECT count(DISTINCT s), count(DISTINCT v) FROM t",
    "SELECT id, v FROM t ORDER BY v DESC, id LIMIT 20",
    "SELECT s, count(*) FROM t WHERE v > 5000 GROUP BY s ORDER BY 2 DESC, 1 LIMIT 10",
    "SELECT count(*) FROM t a JOIN t b ON a.id = b.v WHERE a.g < 10",
  ];

  static ZoneTreeSqlDatabase Open(int degree) =>
      ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, MaxDegreeOfParallelism = degree });

  static void Load(ZoneTreeSqlSession s)
  {
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, g INTEGER NOT NULL, v INTEGER NOT NULL, s TEXT NOT NULL)");
    s.Execute("CREATE INDEX t_g ON t (g)");
    s.Execute($"INSERT INTO t SELECT value, value % 97, (value * 7919) % 10007, 's' || (value % 1000) FROM generate_series(1, {RowCount})");
  }

  static (StoreKey Lower, StoreKey Upper) Range(int storageId)
  {
    var b = new KeyBuilder();
    b.WriteInt64(storageId);
    var lower = b.ToKey();
    b.AppendPrefixEnd();
    return (lower, b.ToKey());
  }

  static List<string> Rows(ZoneTreeSqlSession s, string sql)
  {
    var rows = new List<string>();
    using var q = s.Prepare(sql);
    while (q.Step())
      rows.Add(string.Join("|", Enumerable.Range(0, q.ColumnCount).Select(c => q.GetValue(c).ToString())));
    return rows;
  }

  [Test]
  public void RowsInMemoryCountAndSplit()
  {
    using var db = Open(4);
    using var s = db.OpenSession();
    Load(s);
    // Nothing merged to disk yet: every row is in a memory segment.
    var maintenance = db.Store.Tree.Maintenance.ZoneTree.Maintenance;
    Assert.That(maintenance.DiskSegment.Length + maintenance.BottomSegments.Count, Is.Zero);
    var table = db.Catalog.Tables["t"];
    foreach (var storageId in new[] { table.StorageId, table.Indexes[0].StorageId })
    {
      var (lower, upper) = Range(storageId);
      Assert.That(Storage.Segments.Count(db.Store, in lower, in upper), Is.InRange(RowCount, RowCount + 1_000));
      Assert.That(Storage.Segments.Split(db.Store, in lower, in upper, 16), Has.Count.GreaterThanOrEqualTo(12));
    }
  }

  [Test]
  public void ParallelQueriesOverRowsInMemoryMatchSerialOnes()
  {
    using var parallel = Open(4);
    using var p = parallel.OpenSession();
    Load(p);
    using var serial = Open(1);
    using var s = serial.OpenSession();
    Load(s);
    foreach (var sql in Queries)
      Assert.That(Rows(p, sql), Is.EqualTo(Rows(s, sql)), sql);
  }
}
