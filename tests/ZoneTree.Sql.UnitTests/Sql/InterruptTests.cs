using System.Diagnostics;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>ZoneTreeSqlSession.Interrupt stops a running statement from another thread.</summary>
public sealed class InterruptTests : SqlTestBase
{
  /// <summary>
  /// Runs a statement on another thread and interrupts it until it ends. An interrupt that
  /// comes before the statement starts does not stop it, so one call alone could miss.
  /// </summary>
  static ZoneTreeSqlException RunInterrupted(ZoneTreeSqlSession session, Action<ZoneTreeSqlSession> body)
  {
    var task = Task.Run(() => body(session));
    var watch = Stopwatch.StartNew();
    while (!task.IsCompleted)
    {
      Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "the statement did not stop");
      session.Interrupt();
      ((IAsyncResult)task).AsyncWaitHandle.WaitOne(20);
    }
    var e = Assert.Throws<AggregateException>(task.Wait).InnerException as ZoneTreeSqlException;
    Assert.That(e, Is.Not.Null);
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(e.Message, Is.EqualTo("interrupted"));
    return e;
  }

  void CreateRows(int count)
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, k INTEGER, v TEXT)");
    Exec("INSERT INTO t SELECT value, 1, 'v' || value FROM generate_series(1, ?)", count);
  }

  // Each runs for hours unless interrupted.
  [TestCase("SELECT count(*) FROM t a, t b, t c", TestName = "Nested loop join")]
  [TestCase("SELECT count(*) FROM t a JOIN t b ON a.k = b.k JOIN t c ON b.k = c.k", TestName = "Hash join of equal keys")]
  [TestCase("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT count(*) FROM c", TestName = "Endless recursive CTE")]
  [TestCase("SELECT count(*) FROM generate_series(1, 9223372036854775807)", TestName = "Endless generate_series")]
  [TestCase("WITH m AS MATERIALIZED (SELECT id FROM t) SELECT count(*) FROM t a WHERE (SELECT count(*) FROM m, m AS n WHERE m.id <> a.id) >= 0", TestName = "Correlated subquery over a CTE")]
  public void StopsALongQuery(string sql)
  {
    CreateRows(2000);
    RunInterrupted(Session, s => s.ExecuteScalar(sql));
    // The session goes on.
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("2000"));
  }

  [Test]
  public void StopsALongWriteAndUndoesItInsideATransaction()
  {
    CreateRows(2000);
    Exec("CREATE TABLE copy (x INTEGER)");
    Exec("BEGIN");
    Exec("INSERT INTO copy VALUES (-1)");
    RunInterrupted(Session, s => s.Execute("INSERT INTO copy SELECT a.id FROM t a, t b, t c"));
    Assert.That(Session.InTransaction, Is.True);
    Exec("COMMIT");
    Assert.That(Query("SELECT x FROM copy"), Is.EqualTo("-1"));
  }

  [Test]
  public void StopsAnAutocommitWriteWithNothingWritten()
  {
    CreateRows(2000);
    Exec("CREATE TABLE copy (x INTEGER)");
    RunInterrupted(Session, s => s.Execute("INSERT INTO copy SELECT a.id FROM t a, t b, t c"));
    Assert.That(Query("SELECT count(*) FROM copy"), Is.EqualTo("0"));
  }

  [Test]
  public void StopsAStatementBetweenItsRows()
  {
    using var s = Session.Prepare("SELECT value FROM generate_series(1, 100000000)");
    Assert.That(s.Step(), Is.True);
    Session.Interrupt();
    var rows = 1;
    var e = Assert.Throws<ZoneTreeSqlException>(() =>
    {
      while (s.Step())
        ++rows;
    });
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(rows, Is.LessThanOrEqualTo(2048), "the next chunk stops");
  }

  [TestCase("ROWS 512 PRECEDING", 512)]
  [TestCase("ROWS UNBOUNDED PRECEDING EXCLUDE CURRENT ROW", 512)]
  [TestCase("ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING", 8192)]
  [TestCase("ROWS CURRENT ROW", 1)]
  public void WindowAggregateStopsDuringFrameEvaluation(string frame, int rows)
  {
    Session.MaxDegreeOfParallelism = 1;
    var steps = 0;
    Database.CreateAggregate<long>("interrupting_count", 1, SqlType.Integer, () => 0,
        (n, _) =>
        {
          if (++steps == 1)
            Session.Interrupt();
          return n + 1;
        }, SqlValue.Integer);
    var error = Assert.Throws<ZoneTreeSqlException>(() => Query($"""
        SELECT interrupting_count(value) OVER (ORDER BY value {frame}) FROM generate_series(1,{rows})
        """));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(steps, Is.InRange(1, 2048));
    Assert.That(Query("SELECT 1"), Is.EqualTo("1"));
  }

  [Test]
  public void InterruptWhileIdleDoesNotStopTheNextStatement()
  {
    Session.Interrupt();
    Assert.That(Query("SELECT count(*) FROM generate_series(1, 100000)"), Is.EqualTo("100000"));
    using var s = Session.Prepare("SELECT value FROM generate_series(1, 100000)");
    Session.Interrupt();
    var rows = 0;
    while (s.Step())
      ++rows;
    Assert.That(rows, Is.EqualTo(100000), "the interrupt came before the statement started");
  }

  [Test]
  public void StopsIndexBuildAndAnalyze()
  {
    // In parallel, the scans of a large table stop at the interrupt too.
    CreateRows(300_000);
    RunInterrupted(Session, s =>
    {
      while (true)
      {
        s.Execute("CREATE INDEX t_v ON t(v)");
        s.Execute("DROP INDEX t_v");
      }
    });
    // Only CREATE INDEX checks, and its transaction rolled back.
    Assert.That(Query("SELECT count(*) FROM sqlite_schema WHERE type = 'index'"), Is.EqualTo("0"));
    RunInterrupted(Session, s =>
    {
      while (true)
        s.Execute("ANALYZE");
    });
  }
}
