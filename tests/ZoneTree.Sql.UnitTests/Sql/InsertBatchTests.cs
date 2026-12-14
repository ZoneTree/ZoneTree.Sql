using ZoneTree.Sql.Execution;

namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class InsertBatchTests
{
  [Test]
  public void SignedFirstRowAndExactDecimalsUseThePreparedStatement()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    session.Execute("CREATE TABLE t(i INTEGER, d NUMERIC, r REAL); BEGIN");
    using var batch = new InsertBatch();
    for (var i = 0; i < 40; ++i)
      batch.Add(i % 2 == 0
          ? "INSERT INTO t VALUES(-9223372036854775808, - 123456789012345.6789, +1.25e-2);"
          : "INSERT INTO t VALUES(+42, +1234567890123456789e-4, - 1.25E+2);");

    using var statement = batch.Prepare(session);
    Assert.That(statement, Is.Not.Null);
    for (var i = 0; i < batch.Count; ++i)
    {
      Assert.That(batch.TryBind(i, statement), Is.True);
      if (i > 0)
        Assert.That(batch.Rows[i].Syntax, Is.Null, "Only the first row needs the parser.");
      statement.Execute();
    }
    Assert.That(session.ExecuteScalar("SELECT count(*) FROM t WHERE i=? AND d=? AND r=?",
        long.MinValue, -123456789012345.6789m, 0.0125), Is.EqualTo(20));
    Assert.That(session.ExecuteScalar("SELECT count(*) FROM t WHERE i=? AND d=? AND r=?",
        42L, 123456789012345.6789m, -125.0), Is.EqualTo(20));
  }

  [Test]
  public void StreamKeepsFallbackSyntaxAcrossBatchesWithoutTreatingExpressionsAsLiterals()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    session.Execute("CREATE TABLE t(i INTEGER); BEGIN");
    using var batch = new InsertBatch();
    for (var pass = 0; pass < 2; ++pass)
    {
      for (var i = 0; i < 40; ++i)
        batch.Add(i switch
        {
          1 => "INSERT INTO t VALUES(-2 + 5);",
          2 => "INSERT INTO t VALUES(- -4);",
          3 => "INSERT INTO t VALUES(5),(6);",
          4 => "INSERT INTO t VALUES(7) RETURNING i;",
          5 => "INSERT INTO t VALUES(-0xA);",
          6 => "INSERT INTO t VALUES(8); COMMIT;",
          _ => "INSERT INTO t VALUES(-1);"
        });
      var statement = batch.PrepareStreamBatch(session);
      Assert.That(statement, Is.Not.Null);
      for (var i = 1; i <= 5; ++i)
      {
        Assert.That(batch.TryBind(i, statement), Is.False);
        Assert.That(batch.Rows[i].Syntax, Is.Not.Null);
      }
      Assert.That(batch.Rows[4].Syntax.Returning, Is.Not.Null);
      Assert.That(batch.Rows[6].Syntax, Is.Null);
      Assert.That(batch.TryBind(6, statement), Is.False);
      Assert.That(batch.TryBind(7, statement), Is.True);
      batch.Clear();
    }
  }
}
