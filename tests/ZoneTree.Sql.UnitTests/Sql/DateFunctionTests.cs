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
}
