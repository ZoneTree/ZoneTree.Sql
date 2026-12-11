using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>Error codes a remote client raises, and syntax errors rebuilt from their parts.</summary>
public sealed class ErrorCodeTests
{
  [TestCase(ZoneTreeSqlErrorCode.Perm, 3, false)]
  [TestCase(ZoneTreeSqlErrorCode.Protocol, 15, false)]
  [TestCase(ZoneTreeSqlErrorCode.Auth, 23, false)]
  [TestCase(ZoneTreeSqlErrorCode.Connection, 1000, true)]
  [TestCase(ZoneTreeSqlErrorCode.Busy, 5, true)]
  [TestCase(ZoneTreeSqlErrorCode.Locked, 6, true)]
  [TestCase(ZoneTreeSqlErrorCode.Schema, 17, true)]
  [TestCase(ZoneTreeSqlErrorCode.Error, 1, false)]
  [TestCase(ZoneTreeSqlErrorCode.Interrupt, 9, false)]
  public void CodesHaveSQLiteNumbersAndTellWhetherARetryMaySucceed(ZoneTreeSqlErrorCode code, int number, bool transient)
  {
    var e = new ZoneTreeSqlException(code, "message");
    Assert.That((int)code, Is.EqualTo(number));
    Assert.That(e.ErrorCode, Is.EqualTo(number));
    Assert.That(e.IsTransient, Is.EqualTo(transient));
  }

  [Test]
  public void ACodeThatIsNotSQLitesCollidesWithNoneOfIts()
  {
    // SQLite's primary result codes, and the primary code in the low byte of its extended codes.
    static bool SQLites(int code) => code is >= 0 and <= 28 or 100 or 101;
    foreach (var code in Enum.GetValues<ZoneTreeSqlErrorCode>())
    {
      if (code == ZoneTreeSqlErrorCode.Connection)
        Assert.That(SQLites((int)code) || SQLites((int)code & 0xFF), Is.False, $"{code}");
      else
        Assert.That(SQLites((int)code), Is.True, $"{code}");
    }
  }

  [TestCase("SELEC 1")]
  [TestCase("SELECT 1;\n  SELECT (1 +")]
  [TestCase("SELECT 'unterminated")]
  [TestCase("CREATE TABLE t (id INTEGER PRIMARY KEY,\n\n  v TEXT NOT)")]
  public void ASyntaxErrorIsRebuiltFromItsReasonAndLocation(string sql)
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    var e = Assert.Throws<SqlSyntaxException>(() => session.Execute(sql));
    Assert.That(e.Reason, Is.Not.Empty);
    Assert.That(e.Reason, Does.Not.Contain("(line "));
    Assert.That(e.Message, Is.EqualTo($"{e.Reason} (line {e.Line}, column {e.Column})"));

    // What a client receives from a server: the reason, the position, the line and the column.
    var rebuilt = new SqlSyntaxException(e.Reason, e.Position, e.Line, e.Column);
    Assert.That(rebuilt.Message, Is.EqualTo(e.Message));
    Assert.That((rebuilt.Reason, rebuilt.Position, rebuilt.Line, rebuilt.Column), Is.EqualTo((e.Reason, e.Position, e.Line, e.Column)));
    Assert.That((rebuilt.Code, rebuilt.ErrorCode, rebuilt.IsTransient), Is.EqualTo((e.Code, e.ErrorCode, e.IsTransient)));
  }
}
