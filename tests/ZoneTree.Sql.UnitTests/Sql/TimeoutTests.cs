using System.Diagnostics;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>ZoneTreeSqlStatement.Timeout: each step of a statement's work has a time limit.</summary>
public sealed class TimeoutTests : SqlTestBase
{
  [Test]
  public void SchemaTimeoutReleasesOnlyANewWriterGate([Values] bool alreadyWriting)
  {
    Exec("PRAGMA write_concurrency=serialized");
    Exec(alreadyWriting ? "BEGIN IMMEDIATE" : "BEGIN");
    Session.BusyTimeout = TimeSpan.Zero;
    // Simulate an autocommit schema change that has no writer gate.
    Assert.That(Database.DdlGate.Wait(0), Is.True);
    try
    {
      Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE TABLE a(x INTEGER)")).Code,
          Is.EqualTo(ZoneTreeSqlErrorCode.Locked));
      Assert.That(Database.WriterGate.CurrentCount, Is.EqualTo(alreadyWriting ? 0 : 1));
    }
    finally
    {
      Database.DdlGate.Release();
    }
    Exec("CREATE TABLE a(x INTEGER); COMMIT");
    Assert.That(Database.WriterGate.CurrentCount, Is.EqualTo(1));
  }

  [Test]
  public void WaitingForTheWriterCannotBlockItsSchemaChange()
  {
    Exec("PRAGMA write_concurrency=serialized; BEGIN IMMEDIATE");
    Session.BusyTimeout = TimeSpan.Zero;
    using var other = Database.OpenSession();
    other.BusyTimeout = TimeSpan.Zero;
    other.BeginTransaction();
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => other.Execute("CREATE TABLE a(x INTEGER)")).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.Busy));
    Exec("CREATE TABLE b(x INTEGER); COMMIT");
    other.Execute("CREATE TABLE a(x INTEGER); COMMIT");
    Assert.That(Query("SELECT count(*) FROM a CROSS JOIN b"), Is.EqualTo("0"));
  }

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

  /// <summary>
  /// PRAGMA busy_timeout takes milliseconds as SQLite does: a negative value is 0, and an int's range bounds it.
  /// The waits it sets run as they should.
  /// </summary>
  [Test]
  public void BusyTimeoutTakesSQLitesMilliseconds()
  {
    Assert.That(Query("PRAGMA busy_timeout = 250"), Is.EqualTo("250"));
    Assert.That(Session.BusyTimeout, Is.EqualTo(TimeSpan.FromMilliseconds(250)));
    Assert.That(Query("PRAGMA busy_timeout = -20"), Is.EqualTo("0"));
    Assert.That(Session.BusyTimeout, Is.EqualTo(TimeSpan.Zero));
    Assert.That(Query("PRAGMA busy_timeout = 2147483647"), Is.EqualTo("2147483647"));
    foreach (var argument in new[] { "w20", "'20 ms'", "2147483648", "99999999999999999" })
    {
      var e = Assert.Throws<ZoneTreeSqlException>(() => Exec($"PRAGMA busy_timeout = {argument}"), argument);
      Assert.That(e.Message, Does.StartWith("invalid busy_timeout"), argument);
    }
    Assert.That(Query("PRAGMA busy_timeout"), Is.EqualTo("2147483647"));
    Assert.Throws<ArgumentOutOfRangeException>(() => Session.BusyTimeout = TimeSpan.FromMilliseconds(-1));
    Assert.Throws<ArgumentOutOfRangeException>(() => Session.BusyTimeout = TimeSpan.FromDays(25));
    // The option is brought within the range.
    using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, BusyTimeout = TimeSpan.FromSeconds(-1) }))
    using (var s = db.OpenSession())
      Assert.That(s.BusyTimeout, Is.EqualTo(TimeSpan.Zero));

    // A timeout of 0 fails a wait for the writer gate at once.
    Exec("PRAGMA busy_timeout = -20");
    Exec("PRAGMA write_concurrency = serialized");
    using var other = Database.OpenSession();
    other.Execute("BEGIN");
    other.Execute("CREATE TABLE a (x INTEGER)");
    var busy = Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE TABLE b (x INTEGER)"));
    Assert.That(busy.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Busy).Or.EqualTo(ZoneTreeSqlErrorCode.Locked));
    other.Execute("COMMIT");
    Exec("CREATE TABLE b (x INTEGER)");
  }
}
