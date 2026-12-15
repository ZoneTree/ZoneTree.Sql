namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class OrderedAggregateTests : SqlTestBase
{
  [Test]
  public void EachAggregateHasItsOwnOrdering()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT); INSERT INTO t VALUES (1,'a'),(2,'b'),(3,'c')");
    Assert.That(Query("""
      SELECT group_concat(name ORDER BY id),
             group_concat(name ORDER BY id DESC),
             group_concat(name, ':' ORDER BY id DESC) FILTER (WHERE id <> 2),
             count(*) FROM t
      """), Is.EqualTo("a,b,c|c,b,a|c:a|3"));
  }

  [Test]
  public void GroupedSortUsesCollationNullPlacementAndStableTies()
  {
    Exec("""
      CREATE TABLE t(id INTEGER PRIMARY KEY, g INTEGER, rank TEXT);
      INSERT INTO t VALUES (1,1,'B'),(2,2,NULL),(3,1,'A'),(4,1,NULL),(5,1,'a'),(6,2,'a')
      """);
    Assert.That(Query("""
      SELECT g, group_concat(id ORDER BY rank COLLATE NOCASE NULLS LAST),
                group_concat(id ORDER BY rank COLLATE NOCASE NULLS LAST, id DESC),
                group_concat(id ORDER BY rank NULLS LAST),
                group_concat(id ORDER BY rank DESC NULLS FIRST)
      FROM t GROUP BY g ORDER BY g
      """), Is.EqualTo("1|3,5,1,4|5,3,1,4|3,1,5,4|4,5,1,3\n2|6,2|6,2|6,2|2,6"));
  }

  [Test]
  public void DistinctKeepsTheFirstMatchingRowBeforeOrdering()
  {
    Exec("CREATE TABLE t(name TEXT, n INTEGER); INSERT INTO t VALUES ('a',3),('A',1),('b',2)");
    Assert.That(Query("""
      SELECT group_concat(DISTINCT name COLLATE NOCASE ORDER BY n),
             group_concat(DISTINCT name COLLATE NOCASE ORDER BY n DESC),
             json_group_array(name ORDER BY n), string_agg(name, '-' ORDER BY n)
      FROM t
      """), Is.EqualTo("""b,a|a,b|["A","b","a"]|A-b-a"""));
    Assert.That(Query("SELECT count(name ORDER BY n), group_concat(name ORDER BY n) FROM t WHERE 0"),
        Is.EqualTo("0|NULL"));
  }

  [Test]
  public void DistinctLeavesNullHandlingToTheAggregate()
  {
    Exec("CREATE TABLE t(x TEXT, y INTEGER); INSERT INTO t VALUES ('a',2),(NULL,1),(NULL,3)");
    Assert.That(Query("""
      SELECT json_group_array(DISTINCT x ORDER BY y), count(DISTINCT x ORDER BY y),
             group_concat(DISTINCT x ORDER BY y), json_group_array(DISTINCT x ORDER BY y DESC)
      FROM t
      """), Is.EqualTo("""[null,"a"]|1|a|["a",null]"""));
  }

  [Test]
  public void OrdersAcrossChunksAndRebindsKeys()
  {
    using var statement = Session.Prepare("""
      SELECT group_concat(value ORDER BY value * ?1) FILTER (WHERE value % 1000 = 0)
      FROM generate_series(1, 5000)
      """);
    statement.Bind(1, -1);
    Assert.That(statement.Step(), Is.True);
    Assert.That(statement.GetString(0), Is.EqualTo("5000,4000,3000,2000,1000"));
    statement.Reset();
    statement.Bind(1, 1);
    Assert.That(statement.Step(), Is.True);
    Assert.That(statement.GetString(0), Is.EqualTo("1000,2000,3000,4000,5000"));
    Assert.That(Query("SELECT any_value(value ORDER BY value DESC) FROM generate_series(1, 5000)"), Is.EqualTo("5000"));
  }

  [TestCase("SELECT group_concat(name ORDER BY missing) FROM t")]
  [TestCase("SELECT group_concat(name ORDER BY sum(id)) FROM t")]
  [TestCase("SELECT upper(name ORDER BY id) FROM t")]
  [TestCase("SELECT group_concat(name ORDER BY id) OVER () FROM t")]
  public void InvalidOrderingIsNeverIgnored(string sql)
  {
    Exec("CREATE TABLE t(id INTEGER, name TEXT)");
    Assert.Throws<ZoneTreeSqlException>(() => Query(sql));
  }

  [Test]
  public void FilterGuardsBothValuesAndSortKeys()
  {
    Exec("CREATE TABLE t(id INTEGER, x TEXT); INSERT INTO t VALUES (1,'3'),(2,'BAD'),(3,'1')");
    const string sql = """
      SELECT group_concat(id ORDER BY json_extract(x, '$')) FILTER (WHERE id <> 2),
             group_concat(json_extract(x, '$') ORDER BY id) FILTER (WHERE id <> 2),
             group_concat(id ORDER BY json_extract(x, '$')) FILTER (WHERE 0)
      FROM t
      """;
    Assert.That(Query(sql), Is.EqualTo("3,1|3,1|NULL"));
    Session.QueryMemoryLimit = 65536;
    Assert.That(Query(sql), Is.EqualTo("3,1|3,1|NULL"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT group_concat(id ORDER BY json_extract(x, '$')) FROM t"));
  }

  [Test]
  public void OrderedRowsCountTowardsTheQueryBudget()
  {
    Session.QueryMemoryLimit = 4096;
    var error = Assert.Throws<ZoneTreeSqlException>(() =>
        Query("SELECT any_value(value ORDER BY value DESC) FROM generate_series(1, 5000)"));
    Assert.That(error.Message, Does.Contain("memory limit"));
  }

  [Test]
  public void FiltersKeepTheirComparisonCollations()
  {
    Exec("CREATE TABLE t(name TEXT); INSERT INTO t VALUES ('Alice'), ('alice')");
    Assert.That(Query("""
      SELECT count(*) FILTER (WHERE name = 'Alice'),
             count(*) FILTER (WHERE name COLLATE NOCASE = 'Alice'),
             count(*) FILTER (WHERE name COLLATE NOCASE IN ?1),
             count(*) FILTER (WHERE name IN ?1)
      FROM t
      """, (object)new[] { "Alice" }), Is.EqualTo("1|2|2|1"));
  }
}
