namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class DateFunctionTests : SqlTestBase
{
  [TestCase("datetime(0,'unixepoc')", "NULL")]
  [TestCase("datetime(0)", "-4713-11-24 12:00:00")]
  [TestCase("datetime(1721425.5)", "0001-01-01 00:00:00")]
  [TestCase("datetime(5373484.5)", "NULL")]
  [TestCase("datetime(1e100,'unixepoch')", "NULL")]
  [TestCase("datetime(-210866760000,'unixepoch')", "-4713-11-24 12:00:00")]
  [TestCase("strftime('%H:%M:%f',1237962480.001,'unixepoch')", "06:28:00.001")]
  [TestCase("strftime('%H:%M:%f',julianday('2000-01-01 06:28:00.001'))", "06:28:00.001")]
  [TestCase("datetime('9999-12-31','+01:00','weekday 1')", "NULL")]
  public void NumericDateBoundsAndRounding(string expression, string expected) =>
      Assert.That(Query("SELECT " + expression), Is.EqualTo(expected));

  [TestCase("datetime('2003-10-22','unixepoch')")]
  [TestCase("datetime('2022-01-27','julianday')")]
  [TestCase("datetime(2459607,'+1 hour','julianday')")]
  [TestCase("datetime(2459607.05,'+1 hour','unixepoch')")]
  [TestCase("datetime(0,'unixepoch','unixepoch')")]
  [TestCase("datetime('NaN')")]
  public void NumericInterpretationMustApplyDirectlyToNumericInput(string expression) =>
      Assert.That(Query("SELECT " + expression), Is.EqualTo("NULL"));

  [Test]
  public void AutomaticInterpretationAcceptsTextDatesAndNumericEpochs() =>
      Assert.That(Query("SELECT date('2001-02-03','auto'),datetime(0,'UNIXEPOCH'),date(2451545,'julianday')"),
          Is.EqualTo("2001-02-03|1970-01-01 00:00:00|2000-01-01"));

  [TestCase("2000-01-01 T 12:00:00", "2000-01-01 12:00:00")]
  [TestCase("1994-04-16 05:00:00 +08:30", "1994-04-15 20:30:00")]
  [TestCase("1994-04-16 05:00:00 -05:15", "1994-04-16 10:15:00")]
  [TestCase("1994-04-16 05:00:00     z", "1994-04-16 05:00:00")]
  [TestCase("2024-12-31 23:59:59.9999999999999", "2024-12-31 23:59:59")]
  [TestCase("2024-02-29T12:00Z", "2024-02-29 12:00:00")]
  [TestCase("2000-01-01 12:00:00.", "NULL")]
  [TestCase("2000-01-01 12:00:00+15:30", "NULL")]
  [TestCase("24:00:00", "2000-01-02 00:00:00")]
  [TestCase("25:00:00", "NULL")]
  [TestCase("0000-02-29", "0000-02-29 00:00:00")]
  public void DateFunctionsParseCalendarAndClockText(string input, string expected) =>
      Assert.That(Query("SELECT datetime(?1)", input), Is.EqualTo(expected));

  [TestCase("2024-02-31")]
  [TestCase("2023-02-29 12:00:00")]
  [TestCase("1900-02-29")]
  [TestCase("2024-04-31T12:00Z")]
  [TestCase("2000-01-01T")]
  [TestCase("2000-01-01TT12:00")]
  [TestCase("2000-01-01 T T 12:00")]
  public void InvalidDatesCannotBeNormalizedByParsingOrModifiers(string input)
  {
    Assert.That(Query("SELECT date(?1),datetime(?1,'+1 day'),julianday(?1),unixepoch(?1)", input),
        Is.EqualTo("NULL|NULL|NULL|NULL"));
  }

  [Test]
  public void ClockModifiersCanSpanAFullDay()
  {
    Assert.That(Query("SELECT date('2000-01-01','-24:00'),date('2000-01-01','+24:00:00.000')"),
        Is.EqualTo("1999-12-31|2000-01-02"));
  }

  [TestCase("date('2000-01-31','+1 month')", "2000-03-02")]
  [TestCase("date('2000-01-31','+1 month','floor')", "2000-02-29")]
  [TestCase("date('2000-02-29','+1 year')", "2001-03-01")]
  [TestCase("date('2000-01-01','+1.5 years')", "2001-07-02")]
  [TestCase("date('2003-10-22','+1.5 months')", "2003-12-07")]
  [TestCase("date('9999-12-31','+1 month')", "NULL")]
  [TestCase("date('2000-01-01','1e99 days')", "NULL")]
  [TestCase("timediff('2000-03-02','2000-01-31')", "+0000-01-00 00:00:00.000")]
  [TestCase("timediff('2000-01-31','2000-03-02')", "-0000-01-02 00:00:00.000")]
  public void CalendarShiftsPreserveOverflowAndFractionalUnits(string expression, string expected) =>
      Assert.That(Query("SELECT " + expression), Is.EqualTo(expected));

  [Test]
  public void StrftimeUsesJulianPrecisionAndRejectsUnknownConversions()
  {
    Assert.That(Query("SELECT strftime('%J','2003-10-31 12:34:56.432'),strftime('%J',2451545)"),
        Is.EqualTo("2452944.024264259|2451545"));
    Assert.That(Query("SELECT strftime('%_',0),strftime('abc%',0),strftime('%%',0)"), Is.EqualTo("NULL|NULL|%"));
  }

  [Test]
  public void UnixEpochBindsSubsecondsToRealWithoutChangingWholeSeconds()
  {
    const string t = "'1970-01-01 00:00:00.125'";
    Assert.That(Query($"SELECT typeof(unixepoch({t})),unixepoch({t}),typeof(unixepoch({t},'SUBSEC')),unixepoch({t},'subsecond')"),
        Is.EqualTo("integer|0|real|0.125"));
    Assert.That(Query($"SELECT unixepoch({t},?1)", "subsec"), Is.EqualTo("0.125"));
    Assert.That(Query("SELECT unixepoch('1969-12-31 23:59:59.875','subsec')"), Is.EqualTo("-0.125"));
    Assert.That(Query("SELECT typeof(unixepoch('subsec'))"), Is.EqualTo("real"));
  }

  [TestCase("24:01")]
  [TestCase("24:00:01")]
  [TestCase("24:00:00.001")]
  public void HourTwentyFourOnlyRepresentsMidnight(string clock) =>
      Assert.That(Query("SELECT datetime(?1),datetime('2000-01-01','+'||?1)", clock), Is.EqualTo("NULL|NULL"));
}

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class StoredDateFunctionTests(string storage) : SqlTestBase(storage)
{
  [Test]
  public void InvalidCalendarInputCannotBeStoredInATimestamp()
  {
    Exec("CREATE TABLE t(x TIMESTAMP)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES('2024-02-31 12:00:00')"));
  }

  [Test]
  public void StoredModifiersCanVaryBetweenRows()
  {
    const string t = "'1970-01-01 00:00:00.125'";
    Exec("CREATE TABLE modifiers(m TEXT); INSERT INTO modifiers VALUES('subsec'),('+0 seconds')");
    Assert.That(Query($"SELECT unixepoch({t},m) FROM modifiers ORDER BY rowid"), Is.EqualTo("0.125\n0"));
  }
}
