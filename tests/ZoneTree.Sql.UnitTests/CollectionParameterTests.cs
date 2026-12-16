namespace ZoneTree.Sql.UnitTests;

public sealed class CollectionParameterTests
{
  enum Id : uint { High = uint.MaxValue }
  enum SmallId : ushort { High = ushort.MaxValue }
  enum WideId : ulong { High = ulong.MaxValue }

  [Test]
  public void EnumListsKeepTheirSignednessForDeletesAndObjectBindings()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    session.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY); INSERT INTO t VALUES (-1),(65535),(4294967295)");
    using var delete = session.Prepare("DELETE FROM t WHERE id IN ?1");
    delete.BindList(1, new[] { Id.High });
    Assert.That(delete.Execute(), Is.EqualTo(1));
    delete.Bind(1, (object)new[] { SmallId.High });
    Assert.That(delete.Execute(), Is.EqualTo(1));
    using var select = session.Prepare("SELECT id FROM t");
    Assert.That(select.Step() && select.GetInt64(0) == -1, Is.True);
    Assert.That(select.Step(), Is.False);
    Assert.Throws<OverflowException>(() => delete.BindList(1, new[] { WideId.High }));
    Assert.Throws<OverflowException>(() => delete.Bind(1, (object)new[] { WideId.High }));

    using var q = session.Prepare("SELECT 4294967295 IN ?1, -1 IN ?1");
    q.BindList(1, new List<Id> { Id.High });
    Assert.That(q.Step() && q.GetBoolean(0) && !q.GetBoolean(1), Is.True);
    q.BindList(1, new Id?[] { null, Id.High });
    Assert.That(q.Step() && q.GetBoolean(0) && q.IsNull(1), Is.True);
    q.Bind(1, (object)new Id?[] { null, Id.High });
    Assert.That(q.Step() && q.GetBoolean(0) && q.IsNull(1), Is.True);
  }

  [Test]
  public void MembershipPreservesNullsAndEmptySetsAcrossExecutions()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    using var q = session.Prepare("SELECT 1 IN @ids, 2 NOT IN @ids, NULL IN @ids, NULL NOT IN @ids, 1 NOT IN @ids");
    Assert.That(q.ParameterCount, Is.EqualTo(1));
    void Check(long?[] ids, params bool?[] expected)
    {
      q.BindList("ids", ids);
      Assert.That(q.Step(), Is.True);
      for (var i = 0; i < expected.Length; ++i)
        Assert.That(q.IsNull(i) ? (bool?)null : q.GetBoolean(i), Is.EqualTo(expected[i]));
    }
    Check([1, null], true, null, null, null, false);
    Check([], false, true, false, true, true);
    Check([null], null, null, null, null, null);
    Check([1, 1], true, true, null, null, false);
    Check([.. Enumerable.Repeat<long?>(1, 200), null], true, null, null, null, false);
    Check([2], false, false, null, null, true);
  }

  [Test]
  public void ReusesOneStatementAcrossPointSeeksScansAndEmptyResults()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    session.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY, n INTEGER); INSERT INTO t SELECT value, value % 10 FROM generate_series(1, 1000); ANALYZE");
    using var q = session.Prepare("SELECT id FROM t WHERE id IN ?1 ORDER BY id DESC");
    void Check(long?[] ids, params long[] expected)
    {
      q.BindList(1, ids);
      var rows = new List<long>();
      while (q.Step())
        rows.Add(q.GetInt64(0));
      Assert.That(rows, Is.EqualTo(expected));
    }
    Check([3, 1, 3, 99, null, 2], 99, 3, 2, 1);
    Check([]);
    Check([777], 777);
    Check([null]);
    Check([.. Enumerable.Repeat<long?>(3, 100_000), 700, null], 700, 3);
    Check([5, 1], 5, 1);
    Assert.That(session.Execute("UPDATE t SET n = 0 WHERE id IN ?1", new[] { 1, 1, 3 }), Is.EqualTo(2));
    Assert.That(session.Execute("DELETE FROM t WHERE id NOT IN ?1", new int?[] { null, 3 }), Is.Zero);
    Assert.That(session.Execute("DELETE FROM t WHERE id IN ?1", new long[] { 3, 1 }), Is.EqualTo(2));
  }

  [Test]
  public void CompositeIndexDoesNotMultiplyCollectionsOrLoseResiduals()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    session.Execute("CREATE TABLE t(a INTEGER, b INTEGER, PRIMARY KEY(a,b)); INSERT INTO t VALUES(1,2),(2,3),(2,4),(3,3)");
    using var q = session.Prepare("SELECT count(*) FROM t WHERE a IN ?1 AND b IN ?2");
    q.BindList(1, Enumerable.Range(1, 1_000).ToArray());
    q.BindList(2, Enumerable.Range(4, 1_000).ToArray());
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetInt64(0), Is.EqualTo(1));
    q.BindList(1, new[] { 1, 2 });
    q.BindList(2, new[] { 2, 4 });
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetInt64(0), Is.EqualTo(2));
  }

  [Test]
  public void CompositeSeeksKeepFixedColumnsAndRangeBoundsAcrossRebinding()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    session.Execute("""
      CREATE TABLE t(a INTEGER, b INTEGER, c TEXT, d INTEGER, PRIMARY KEY(a, b DESC, c, d DESC));
      INSERT INTO t VALUES (1,2,'x',10),(1,2,'x',11),(1,2,'x',12),(1,3,'x',11),
                           (1,3,'y',11),(2,2,'x',11),(1,4,'x',11);
      """);
    using var q = session.Prepare("SELECT sum(b) FROM t WHERE a = ?1 AND b IN ?2 AND c = ?3 AND d >= ?4 AND d < ?5");
    q.BindAll([1, new int?[] { 3, 2, null, 2 }, "x", 10, 12]);
    Assert.That(q.Step() && q.GetInt64(0) == 7, Is.True);
    q.BindList(2, new[] { 2 });
    q.Bind(4, 11);
    Assert.That(q.Step() && q.GetInt64(0) == 2, Is.True);
    q.BindNull(3);
    Assert.That(q.Step() && q.IsNull(0), Is.True);
    q.Bind(3, "x");
    q.Bind(4, 12);
    Assert.That(q.Step() && q.IsNull(0), Is.True);
    q.Bind(4, 10);
    q.BindList(2, Array.Empty<int>());
    Assert.That(q.Step() && q.IsNull(0), Is.True);
    using var point = session.Prepare("SELECT sum(b) FROM t WHERE a = 1 AND b IN ?1 AND c = 'x' AND d = 11");
    point.BindList(1, new[] { 2, 3, 3 });
    Assert.That(point.Step() && point.GetInt64(0) == 5, Is.True);
  }

  [Test]
  public void IntegerListsKeepTheirSignednessInSeeksAndMembershipTests()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    session.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY); INSERT INTO t VALUES(-2147483648), (2147483647), (4294967295), (-1)");
    using var q = session.Prepare("SELECT id, id IN ?1 FROM t WHERE id IN ?1 ORDER BY id");
    q.Bind(1, (object)new[] { int.MaxValue, int.MinValue });
    Assert.That(q.Step() && q.GetInt64(0) == int.MinValue && q.GetBoolean(1), Is.True);
    Assert.That(q.Step() && q.GetInt64(0) == int.MaxValue && q.GetBoolean(1), Is.True);
    Assert.That(q.Step(), Is.False);
    q.BindList(1, new[] { uint.MaxValue });
    Assert.That(q.Step() && q.GetInt64(0) == uint.MaxValue && q.GetBoolean(1), Is.True);
    Assert.That(q.Step(), Is.False);
    q.Bind(1, (object)new sbyte[] { -1 });
    Assert.That(q.Step() && q.GetInt64(0) == -1 && q.GetBoolean(1), Is.True);
    Assert.That(q.Step(), Is.False);
    using var member = session.Prepare("SELECT 4294967295 IN ?1, -1 IN ?1");
    member.BindList(1, Enumerable.Range(-1, 30).ToArray());
    Assert.That(member.Step() && !member.GetBoolean(0) && member.GetBoolean(1), Is.True);
  }

  [Test]
  public void MatchesEveryScalarTypeAndRespectsCollation()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    using var q = session.Prepare("SELECT ?1 IN ?2, ?1 NOT IN ?2");
    void Match<T>(T value, T other) where T : struct
    {
      q.Bind(1, value);
      q.BindList(2, new T?[] { value, null });
      Assert.That(q.Step() && q.GetBoolean(0) && !q.GetBoolean(1), Is.True, typeof(T).Name);
      q.BindList(2, Enumerable.Repeat<T?>(other, 20).Append(null).ToArray());
      Assert.That(q.Step() && q.IsNull(0) && q.IsNull(1), Is.True, typeof(T).Name);
      q.BindList(2, Enumerable.Repeat(value, 20).ToArray());
      Assert.That(q.Step() && q.GetBoolean(0), Is.True, typeof(T).Name);
    }
    Match(5L, 3L);
    Match(false, true);
    Match(0.5, 0.1);
    Match(2.345m, 1m);
    Match(Guid.NewGuid(), Guid.Empty);
    Match(new DateOnly(2024, 1, 1), DateOnly.MinValue);
    Match(new TimeOnly(23, 12), TimeOnly.MinValue);
    Match(new DateTime(2025, 1, 1), DateTime.MinValue);
    q.Bind(1, new byte[] { 1, 2 });
    q.BindList(2, Enumerable.Repeat(new byte[] { 1, 2 }, 20).ToArray());
    Assert.That(q.Step() && q.GetBoolean(0), Is.True);
    using var text = session.Prepare("SELECT 'Ada' COLLATE NOCASE IN @p, 'Ada' IN @p");
    text.BindList(1, Enumerable.Repeat("ada", 20).ToList());
    Assert.That(text.Step() && text.GetBoolean(0) && !text.GetBoolean(1), Is.True);
    Assert.That(session.ExecuteScalar("SELECT 3.0 IN ?1", new[] { double.NaN }), Is.Null);
  }

  [Test]
  public void RejectsWrongShapesAndMissingBindings()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    Assert.Throws<ZoneTreeSqlException>(() => session.Prepare("SELECT ?1 IN ?1"));
    Assert.Throws<ZoneTreeSqlException>(() => session.Execute("CREATE VIEW v AS SELECT 1 IN ?1"));
    using var q = session.Prepare("SELECT 1 IN ?1");
    Assert.Throws<ZoneTreeSqlException>(() => q.Bind(1, 2));
    q.BindList(1, Array.Empty<string>());
    Assert.Throws<ZoneTreeSqlException>(() => q.Step());
    q.BindList(1, new[] { 1 });
    Assert.That(q.Step() && q.GetBoolean(0), Is.True);
    q.ClearBindings();
    Assert.Throws<ZoneTreeSqlException>(() => q.Step());
    using var scalar = session.Prepare("SELECT 1 IN (?1)");
    Assert.Throws<ZoneTreeSqlException>(() => scalar.BindList(1, new[] { 1 }));
    scalar.Bind(1, 1);
    Assert.That(scalar.Step() && scalar.GetBoolean(0), Is.True);
  }

  [Test]
  public void PlansUseTheBoundSizeAndIndexCollation()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    session.Execute("""
      CREATE TABLE t(id INTEGER PRIMARY KEY, label TEXT COLLATE NOCASE);
      CREATE INDEX labels ON t(label);
      INSERT INTO t SELECT value, 's' || value FROM generate_series(1, 1000);
      ANALYZE;
      """);
    using var explain = session.Prepare("EXPLAIN ANALYZE SELECT id FROM t WHERE id IN @keys");
    string Plan(long[] keys)
    {
      explain.BindList(1, keys);
      var rows = new List<string>();
      while (explain.Step())
        rows.Add(explain.GetString(3));
      return string.Join(" ", rows);
    }
    Assert.That(Plan([1, 5]), Does.Contain("SEARCH t USING PRIMARY KEY"));
    Assert.That(Plan(Enumerable.Range(1, 500).Select(i => (long)i).ToArray()), Does.Contain("SCAN t"));
    Assert.That(Plan([1]), Does.Contain("SEARCH t USING PRIMARY KEY"));
    using var q = session.Prepare("SELECT id FROM t WHERE label IN @labels ORDER BY id");
    q.BindList(1, new string[] { "S2", "s2", null, "S1" });
    Assert.That(q.Step() && q.GetInt64(0) == 1, Is.True);
    Assert.That(q.Step() && q.GetInt64(0) == 2, Is.True);
    Assert.That(q.Step(), Is.False);
  }

  [Test]
  public void ParallelFiltersShareTheSetAndObserveRebinding()
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
    {
      InMemory = true, MaxDegreeOfParallelism = 4, ForceParallelPartitions = 7, ParallelScanThreshold = 0,
    });
    using var session = db.OpenSession();
    session.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY, n INTEGER); INSERT INTO t SELECT value, value % 100 FROM generate_series(1, 10000)");
    using var q = session.Prepare("SELECT count(*) FROM t WHERE n IN ?1 AND id IN ?1");
    var ids = Enumerable.Range(1, 5_000).Select(i => (long)i).ToArray();
    q.BindList(1, ids);
    Assert.That(q.Step() && q.GetInt64(0) == 4_950, Is.True);
    q.BindList(1, Enumerable.Range(1, 50).ToArray());
    Assert.That(q.Step() && q.GetInt64(0) == 50, Is.True);
    q.BindList(1, ids);
    Assert.That(q.Step() && q.GetInt64(0) == 4_950, Is.True);
    q.Reset();
    session.QueryMemoryLimit = 1_024;
    var error = Assert.Throws<ZoneTreeSqlException>(() => q.Step());
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    session.QueryMemoryLimit = 0;
    q.BindList(1, new[] { 1, 2 });
    Assert.That(q.Step() && q.GetInt64(0) == 2, Is.True);
  }

  [Test]
  public void BorrowedIntegerArrayBindsWithoutAllocating()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = db.OpenSession();
    using var q = session.Prepare("SELECT 2 IN ?1");
    long[] ids = [1, 2, 3];
    int[] numbers = [1, 2, 3];
    void BindBoth()
    {
      q.BindList(1, ids);
      q.BindList(1, numbers);
    }
    for (var i = 0; i < 100; ++i)
      BindBoth();
    var before = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < 1_000; ++i)
      BindBoth();
    var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    Assert.That(allocated, Is.Zero);
    Assert.That(q.Step() && q.GetBoolean(0), Is.True);
  }

  [Test]
  public void AdoNetRebindsCollectionsAndKeepsByteArraysScalar()
  {
    using var connection = new ZoneTreeSqlConnection("Data Source=:memory:");
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT @blob IN @blobs";
    command.Parameters.AddWithValue("@blob", new byte[] { 1 });
    var parameter = command.Parameters.AddWithValue("@blobs", new byte[][] { [1], [2] });
    Assert.That(command.ExecuteScalar(), Is.EqualTo(true));
    parameter.Value = Array.Empty<byte[]>();
    Assert.That(command.ExecuteScalar(), Is.EqualTo(false));
  }
}
