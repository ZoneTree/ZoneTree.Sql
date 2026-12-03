namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// The cost-based join order keeps the FROM clause's order when that order costs about the best, and leaves it
/// when it costs clearly more.
/// </summary>
public sealed class JoinOrderTests
{
  static ZoneTreeSqlSession Digits(ZoneTreeSqlDatabase db)
  {
    var s = db.OpenSession();
    s.Execute("CREATE TABLE digits (n INTEGER PRIMARY KEY)");
    s.Execute("INSERT INTO digits VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)");
    return s;
  }

  /// <summary>The scans and searches of a plan, outermost loop first: EXPLAIN prints a left-deep tree's leaves in that order.</summary>
  static List<string> Leaves(ZoneTreeSqlSession s, string sql)
  {
    var leaves = new List<string>();
    using var q = s.Prepare("EXPLAIN " + sql);
    while (q.Step())
    {
      var line = q.GetValue(3).ToString();
      if (line.Contains("SCAN ") || line.Contains("SEARCH "))
        leaves.Add(line.TrimStart(' ', '│', '├', '└', '─'));
    }
    return leaves;
  }

  [Test]
  public void TiedOrdersKeepTheFromOrder()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = Digits(db);
    // Every order of this cross join costs about the same; the FROM order makes ids ascend, which
    // an INSERT of these rows writes fastest.
    var leaves = Leaves(s, "SELECT g.n * 1000 + a.n * 100 + b.n * 10 + c.n FROM digits g CROSS JOIN digits a CROSS JOIN digits b CROSS JOIN digits c WHERE g.n < 5");
    Assert.That(leaves, Has.Count.EqualTo(4));
    Assert.That(leaves[0], Does.StartWith("SEARCH digits"), string.Join("\n", leaves));
    using var q = s.Prepare("SELECT g.n * 1000 + a.n * 100 + b.n * 10 + c.n FROM digits g CROSS JOIN digits a CROSS JOIN digits b CROSS JOIN digits c WHERE g.n < 5");
    var ids = new List<long>();
    while (q.Step())
      ids.Add(q.GetInt64(0));
    Assert.That(ids, Is.Ordered.Ascending);
    Assert.That(ids, Has.Count.EqualTo(5000));
  }

  [Test]
  public void AClearlyCostlierFromOrderIsNotKept()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = Digits(db);
    // Keeping the restricted relation last doubles every intermediate result: the model's best puts it early.
    var leaves = Leaves(s, "SELECT a.n FROM digits a CROSS JOIN digits b CROSS JOIN digits c CROSS JOIN digits g WHERE g.n < 5");
    Assert.That(leaves, Has.Count.EqualTo(4));
    Assert.That(leaves.Take(2), Has.Some.StartsWith("SEARCH digits"), string.Join("\n", leaves));
  }
}
