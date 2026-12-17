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
      if (line.Contains("SCAN ") || line.Contains("SEARCH ") || line.Contains("INDEX JOIN "))
        leaves.Add(line.TrimStart(' ', '│', '├', '└', '─'));
    }
    return leaves;
  }

  [Test]
  public void InnerJoinPropagatesBothRangeBoundsToAnIndexedColumn()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = Digits(db);
    s.Execute("CREATE TABLE items (id INTEGER PRIMARY KEY, digit INTEGER)");
    s.Execute("CREATE INDEX item_digit ON items(digit)");
    s.Execute("INSERT INTO items SELECT value, value % 10 FROM generate_series(1,100)");
    s.Execute("INSERT INTO items VALUES (101, NULL)");
    const string sql = "SELECT count(*) FROM items i JOIN digits d ON i.digit = d.n WHERE d.n BETWEEN ? AND ?";
    var leaves = Leaves(s, "SELECT count(*) FROM items i JOIN digits d ON i.digit = d.n WHERE d.n BETWEEN 2 AND 5");
    Assert.That(leaves, Has.Some.StartsWith("SEARCH items USING COVERING INDEX item_digit"), string.Join("\n", leaves));
    Assert.That(s.ExecuteScalar(sql, 2, 5), Is.EqualTo(40L));
    Assert.That(s.ExecuteScalar(sql, 8, 8), Is.EqualTo(10L));
    Assert.That(s.ExecuteScalar(sql, 7, 6), Is.EqualTo(0L));
    Assert.That(s.ExecuteScalar(sql, null, 5), Is.EqualTo(0L));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM digits d JOIN items i ON d.n = i.digit WHERE 2 < d.n AND 6 >= d.n"), Is.EqualTo(40L));
  }

  [Test]
  public void JoinRangeRequiresMatchingCollations()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE a (k TEXT PRIMARY KEY)");
    s.Execute("CREATE TABLE b (k TEXT PRIMARY KEY)");
    s.Execute("INSERT INTO a VALUES ('A')");
    s.Execute("INSERT INTO b VALUES ('a')");
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM a JOIN b ON a.k COLLATE NOCASE = b.k WHERE b.k > 'Z'"), Is.EqualTo(1L));
  }

  [Test]
  public void IndexJoinUsesTheEntryOnlyWhenItCoversFiltersAndResults()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = Digits(db);
    s.Execute("CREATE TABLE items (id INTEGER PRIMARY KEY, digit INTEGER, payload INTEGER)");
    s.Execute("CREATE INDEX item_digit ON items(digit)");
    s.Execute("INSERT INTO items SELECT value, value % 1000, value * 2 FROM generate_series(1,5000)");
    s.Execute("ANALYZE");
    const string join = " FROM digits d JOIN items i ON d.n = i.digit WHERE d.n = 3";
    const string covered = "SELECT sum(i.id)" + join + " AND i.id > 3";
    const string fetch = "SELECT sum(i.payload)" + join + " AND i.payload > 6";
    var plan = Leaves(s, covered);
    Assert.That(plan, Has.Some.StartsWith("INDEX JOIN items USING COVERING INDEX item_digit"), string.Join("\n", plan));
    Assert.That(s.ExecuteScalar(covered), Is.EqualTo(10012L));
    Assert.That(s.ExecuteScalar(fetch), Is.EqualTo(20024L));
    Assert.That(s.ExecuteScalar("SELECT count(*)" + join + " AND i.payload > 6"), Is.EqualTo(4L));
  }

  [Test]
  public void CompositeIndexJoinCanProbeTheHiddenRowid()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = Digits(db);
    s.Execute("""
        CREATE TABLE items(digit INTEGER, payload INTEGER);
        CREATE INDEX item_key ON items(digit, rowid DESC);
        INSERT INTO items(rowid,digit,payload) SELECT value,value%10,value*2 FROM generate_series(1,1000);
        ANALYZE;
        """);
    const string join = " FROM digits d JOIN items i ON d.n=i.digit AND d.n=i.rowid";
    var plan = Leaves(s, "SELECT sum(i.rowid)" + join);
    Assert.That(plan, Has.Some.StartsWith("INDEX JOIN items USING COVERING INDEX item_key"), string.Join("\n", plan));
    Assert.That(s.ExecuteScalar("SELECT sum(i.rowid)" + join), Is.EqualTo(45L));
    Assert.That(s.ExecuteScalar("SELECT sum(i.payload)" + join), Is.EqualTo(90L));
    Assert.That(s.ExecuteScalar("SELECT count(*)" + join), Is.EqualTo(9L));
  }

  [Test]
  public void ChainedIndexJoinsPreserveSparseColumnsAsBatchesGrow()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = Digits(db);
    s.Execute("CREATE TABLE requests (id INTEGER PRIMARY KEY, unused TEXT, account INTEGER)");
    s.Execute("INSERT INTO requests VALUES (1,'a',11), (2,'b',12), (3,'c',13)");
    s.Execute("CREATE TABLE accounts (id INTEGER PRIMARY KEY, unused TEXT, tag TEXT, team INTEGER)");
    s.Execute("INSERT INTO accounts SELECT value, 'x', 'active', value + 100 FROM generate_series(1,1000)");
    s.Execute("UPDATE accounts SET tag = NULL WHERE id = 11");
    s.Execute("CREATE TABLE items (team INTEGER, seq INTEGER, unused TEXT, digit INTEGER, PRIMARY KEY(team,seq))");
    s.Execute("INSERT INTO items SELECT value + 100, 1, 'y', 1 FROM generate_series(1,1000)");
    s.Execute("INSERT INTO items SELECT 112, value, 'y', value % 10 FROM generate_series(2,77)");
    s.Execute("INSERT INTO items SELECT 113, value, 'y', value % 10 FROM generate_series(2,2100)");
    s.Execute("ANALYZE");
    const string sql = """
        SELECT r.id, a.tag, i.seq, d.n
        FROM requests r JOIN accounts a ON r.account = a.id
        JOIN items i ON i.team = a.team
        JOIN digits d ON d.n = i.digit
        WHERE r.id = ? ORDER BY i.seq
        """;
    var plan = Leaves(s, sql);
    Assert.That(plan, Has.Some.StartsWith("INDEX JOIN accounts"), string.Join("\n", plan));
    Assert.That(plan, Has.Some.StartsWith("INDEX JOIN items"), string.Join("\n", plan));
    using var q = s.Prepare(sql);
    foreach (var (id, count) in new[] { (1, 1), (2, 77), (3, 2100), (1, 1), (2, 77) })
    {
      q.Bind(1, id);
      var seq = 0;
      while (q.Step())
      {
        ++seq;
        Assert.That(q.GetInt64(0), Is.EqualTo(id));
        if (id == 1)
          Assert.That(q.GetValue(1).IsNull, Is.True);
        else
          Assert.That(q.GetString(1), Is.EqualTo("active"));
        Assert.That(q.GetInt64(2), Is.EqualTo(seq));
        Assert.That(q.GetInt64(3), Is.EqualTo(seq % 10));
      }
      Assert.That(seq, Is.EqualTo(count));
      q.Reset();
    }
  }

  [Test]
  public void CountOnlyIndexJoinPreservesNullsGapsAndDuplicateProbes()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE probes (id INTEGER PRIMARY KEY, k INTEGER)");
    s.Execute("CREATE TABLE items (id INTEGER PRIMARY KEY, k INTEGER)");
    s.Execute("CREATE INDEX item_key ON items(k)");
    s.Execute("INSERT INTO items SELECT value, value - 3000 FROM generate_series(1,6000)");
    s.Execute("INSERT INTO items SELECT value, 1 FROM generate_series(6001,8100)");
    s.Execute("INSERT INTO items VALUES (8101, ?), (8102, ?)", long.MaxValue, long.MinValue);
    s.Execute("INSERT INTO probes VALUES (1,-2),(2,-1),(3,NULL),(4,0),(5,1),(6,1),(7,3),(8,7),(9,8),(10,?),(11,?),(12,100000)",
        long.MaxValue, long.MinValue);
    s.Execute("ANALYZE");
    const string join = " FROM items i JOIN probes p ON i.k = p.k";
    const string sql = "SELECT count(*)" + join;
    var plan = Leaves(s, sql);
    Assert.That(plan, Has.Some.EndsWith("COUNT ONLY"), string.Join("\n", plan));
    // Ten matching probes, two of which each find 2,100 additional rows.
    Assert.That(s.ExecuteScalar(sql), Is.EqualTo(4210L));
    s.Execute("BEGIN");
    s.Execute("DELETE FROM items WHERE id = 3001");
    Assert.That(s.ExecuteScalar(sql), Is.EqualTo(4208L));
    s.Execute("ROLLBACK");
    s.QueryMemoryLimit = 1024 * 1024;
    Assert.That(s.ExecuteScalar(sql), Is.EqualTo(4210L));
    Assert.That(s.ExecuteScalar("SELECT count(*) FILTER (WHERE p.id = 5)" + join), Is.EqualTo(2101L));
    Assert.That(s.ExecuteScalar(sql + " WHERE i.id > 8100"), Is.EqualTo(2L));
    Assert.That(s.ExecuteScalar(sql + " WHERE i.id = p.id"), Is.EqualTo(0L));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM (SELECT i.k" + join + " GROUP BY i.k)"), Is.EqualTo(9L));
  }

  [Test]
  public void CountOnlyIndexJoinFollowsDescendingKeyOrder()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE probes (id INTEGER PRIMARY KEY, k INTEGER)");
    s.Execute("INSERT INTO probes VALUES (1,9),(2,8),(3,7),(4,5),(5,?),(6,?)", long.MinValue, long.MaxValue);
    s.Execute("CREATE TABLE items (id INTEGER PRIMARY KEY, k INTEGER)");
    s.Execute("CREATE INDEX item_key ON items(k DESC)");
    s.Execute("INSERT INTO items SELECT value, value FROM generate_series(1,5000)");
    s.Execute("INSERT INTO items VALUES (5001, ?), (5002, ?)", long.MinValue, long.MaxValue);
    s.Execute("ANALYZE");
    const string sql = "SELECT count(*) FROM probes p JOIN items i ON p.k = i.k";
    var plan = Leaves(s, sql);
    Assert.That(plan, Has.Some.EndsWith("COUNT ONLY"), string.Join("\n", plan));
    Assert.That(s.ExecuteScalar(sql), Is.EqualTo(6L));
    s.Execute("DELETE FROM items WHERE id <= 9 OR id > 5000");
    Assert.That(s.ExecuteScalar(sql), Is.EqualTo(0L));
  }

  [Test]
  public void UniqueIndexJoinReadsCompositePrimaryKeyFromTheEntryValue()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = Digits(db);
    s.Execute("CREATE TABLE items (a INTEGER, b INTEGER, k INTEGER NOT NULL, PRIMARY KEY (a, b))");
    s.Execute("CREATE UNIQUE INDEX item_key ON items(k)");
    s.Execute("INSERT INTO items SELECT 1, value + 100, value FROM generate_series(1,1000)");
    s.Execute("ANALYZE");
    const string sql = "SELECT sum(i.a + i.b) FROM digits d JOIN items i ON i.k = d.n WHERE d.n = 3";
    var plan = Leaves(s, sql);
    Assert.That(plan, Has.Some.StartsWith("INDEX JOIN items USING COVERING INDEX item_key"), string.Join("\n", plan));
    Assert.That(s.ExecuteScalar(sql), Is.EqualTo(104L));
    const string count = "SELECT count(*) FROM digits d JOIN items i ON i.k = d.n WHERE d.n = ?";
    Assert.That(Leaves(s, count), Has.Some.EndsWith("COUNT ONLY"));
    Assert.That(s.ExecuteScalar(count, 3), Is.EqualTo(1L));
    Assert.That(s.ExecuteScalar(count, 0), Is.EqualTo(0L));
  }

  [Test]
  public void ACommonUnindexedValueAndAForeignKeyJoinDoNotImplyAFewProbes()
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, MaxDegreeOfParallelism = 1 });
    using var s = Digits(db);
    s.Execute("CREATE TABLE members (id INTEGER PRIMARY KEY, digit INTEGER NOT NULL REFERENCES digits(n), flag INTEGER)");
    s.Execute("CREATE TABLE events (member INTEGER, seq INTEGER, PRIMARY KEY (member, seq))");
    s.Execute("INSERT INTO members SELECT value, value % 10, value % 2 FROM generate_series(1,2000)");
    s.Execute("INSERT INTO events SELECT value / 10 + 1, value % 10 FROM generate_series(0,19999)");
    const string join = "SELECT count(*) FROM digits d JOIN members m ON m.digit = d.n JOIN events e ON e.member = m.id";
    const string common = join + " WHERE m.flag = 1";
    var plan = Leaves(s, common);
    Assert.That(plan, Has.Some.StartsWith("SCAN events"), string.Join("\n", plan));
    Assert.That(s.ExecuteScalar(common), Is.EqualTo(10000L));

    const string one = join + " WHERE m.id = 1";
    Assert.That(Leaves(s, one), Has.Some.StartsWith("INDEX JOIN events"));
    Assert.That(s.ExecuteScalar(one), Is.EqualTo(10L));

    s.Execute("UPDATE members SET flag = id");
    s.Execute("ANALYZE");
    Assert.That(Leaves(s, common), Has.Some.StartsWith("INDEX JOIN events"));
    Assert.That(s.ExecuteScalar(common), Is.EqualTo(10L));
  }

  [Test]
  public void FullJoinTracksResidualMatchesAcrossMultipleBatches()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE a (k INTEGER, cutoff INTEGER)");
    s.Execute("INSERT INTO a VALUES (1, 1500), (1, 5000), (NULL, 0)");
    s.Execute("CREATE TABLE b (k INTEGER, id INTEGER)");
    s.Execute("INSERT INTO b SELECT 1, value FROM generate_series(1,4500)");
    const string sql = "SELECT count(*), count(a.cutoff), count(b.id) FROM a FULL JOIN b ON a.k = b.k AND b.id > a.cutoff";
    // 3,000 matches, two unmatched left rows and 1,500 unmatched right rows.
    using var q = s.Prepare(sql);
    for (var i = 0; i < 2; ++i)
    {
      Assert.That(q.Step(), Is.True);
      Assert.That(q.GetInt64(0), Is.EqualTo(4502L));
      Assert.That(q.GetInt64(1), Is.EqualTo(3002L));
      Assert.That(q.GetInt64(2), Is.EqualTo(4500L));
      q.Reset();
    }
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
