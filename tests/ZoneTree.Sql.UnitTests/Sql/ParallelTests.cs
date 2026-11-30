using System.Globalization;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Runs aggregates with scans forced into partitions and compares them with serial runs
/// over the same data.
/// </summary>
public sealed class ParallelAggregateTests
{
  static readonly string[] Queries =
  [
    "SELECT count(*), count(v), sum(v), avg(v), min(v), max(v), total(r), sum(r), avg(r), min(r), max(r) FROM t",
    "SELECT min(s), max(s), min(s COLLATE NOCASE), count(DISTINCT s), count(DISTINCT s COLLATE NOCASE) FROM t",
    "SELECT g, count(*), sum(v), avg(r), max(s) FROM t GROUP BY g",
    "SELECT s COLLATE NOCASE, count(*) FROM t GROUP BY s COLLATE NOCASE",
    "SELECT g, v % 7, count(DISTINCT s), sum(r) FROM t GROUP BY g, v % 7",
    "SELECT g, count(*) FILTER (WHERE v > 50), sum(v) FILTER (WHERE s LIKE 'a%') FROM t GROUP BY g",
    "SELECT g, count(*) FROM t WHERE v BETWEEN 10 AND 900 GROUP BY g HAVING count(*) > 3",
    "SELECT count(*), sum(v) FROM t WHERE id > 100 AND id <= 1500",
    "SELECT count(*), max(v) FROM t WHERE v < 0",
    "SELECT g, count(*) FROM t WHERE v < 0 GROUP BY g",
    "SELECT d, count(*), sum(v) FROM t GROUP BY d",
    "SELECT any_value(g) IS NOT NULL, count(DISTINCT g) FROM t",
    "SELECT MAX(+70) - 96, min(7), sum(2), count(3), avg(1.5) FROM t WHERE NOT v + g IS NULL",
    "SELECT g, MAX(+70), sum(2) FROM t GROUP BY g",
  ];

  static ZoneSqlDatabase Open(bool parallel) => ZoneSqlDatabase.Open(new ZoneSqlOptions
  {
    InMemory = true,
    MaxDegreeOfParallelism = parallel ? 4 : 1,
    ForceParallelPartitions = parallel ? 7 : 0,
  });

  static void Fill(ZoneSqlSession s)
  {
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, g INTEGER, v INTEGER, r REAL, s TEXT, d DECIMAL)");
    var random = new Random(5);
    var words = new[] { "apple", "Apple", "APPLE", "banana", "cherry", "avocado", "Banana" };
    s.Execute("BEGIN");
    for (var i = 1; i <= 2000; ++i)
    {
      object g = random.Next(10) == 0 ? null : random.Next(12);
      object v = random.Next(15) == 0 ? null : random.Next(1000);
      object r = random.Next(15) == 0 ? null : random.NextDouble() * 100 - 20;
      object w = random.Next(20) == 0 ? null : words[random.Next(words.Length)] + random.Next(3);
      object d = random.Next(9) == 0 ? null : (decimal)random.Next(100) / 4;
      s.Execute("INSERT INTO t VALUES (?, ?, ?, ?, ?, ?)", i, g, v, r, w, d);
    }
    s.Execute("COMMIT");
  }

  static readonly string[] SortQueries =
  [
    "SELECT id, g, v FROM t ORDER BY g",
    "SELECT id, v, r FROM t ORDER BY v DESC, r",
    "SELECT id, s FROM t ORDER BY s COLLATE NOCASE NULLS LAST, id DESC",
    "SELECT id, g FROM t ORDER BY g NULLS FIRST LIMIT 30",
    "SELECT id, v FROM t ORDER BY v LIMIT 25 OFFSET 40",
    "SELECT id, r FROM t WHERE v > 100 ORDER BY r DESC LIMIT 10",
    "SELECT id, v % 10 AS m FROM t WHERE id <= 1500 ORDER BY m, v",
    "SELECT id FROM t ORDER BY g LIMIT 0",
    "SELECT id FROM t ORDER BY d LIMIT 5 OFFSET 5000",
  ];

  static List<string> Rows(ZoneSqlSession s, string sql, bool sort = true)
  {
    var rows = new List<string>();
    using var q = s.Prepare(sql);
    while (q.Step())
    {
      var cells = new string[q.ColumnCount];
      for (var c = 0; c < cells.Length; ++c)
      {
        var v = q.GetValue(c);
        // Parallel sums add in another order: compare reals to 9 significant digits.
        cells[c] = v.IsNull ? "NULL" : v.Type == Types.SqlType.Real ? v.Double.ToString("G9", CultureInfo.InvariantCulture) : v.ToString();
      }
      rows.Add(string.Join("|", cells));
    }
    if (sort)
      rows.Sort(StringComparer.Ordinal);
    return rows;
  }

  [Test]
  public void ParallelSortsMatchSerialIncludingTies()
  {
    using var serialDb = Open(false);
    using var parallelDb = Open(true);
    using var serial = serialDb.OpenSession();
    using var parallel = parallelDb.OpenSession();
    Fill(serial);
    Fill(parallel);
    foreach (var sql in SortQueries)
      Assert.That(Rows(parallel, sql, sort: false), Is.EqualTo(Rows(serial, sql, sort: false)), sql);
  }

  [Test]
  public void ParallelAggregatesMatchSerial()
  {
    using var serialDb = Open(false);
    using var parallelDb = Open(true);
    using var serial = serialDb.OpenSession();
    using var parallel = parallelDb.OpenSession();
    Fill(serial);
    Fill(parallel);
    foreach (var sql in Queries)
      Assert.That(Rows(parallel, sql), Is.EqualTo(Rows(serial, sql)), sql);
  }

  [Test]
  public void WritingTransactionsAggregateSerially()
  {
    using var db = Open(true);
    using var s = db.OpenSession();
    Fill(s);
    s.Execute("BEGIN");
    s.Execute("INSERT INTO t (id, g, v) VALUES (5000, 1, 7)");
    Assert.That(Rows(s, "SELECT count(*) FROM t"), Is.EqualTo(new[] { "2001" }));
    s.Execute("ROLLBACK");
    Assert.That(Rows(s, "SELECT count(*) FROM t"), Is.EqualTo(new[] { "2000" }));
  }

  [Test]
  public void EmptyTable()
  {
    using var db = Open(true);
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE e (id INTEGER PRIMARY KEY, v INTEGER)");
    Assert.That(Rows(s, "SELECT count(*), sum(v) FROM e"), Is.EqualTo(new[] { "0|NULL" }));
    Assert.That(Rows(s, "SELECT v, count(*) FROM e GROUP BY v"), Is.Empty);
  }
}
