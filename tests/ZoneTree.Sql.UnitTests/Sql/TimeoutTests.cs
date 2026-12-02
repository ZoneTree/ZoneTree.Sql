using System.Diagnostics;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>ZoneTreeSqlStatement.Timeout: each step of a statement's work has a time limit.</summary>
public sealed class TimeoutTests : SqlTestBase
{
  static ZoneTreeSqlException TimesOut(ZoneTreeSqlStatement statement)
  {
    var watch = Stopwatch.StartNew();
    var e = Assert.Throws<ZoneTreeSqlException>(() => statement.Execute());
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(e.Message, Does.StartWith("timed out"));
    Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)));
    return e;
  }

  [Test]
  public void StopsAQueryThatRunsPastItsTimeout()
  {
    using var s = Session.Prepare("SELECT count(*) FROM generate_series(1, 9223372036854775807)");
    s.Timeout = TimeSpan.FromMilliseconds(200);
    var watch = Stopwatch.StartNew();
    var e = TimesOut(s);
    Assert.That(watch.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(200)));
    Assert.That(e.Message, Does.Contain("0.2 s"));
    // The next execution starts its own clock, and a statement without a timeout runs on.
    s.Timeout = TimeSpan.Zero;
    using var bounded = Session.Prepare("SELECT count(*) FROM generate_series(1, 1000000)");
    bounded.Timeout = TimeSpan.FromSeconds(30);
    Assert.That(bounded.Step(), Is.True);
    Assert.That(bounded.GetInt64(0), Is.EqualTo(1_000_000));
  }

  [Test]
  public void TimeBetweenRowsDoesNotCount()
  {
    using var s = Session.Prepare("SELECT value FROM generate_series(1, 5000)");
    s.Timeout = TimeSpan.FromMilliseconds(300);
    var rows = 0;
    while (s.Step())
    {
      // The caller dawdles past the timeout over every chunk.
      if (++rows % 1024 == 1)
        Thread.Sleep(400);
    }
    Assert.That(rows, Is.EqualTo(5000));
  }

  [Test]
  public void StopsIndexBuildsAndUndoesThem()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    Exec("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 300000)");
    using var s = Session.Prepare("CREATE INDEX t_v ON t(v)");
    s.Timeout = TimeSpan.FromMilliseconds(1);
    TimesOut(s);
    Assert.That(Query("SELECT count(*) FROM sqlite_schema WHERE type = 'index'"), Is.EqualTo("0"));
  }

  [Test]
  public void RejectsNegativeTimeouts()
  {
    using var s = Session.Prepare("SELECT 1");
    Assert.Throws<ArgumentOutOfRangeException>(() => s.Timeout = TimeSpan.FromSeconds(-1));
  }
}
