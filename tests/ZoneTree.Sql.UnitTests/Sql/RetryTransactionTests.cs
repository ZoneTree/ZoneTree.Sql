namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>session.Execute(body, maxAttempts): a transaction body retried on conflicts.</summary>
public sealed class RetryTransactionTests
{
  [Test]
  public void ConcurrentTransfersAllCommit()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE account (id INTEGER PRIMARY KEY, balance INTEGER NOT NULL)");
      s.Execute("INSERT INTO account VALUES (1, 1000), (2, 1000)");
    }
    var attempts = 0;
    Parallel.For(0, 8, _ =>
    {
      using var s = db.OpenSession();
      for (var i = 0; i < 50; ++i)
      {
        s.Execute(tx =>
        {
          Interlocked.Increment(ref attempts);
          var from = (long)tx.ExecuteScalar("SELECT balance FROM account WHERE id = 1");
          tx.Execute("UPDATE account SET balance = ? WHERE id = 1", from - 1);
          tx.Execute("UPDATE account SET balance = balance + 1 WHERE id = 2");
        }, maxAttempts: 10_000);
      }
    });
    using var check = db.OpenSession();
    Assert.That(check.ExecuteScalar("SELECT balance FROM account WHERE id = 1"), Is.EqualTo(600L));
    Assert.That(check.ExecuteScalar("SELECT sum(balance) FROM account"), Is.EqualTo(2000L));
    Assert.That(attempts, Is.GreaterThanOrEqualTo(400));
  }

  [Test]
  public void ReturnsAValueAndRollsBackOnOtherErrors()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    Assert.That(s.Execute(tx => tx.Execute("INSERT INTO t VALUES (1), (2)")), Is.EqualTo(2L));
    Assert.That(() => s.Execute(tx =>
    {
      tx.Execute("INSERT INTO t VALUES (3)");
      tx.Execute("INSERT INTO t VALUES (1)");
    }), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("UNIQUE"));
    Assert.That(s.InTransaction, Is.False);
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(2L));
    s.BeginTransaction();
    Assert.That(() => s.Execute(_ => { }), Throws.InvalidOperationException);
    s.Rollback();
  }
}
