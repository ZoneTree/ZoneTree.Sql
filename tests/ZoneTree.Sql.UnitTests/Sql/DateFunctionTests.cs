namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class DateFunctionTests(string storage) : SqlTestBase(storage)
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
}
