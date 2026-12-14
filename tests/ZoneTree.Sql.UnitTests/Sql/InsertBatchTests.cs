using ZoneTree.Sql.Execution;

namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class InsertBatchTests
{
  [Test]
  public void OversizedLineStaysIntactAndDoesNotLimitTheNextBatch()
  {
    using var batch = new InsertBatch();
    var line = "INSERT INTO t VALUES ('" + new string('界', 300000) + "🎈');";
    batch.Add(line.AsMemory());
    Assert.That(batch.Full, Is.True);
    Assert.That(batch.Rows[0].Sql, Is.SameAs(line));
    batch.Clear();
    batch.AddUtf8(System.Text.Encoding.UTF8.GetBytes(line));
    Assert.That(batch.Full, Is.True);
    Assert.That(batch.Rows[0].Sql, Is.EqualTo(line));
    batch.Clear();
    batch.AddUtf8("INSERT INTO t VALUES (1);"u8);
    Assert.That(batch.Full, Is.False);
    Assert.That(batch.Rows[0].Sql, Is.EqualTo("INSERT INTO t VALUES (1);"));
  }

  [Test]
  public void BatchOwnsInputThroughGrowthAndReusesTheTemplate()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    session.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY, s TEXT); BEGIN");
    using var batch = new InsertBatch();
    var padding = new string('界', 900);
    ZoneTreeSqlStatement first = null;
    for (var pass = 0; pass < 2; ++pass)
    {
      for (var i = 0; i < 80; ++i)
      {
        var id = pass * 80 + i;
        var line = $"INSERT INTO t VALUES({id},'{id}🎈{padding}');";
        if (pass == 0)
        {
          var chars = line.ToCharArray();
          batch.Add(chars);
          Array.Clear(chars);
        }
        else
        {
          var bytes = System.Text.Encoding.UTF8.GetBytes(line);
          batch.AddUtf8(bytes);
          Array.Clear(bytes);
        }
      }
      var statement = batch.PrepareStreamBatch(session);
      first ??= statement;
      Assert.That(statement, Is.SameAs(first));
      for (var i = 0; i < batch.Count; ++i)
      {
        Assert.That(batch.TryBind(i, statement), Is.True);
        if (pass > 0)
          Assert.That(batch.Rows[i].Syntax, Is.Null);
        statement.Execute();
      }
      batch.Clear();
    }
    Assert.That(session.ExecuteScalar("SELECT count(*) FROM t WHERE s = CAST(id AS TEXT) || ?", "🎈" + padding),
        Is.EqualTo(160));
    Assert.Throws<System.Text.DecoderFallbackException>(() => batch.AddUtf8([0xff]));
    Assert.That(batch.Count, Is.Zero);
  }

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

    var statement = batch.PrepareStreamBatch(session);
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
