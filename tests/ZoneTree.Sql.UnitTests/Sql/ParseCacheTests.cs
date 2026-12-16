using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>The database's parse cache, which keeps the statements of the texts its sessions parsed.</summary>
public sealed class ParseCacheTests
{
  [Test]
  public void DisposedStatementCannotReplayAWrite([Values] bool useAsync)
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    session.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY, n INTEGER); INSERT INTO t VALUES(1,0)");
    const string sql = "UPDATE t SET n=n+1 WHERE id=1 RETURNING n";
    var old = session.Prepare(sql);
    Assert.That(old.Step() && old.GetInt64(0) == 1, Is.True);
    old.Dispose();
    using var next = session.Prepare(sql);
    Assert.That(next.Step() && next.GetInt64(0) == 2, Is.True);
    if (useAsync)
      Assert.ThrowsAsync<ObjectDisposedException>(async () => await old.ExecuteAsync());
    else
      Assert.Throws<ObjectDisposedException>(() => old.Step());
    Assert.That(session.ExecuteScalar("SELECT n FROM t"), Is.EqualTo(2));
    Assert.That(next.GetInt64(0), Is.EqualTo(2));
  }

  [Test]
  public void LeaseReturnsOnceWithCleanBindingsAndTimeout()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    const string sql = "SELECT ?1 UNION ALL SELECT ?1";
    var lease = session.LeaseStatement(sql);
    var oldCopy = lease;
    var first = lease.Statement;
    first.Bind(1, 42);
    first.Timeout = TimeSpan.FromSeconds(5);
    Assert.That(first.Step(), Is.True);
    lease.Dispose();
    using var next = session.LeaseStatement(sql);
    Assert.That(next.Statement, Is.SameAs(first));
    Assert.Throws<ObjectDisposedException>(() => _ = oldCopy.Statement);
    oldCopy.Dispose();
    using var concurrent = session.LeaseStatement(sql);
    Assert.That(concurrent.Statement, Is.Not.SameAs(first));
    Assert.That(next.Statement.Timeout, Is.EqualTo(TimeSpan.Zero));
    Assert.That(next.Statement.Step(), Is.True);
    Assert.That(next.Statement.IsNull(0), Is.True);
  }

  [Test]
  public void LeaseChecksOwnershipAndSessionLifetime()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    const string sql = "SELECT 1";
    Assert.Throws<ZoneTreeSqlException>(() => session.LeaseStatement("SELECT 1; SELECT 2"));
    var lease = session.LeaseStatement(sql);
    var statement = lease.Statement;
    statement.Dispose();
    lease.Dispose();
    using (var next = session.LeaseStatement(sql))
      Assert.That(next.Statement, Is.Not.SameAs(statement));
    session.Dispose();
    Assert.Throws<ObjectDisposedException>(() => session.LeaseStatement(sql));
  }

  [Test]
  public void StatementsFromOneScriptAreReusedIndependently()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    const string sql = "SELECT ?; SELECT ?;";
    var syntax = db.Parse(sql);
    var first = session.RentStatement(sql, syntax[0]);
    session.ReturnStatement(first);
    var second = session.RentStatement(sql, syntax[1]);
    session.ReturnStatement(second);

    Assert.That(session.ExecuteScalar(sql, 1L, 2L), Is.EqualTo(2L));
    Assert.That(session.ExecuteScalar(sql, 3L, 4L), Is.EqualTo(4L));
    using var again = session.RentStatement(sql, syntax[0]);
    using var other = session.RentStatement(sql, syntax[1]);
    Assert.That(again, Is.SameAs(first));
    Assert.That(other, Is.SameAs(second));
  }

  [Test]
  public void AFullPlanCacheKeepsRecentAndNewPlans()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    void Run(int i)
    {
      using var q = session.Prepare($"SELECT {i}");
      q.Execute();
    }

    for (var i = 0; i < 64; ++i)
      Run(i);
    Run(0);
    Run(64);
    Assert.That(session.TakePlan(db.Parse("SELECT 1")[0]), Is.Null);
    Assert.That(session.TakePlan(db.Parse("SELECT 0")[0]), Is.Not.Null);
    Assert.That(session.TakePlan(db.Parse("SELECT 64")[0]), Is.Not.Null);
    Assert.That(session.TakePlan(db.Parse("SELECT 64")[0]), Is.Null);
  }

  [Test]
  public void AFullStatementCacheKeepsRecentAndNewStatements()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    ZoneTreeSqlStatement Rent(int i)
    {
      var sql = $"SELECT {i}";
      return session.RentStatement(sql, db.Parse(sql)[0]);
    }

    var first = Rent(0);
    session.ReturnStatement(first);
    var second = Rent(1);
    session.ReturnStatement(second);
    for (var i = 2; i < 256; ++i)
      session.ReturnStatement(Rent(i));
    session.ReturnStatement(Rent(0));
    var latest = Rent(256);
    session.ReturnStatement(latest);
    using var hot = Rent(0);
    using var cold = Rent(1);
    using var recent = Rent(256);
    Assert.That(hot, Is.SameAs(first));
    Assert.That(cold, Is.Not.SameAs(second));
    Assert.That(recent, Is.SameAs(latest));
  }

  [Test]
  public void PlansFromOneScriptCanBeTakenInAnyOrder()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    const string sql = "SELECT 1; SELECT 2;";
    foreach (var statement in session.PrepareScript(sql))
    {
      using (statement)
        statement.Execute();
    }
    foreach (var syntax in db.Parse(sql))
    {
      Assert.That(session.TakePlan(syntax)?.Syntax, Is.SameAs(syntax));
      Assert.That(session.TakePlan(syntax), Is.Null);
    }
  }

  /// <summary>
  /// The cache is bounded by the bytes its texts hold as well as by their number, and past either it goes on
  /// caching: it drops the texts no session took again, so the texts in use stay and later texts are kept too.
  /// </summary>
  [Test]
  public void IsBoundedByBytesAndTextsAndKeepsCaching()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    var hot = new Dictionary<string, List<Statement>>();
    for (var i = 0; i < 8; ++i)
      hot[$"SELECT {i} AS hot"] = db.Parse($"SELECT {i} AS hot");
    var script = string.Concat(Enumerable.Repeat("SELECT ?1, :a;", 1500));

    // Scripts whose statements hold about 0.9 MB each: 400 of them hold far more than the cache may.
    GC.Collect(2, GCCollectionMode.Forced, true, true);
    var before = GC.GetTotalMemory(true);
    for (var i = 0; i < 400; ++i)
    {
      db.Parse(script + $"SELECT {i};");
      foreach (var text in hot.Keys)
        db.Parse(text);
    }
    GC.Collect(2, GCCollectionMode.Forced, true, true);
    var held = GC.GetTotalMemory(true) - before;
    Assert.That(held, Is.LessThan(ZoneTreeSqlDatabase.ParseCacheBytes + (16 << 20)), "bytes the cache holds");
    foreach (var (text, statements) in hot)
      Assert.That(db.Parse(text), Is.SameAs(statements), text);

    // Past the number of texts, a later text is kept too.
    for (var i = 0; i < 3 * ZoneTreeSqlDatabase.ParseCacheTexts; ++i)
    {
      db.Parse($"SELECT {i} AS cold");
      if (i % 1000 == 0)
      {
        foreach (var text in hot.Keys)
          db.Parse(text);
      }
    }
    var late = db.Parse("SELECT 'late'");
    Assert.That(db.Parse("SELECT 'late'"), Is.SameAs(late));
    foreach (var (text, statements) in hot)
      Assert.That(db.Parse(text), Is.SameAs(statements), text);

    // A text whose statements would take more than an eighth of a generation's bytes is parsed and not kept.
    var huge = string.Concat(Enumerable.Repeat("SELECT ?1, :a;", 15_000));
    var parsed = db.Parse(huge);
    Assert.That(db.Parse(huge), Is.Not.SameAs(parsed));
    using var session = db.OpenSession();
    var first = session.RentStatement(huge, parsed[0]);
    first.Execute();
    session.ReturnStatement(first);
    using var next = session.RentStatement(huge, parsed[0]);
    Assert.That(next, Is.Not.SameAs(first));
    Assert.That(session.TakePlan(parsed[0]), Is.Null);
  }
}
