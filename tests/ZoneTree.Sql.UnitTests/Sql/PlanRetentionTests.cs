namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// A statement keeps its plan between executions, so it runs again without planning and reuses the plan's
/// batches, unless the plan's batches take more than PlanBufferLimit, as a join of dozens of tables' do: such a
/// plan goes when an execution ends, so statements kept for later (in the session's caches or a server's) do not
/// hold that memory, and the next execution plans again.
/// </summary>
public sealed class PlanRetentionTests
{
  static ZoneTreeSqlDatabase Open(long? limit = null)
  {
    var options = new ZoneTreeSqlOptions { InMemory = true };
    if (limit is { } bytes)
      options.PlanBufferLimit = bytes;
    var db = ZoneTreeSqlDatabase.Open(options);
    using var session = db.OpenSession();
    session.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, grp INTEGER, name TEXT)");
    session.Execute("CREATE TABLE u (id INTEGER PRIMARY KEY, tid INTEGER, note TEXT)");
    session.Execute("INSERT INTO t SELECT value, value % 7, 'name ' || value FROM generate_series(1, 3000)");
    session.Execute("INSERT INTO u SELECT value, value % 3000 + 1, 'note ' || value FROM generate_series(1, 3000)");
    for (var i = 0; i < 24; ++i)
    {
      session.Execute($"CREATE TABLE j{i} (a INTEGER, b INTEGER, c TEXT, d TEXT, e REAL, f INTEGER, g TEXT, h REAL)");
      session.Execute($"INSERT INTO j{i} SELECT value, value + 1, 'c', 'd', 0.5, value, 'g', 1.5 FROM generate_series(1, 4)");
    }
    return db;
  }

  /// <summary>A join of 24 tables of 8 columns: its operators' batches take about 70 MiB once it has run.</summary>
  static string WideJoin(int variant)
  {
    var tables = string.Join(", ", Enumerable.Range(0, 24).Select(i => $"j{i}"));
    var joins = string.Join(" AND ", Enumerable.Range(1, 23).Select(i => $"j{i}.a = j{i - 1}.a"));
    return $"SELECT * FROM {tables} WHERE {joins} AND j0.a > {variant}";
  }

  /// <summary>Runs a statement to its end; returns the rows, and whether it held a plan once they were read.</summary>
  static (long Rows, bool HoldsPlan) Run(ZoneTreeSqlStatement statement)
  {
    statement.Reset();
    long rows = 0;
    while (statement.Step())
      ++rows;
    return (rows, statement.HoldsPlan);
  }

  static readonly string[] Ordinary =
  [
    "SELECT name FROM t WHERE id = ?1",
    "SELECT id, name FROM t WHERE id > ?1 ORDER BY name",
    "SELECT grp, count(*) FROM t WHERE id > ?1 GROUP BY grp",
    "SELECT t.name, u.note FROM t JOIN u ON u.tid = t.id WHERE t.id < ?1",
    "SELECT name FROM t WHERE id IN (SELECT tid FROM u WHERE id > ?1)",
    "SELECT DISTINCT grp FROM t WHERE id > ?1",
    "SELECT id, row_number() OVER (ORDER BY name) FROM t WHERE id > ?1",
  ];

  [Test]
  public void TheLimitIs16MiBByDefault()
  {
    Assert.That(new ZoneTreeSqlOptions().PlanBufferLimit, Is.EqualTo(16L << 20));
    Assert.Throws<ArgumentOutOfRangeException>(() => ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, PlanBufferLimit = -1 }));
  }

  [Test]
  public void PlansWithinTheLimitStayWithTheirStatements()
  {
    using var db = Open();
    using var session = db.OpenSession();
    foreach (var sql in Ordinary)
    {
      using var statement = session.Prepare(sql);
      statement.Bind(1, 2990L);
      var first = Run(statement);
      Assert.That(first.HoldsPlan, Is.True, sql);
      Assert.That(Run(statement), Is.EqualTo(first), sql);
    }
    using var insert = session.Prepare("INSERT INTO u SELECT id + 10000, grp, name FROM t WHERE id > ?1 ORDER BY name");
    insert.Bind(1, 2990L);
    Assert.That(insert.Execute(), Is.EqualTo(10));
    Assert.That(insert.HoldsPlan, Is.True);
  }

  [Test]
  public void APlanPastTheLimitGoesWhenItsExecutionEnds()
  {
    using (var db = Open())
    {
      using var session = db.OpenSession();
      using var wide = session.Prepare(WideJoin(0));
      var first = Run(wide);
      Assert.That(first, Is.EqualTo((4L, false)), "Past the default limit.");
      Assert.That(wide.ColumnCount, Is.EqualTo(24 * 8), "Its columns stay readable.");
      Assert.That(wide.GetName(0), Is.EqualTo("a"));
      Assert.That(Run(wide), Is.EqualTo(first), "It runs again, planning again.");
    }
    using (var db = Open(limit: 0))
    {
      using var session = db.OpenSession();
      using var wide = session.Prepare(WideJoin(0));
      Assert.That(Run(wide), Is.EqualTo((4L, true)), "Zero keeps every plan.");
    }
    using (var db = Open(limit: 1))
    {
      // Past a limit of one byte, every plan goes: each runs again as before.
      using var session = db.OpenSession();
      foreach (var sql in Ordinary)
      {
        using var statement = session.Prepare(sql);
        statement.Bind(1, 2990L);
        var first = Run(statement);
        Assert.That(first.HoldsPlan, Is.False, sql);
        Assert.That(statement.GetName(0), Is.Not.Empty, sql);
        Assert.That(Run(statement), Is.EqualTo(first), sql);
      }
      // Ended early, by Reset, the plan goes too; it holds one while the rows come.
      using var sorted = session.Prepare("SELECT id FROM t ORDER BY name");
      Assert.That(sorted.Step(), Is.True);
      Assert.That(sorted.HoldsPlan, Is.True);
      sorted.Reset();
      Assert.That(sorted.HoldsPlan, Is.False);
      Assert.That(sorted.GetName(0), Is.EqualTo("id"));
      Assert.That(sorted.HoldsPlan, Is.False, "Unchanged metadata should not recreate a released plan.");
    }
  }

  [Test]
  public void StatementsKeptForLaterHoldTheirTextsNotTheirBatches()
  {
    using var db = Open();
    using var session = db.OpenSession();
    long Heap()
    {
      GC.Collect();
      GC.WaitForPendingFinalizers();
      GC.Collect();
      return GC.GetTotalMemory(true);
    }
    // Wide joins kept after their executions, as a server keeps a session's statements.
    var kept = new List<ZoneTreeSqlStatement>();
    var before = Heap();
    for (var n = 0; n < 40; ++n)
    {
      var statement = session.Prepare(WideJoin(n % 3));
      while (statement.Step())
      {
      }
      kept.Add(statement);
    }
    var grown = Heap() - before;
    Assert.That(grown, Is.LessThan(128L << 20), $"40 kept 24-table joins hold {grown >> 20} MiB");
    foreach (var statement in kept)
      statement.Dispose();
  }
}
