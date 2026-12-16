namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// date(), time() and datetime(), and CURRENT_DATE, CURRENT_TIME and CURRENT_TIMESTAMP, return TEXT as in
/// SQLite. Beside a DATE, TIME or TIMESTAMP the text takes the type it spells, as a literal adapts: in a
/// column default, an INSERT, a comparison, BETWEEN, IN, CASE and COALESCE (docs/differences.md).
/// </summary>
public sealed class DateTimeTypingTests : SqlTestBase
{
  [Test]
  public void UnixSecondsOutsideTimestampRangeFailAsSqlErrorsAndUndoTheStatement()
  {
    Assert.That(Query("SELECT CAST(-62135596800 AS TIMESTAMP), CAST(253402300799 AS TIMESTAMP)"),
        Is.EqualTo("0001-01-01 00:00:00|9999-12-31 23:59:59"));
    var low = Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT CAST(-62135596801 AS TIMESTAMP)"));
    Assert.That(low.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Range));
    Exec("CREATE TABLE t(s INTEGER, ts TIMESTAMP); INSERT INTO t(s) VALUES(0),(253402300800); BEGIN");
    var high = Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE t SET ts=CAST(s AS TIMESTAMP)"));
    Assert.That(high.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Range));
    Exec("COMMIT");
    Assert.That(Query("SELECT count(ts) FROM t"), Is.EqualTo("0"));
  }

  [Test]
  public void TemporalTextRoundTripsEveryTickWithoutPaddingWholeSecondsOrMilliseconds()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, tm TIME, ts TIMESTAMP);
        INSERT INTO t VALUES(1,'12:34:56.0000001','2024-01-02 12:34:56.1234567'),
                            (2,'12:34:56','2024-01-02 12:34:56.123');
        CREATE TABLE exported(id INTEGER, tm TEXT, ts TEXT);
        INSERT INTO exported SELECT id, tm, CAST(ts AS TEXT) FROM t;
        """);
    Assert.That(Query("SELECT tm,ts FROM exported ORDER BY id"),
        Is.EqualTo("12:34:56.0000001|2024-01-02 12:34:56.1234567\n12:34:56|2024-01-02 12:34:56.123"));
    Assert.That(Query("SELECT count(*) FROM t JOIN exported e USING(id) WHERE t.tm=CAST(e.tm AS TIME) AND t.ts=CAST(e.ts AS TIMESTAMP)"),
        Is.EqualTo("2"));
  }

  [Test]
  public void OffsetConversionMustStayWithinTheUtcTimestampRange()
  {
    Exec("""
        CREATE TABLE t(ts TIMESTAMP);
        INSERT INTO t VALUES('0001-01-01T02:00:00.0000001+02:00'),('9999-12-31 22:59:59.9999999-01:00');
        """);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES('2024-01-01'),('0001-01-01 00:01:00+02:00')"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(?1)", "0001-01-01T01:59:59.9999999+02:00"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT CAST('9999-12-31T23:00:00-01:00' AS TIMESTAMP)"));
    Assert.That(Query("SELECT ts FROM t ORDER BY ts"), Is.EqualTo("0001-01-01 00:00:00.0000001\n9999-12-31 23:59:59.9999999"));
  }

  [Test]
  public void TimestampInsertsAcceptMixedFormatsAndCheckCalendarDates()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, ts TIMESTAMP)");
    Exec("INSERT INTO t VALUES (1, '2024-02-29')");
    Exec("INSERT INTO t VALUES (2, '2024-02-29 12:34:56.000')");
    Exec("INSERT INTO t VALUES (3, '2024-02-29T12:34:56.123')");
    Exec("INSERT INTO t VALUES (4, '2024-02-29T14:34:56.123+02:00')");
    Exec("INSERT INTO t VALUES (5, '2024-02-29 12:34')");
    Assert.That(() => Exec("INSERT INTO t VALUES (6, '2023-02-29 12:34:56')"), Throws.InstanceOf<ZoneTreeSqlException>());
    Assert.That(Query("SELECT ts FROM t ORDER BY id"), Is.EqualTo(
        "2024-02-29 00:00:00\n2024-02-29 12:34:56\n2024-02-29 12:34:56.123\n2024-02-29 12:34:56.123\n2024-02-29 12:34:00"));
  }

  [Test]
  public void TheCurrentTimeDefaultsADateTimeOrTimestampColumn()
  {
    Exec("""
        CREATE TABLE events (
          id INTEGER PRIMARY KEY,
          created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
          day DATE NOT NULL DEFAULT CURRENT_DATE,
          at TIME DEFAULT CURRENT_TIME)
        """);
    Exec("INSERT INTO events (id) VALUES (1)");
    Assert.That(Query("SELECT typeof(created_at), typeof(day), typeof(at) FROM events"), Is.EqualTo("timestamp|date|time"));
    Assert.That(Query("SELECT created_at > datetime('now', '-1 minute') AND created_at <= datetime('now'), day = date('now') FROM events"),
        Is.EqualTo("1|1"));
  }

  [Test]
  public void TheFunctionsStoreIntoDateAndTimestampColumns()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, d DATE, ts TIMESTAMP)");
    Exec("INSERT INTO t VALUES (1, date('2026-03-01', '+1 month'), datetime('2026-03-01 10:30:00', '+1 day'))");
    Exec("INSERT INTO t VALUES (2, date('2026-05-01'), date('2026-05-01'))");
    Assert.That(Query("SELECT d, ts, typeof(d), typeof(ts) FROM t ORDER BY id"),
        Is.EqualTo("2026-04-01|2026-03-02 10:30:00|date|timestamp\n2026-05-01|2026-05-01 00:00:00|date|timestamp"));
    Assert.That(() => Exec("INSERT INTO t VALUES (3, datetime('2026-01-01 10:00:00'), NULL)"),
        Throws.InstanceOf<ZoneTreeSqlException>().With.Message.Contains("TIMESTAMP where DATE is expected"));
  }

  [Test]
  public void TheFunctionsCompareWithDateAndTimestampColumns()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, d DATE, ts TIMESTAMP)");
    Exec("INSERT INTO t VALUES (1, '2026-01-01', '2026-01-01 08:00:00'), (2, '2026-02-01', '2026-02-01 08:00:00')");
    Assert.That(Query("SELECT id FROM t WHERE d >= date('2026-01-15')"), Is.EqualTo("2"));
    Assert.That(Query("SELECT id FROM t WHERE date('2026-01-15') > d"), Is.EqualTo("1"));
    Assert.That(Query("SELECT id FROM t WHERE ts < datetime('2026-01-01 09:00:00')"), Is.EqualTo("1"));
    // A DATE beside timestamp text compares as TIMESTAMP, as a DATE beside a TIMESTAMP does.
    Assert.That(Query("SELECT id FROM t WHERE d < datetime('2026-01-01 00:00:01')"), Is.EqualTo("1"));
    Assert.That(Query("SELECT id FROM t WHERE ts > date('2026-01-15')"), Is.EqualTo("2"));
    Assert.That(Query("SELECT id FROM t WHERE d BETWEEN '2026-01-15' AND date('2026-02-01')"), Is.EqualTo("2"));
    Assert.That(Query("SELECT id FROM t WHERE d IN (date('2026-01-01'), '2026-03-01')"), Is.EqualTo("1"));
    Assert.That(Query("SELECT id FROM t WHERE date('2026-02-01') IN (d)"), Is.EqualTo("2"));
    Assert.That(Query("SELECT CASE d WHEN date('2026-02-01') THEN 'feb' ELSE 'other' END FROM t ORDER BY id"), Is.EqualTo("other\nfeb"));
    Assert.That(Query("SELECT count(*) FROM t WHERE d <= CURRENT_DATE AND ts < CURRENT_TIMESTAMP"), Is.EqualTo("2"));
  }

  [Test]
  public void CaseAndCoalesceTakeTheDateType()
  {
    Exec("CREATE TABLE t (d DATE, ts TIMESTAMP)");
    Exec("INSERT INTO t VALUES (NULL, '2026-01-01 08:00:00')");
    Assert.That(Query("SELECT COALESCE(d, date('2026-01-01')), typeof(COALESCE(d, date('2026-01-01'))) FROM t"), Is.EqualTo("2026-01-01|date"));
    Assert.That(Query("SELECT typeof(IFNULL(d, CURRENT_DATE)), typeof(max(ts, datetime('2026-01-01'))) FROM t"), Is.EqualTo("date|timestamp"));
    Assert.That(Query("SELECT typeof(CASE WHEN d IS NULL THEN date('2026-01-01') ELSE d END) FROM t"), Is.EqualTo("date"));
    Assert.That(Query("SELECT CASE WHEN d IS NULL THEN date('2026-01-01') ELSE ts END, typeof(CASE WHEN d IS NULL THEN ts ELSE d END) FROM t"),
        Is.EqualTo("2026-01-01 00:00:00|timestamp"));
  }

  [Test]
  public void TextStaysText()
  {
    Assert.That(Query("SELECT typeof(CURRENT_DATE), typeof(CURRENT_TIMESTAMP), typeof(date('now')), typeof(COALESCE(NULL, date('now')))"),
        Is.EqualTo("text|text|text|text"));
    Exec("CREATE TABLE log (id INTEGER PRIMARY KEY, created TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP)");
    Exec("INSERT INTO log (id) VALUES (1)");
    Assert.That(Query("SELECT typeof(created), length(created), created < datetime('now', '+1 minute') FROM log"), Is.EqualTo("text|19|1"));
  }

  [Test]
  public void TheFunctionsBoundAnIndexSeek()
  {
    // 'now' is the statement's time, so the date and time functions give one value for the whole
    // statement and can bound a seek, as in SQLite; random() cannot.
    Exec("CREATE TABLE e (id INTEGER PRIMARY KEY, day DATE NOT NULL, at TEXT NOT NULL, n INTEGER NOT NULL)");
    Exec("CREATE INDEX e_day ON e (day)");
    Exec("CREATE INDEX e_at ON e (at)");
    Exec("CREATE INDEX e_n ON e (n)");
    Exec("INSERT INTO e SELECT value, date('2026-06-01', '-' || value || ' days'), datetime('2026-06-01 12:00:00', '-' || value || ' hours'), value FROM generate_series(1, 2000)");
    Exec("ANALYZE");
    Assert.That(Query("EXPLAIN QUERY PLAN SELECT count(*) FROM e WHERE day >= date('now', '-7 days')"), Does.Contain("SEARCH e USING COVERING INDEX e_day"));
    Assert.That(Query("EXPLAIN QUERY PLAN SELECT count(*) FROM e WHERE at > datetime('now', '-1 day')"), Does.Contain("SEARCH e USING COVERING INDEX e_at"));
    Assert.That(Query("EXPLAIN QUERY PLAN SELECT count(*) FROM e WHERE day = CURRENT_DATE"), Does.Contain("SEARCH e USING COVERING INDEX e_day"));
    Assert.That(Query("EXPLAIN QUERY PLAN SELECT count(*) FROM e WHERE n = abs(random() % 10)"), Does.Not.Contain("SEARCH"));
    Assert.That(Query("SELECT count(*) FROM e WHERE day >= date('2026-06-01', '-7 days')"), Is.EqualTo("7"));
    Assert.That(Query("SELECT count(*) FROM e WHERE at > datetime('2026-06-01 12:00:00', '-1 day')"), Is.EqualTo("23"));
  }

  [Test]
  public void OtherTypesStillNeedACast()
  {
    Exec("CREATE TABLE t (n INTEGER, at TIME)");
    Assert.That(() => Query("SELECT * FROM t WHERE n = date('now')"),
        Throws.InstanceOf<ZoneTreeSqlException>().With.Message.Contains("cannot compare INTEGER with TEXT"));
    Assert.That(() => Query("SELECT * FROM t WHERE at = CURRENT_DATE"),
        Throws.InstanceOf<ZoneTreeSqlException>().With.Message.Contains("cannot compare TIME with DATE"));
  }
}
