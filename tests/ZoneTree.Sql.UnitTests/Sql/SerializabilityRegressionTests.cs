using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class SerializabilityRegressionTests
{
  // The competing session commits after input evaluation and before the
  // first write. The function only controls the order of the two operations.
  [TestCase("UPDATE counter SET n=interleave_once(n)+1 WHERE id=1")]
  [TestCase("UPDATE counter SET n=interleave_once((SELECT n FROM counter WHERE id=1))+1 WHERE id=1")]
  [TestCase("UPDATE counter SET n=interleave_once(CASE WHEN EXISTS(SELECT 1 FROM counter WHERE n=10) THEN 10 ELSE 110 END)+1 WHERE id=1")]
  [TestCase("UPDATE counter SET n=interleave_once(CASE WHEN 10 IN (SELECT n FROM counter) THEN 10 ELSE 110 END)+1 WHERE id=1")]
  [TestCase("WITH q AS MATERIALIZED (SELECT n AS prior_n FROM counter WHERE id=1) " +
            "UPDATE counter SET n=interleave_once(q.prior_n)+1 FROM q WHERE id=1")]
  public void RetryReadsTheNewSnapshot(string sql)
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    a.Execute("CREATE TABLE counter(id INTEGER PRIMARY KEY, n INTEGER NOT NULL); INSERT INTO counter VALUES(1,10)");
    var seen = new List<long>();
    long otherChanges = 0;
    db.CreateFunction("interleave_once", 1, SqlType.Integer, args =>
    {
      var input = args[0];
      seen.Add(input.Int64);
      if (seen.Count == 1)
        otherChanges = b.Execute("UPDATE counter SET n=n+100 WHERE id=1");
      return input;
    }, deterministic: false);

    var changes = a.Execute(sql);
    using var observer = db.OpenSession();
    Assert.That(otherChanges, Is.EqualTo(1));
    Assert.That(changes, Is.EqualTo(1));
    Assert.That(seen, Has.Count.GreaterThanOrEqualTo(2));
    Assert.That(seen[0], Is.EqualTo(10));
    Assert.That(observer.ExecuteScalar("SELECT n FROM counter WHERE id=1"), Is.EqualTo(111),
        $"Both writes succeeded. Inputs [{string.Join(", ", seen)}]");
    Assert.That(seen[^1], Is.EqualTo(110));
  }

  [TestCase("paid=0")]
  [TestCase("id IN (SELECT id FROM reservations WHERE paid=0)")]
  [TestCase("EXISTS(SELECT 1 FROM reservations WHERE id=1 AND paid=0)")]
  public void RetryCannotDeleteANowPaidReservation(string predicate)
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    var calls = 0;
    long paid = 0;
    db.CreateFunction("confirm_payment", 1, SqlType.Integer, args =>
    {
      if (++calls == 1)
        paid = b.Execute("UPDATE reservations SET paid=1 WHERE id=1");
      return args[0];
    }, deterministic: false);
    a.Execute("""
        CREATE TABLE reservations(id INTEGER PRIMARY KEY, paid INTEGER NOT NULL);
        INSERT INTO reservations VALUES(1,0);
        CREATE TRIGGER before_cancel BEFORE DELETE ON reservations BEGIN
          SELECT confirm_payment(OLD.id);
        END;
        """);
    var deleted = a.Execute($"DELETE FROM reservations WHERE id=1 AND {predicate}");
    using var observer = db.OpenSession();
    Assert.That(paid, Is.EqualTo(1));
    Assert.That(observer.ExecuteScalar("SELECT paid FROM reservations WHERE id=1"), Is.EqualTo(1));
    Assert.That(deleted, Is.Zero);
  }
}
