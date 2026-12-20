using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// An aggregate grouped by a table's primary key over a join aggregates the other side first, by its join columns,
/// and the table joins one group per key (Planner.AggregateFirst). Results must match the aggregate over the join.
/// </summary>
public sealed class EagerAggregateTests : SqlTestBase
{
  [SetUp]
  public void CreateTables()
  {
    Exec("CREATE TABLE customer (id INTEGER PRIMARY KEY, name TEXT, region INTEGER)");
    Exec("CREATE TABLE payment (id INTEGER PRIMARY KEY, customer_id INTEGER, amount DECIMAL(5,2), note TEXT)");
    // 4 has no payment, 5 shares region 1 with 1. Payment 6 has no customer, 7 a missing one.
    Exec("INSERT INTO customer VALUES (1, 'ann', 1), (2, 'bob', 2), (3, 'cid', 3), (4, 'dan', 4), (5, 'eve', 1)");
    Exec("""
        INSERT INTO payment VALUES
          (1, 1, 1.50, 'a'), (2, 1, 2.25, 'b'), (3, 2, NULL, 'c'), (4, 3, 4.00, 'special requests'),
          (5, 3, 0.75, NULL), (6, NULL, 9.99, 'd'), (7, 99, 5.00, 'e'), (8, 5, 3.00, 'f')
        """);
  }

  string Plan(string sql)
  {
    using var q = Session.Prepare("EXPLAIN QUERY PLAN " + sql);
    var lines = new List<string>();
    while (q.Step())
      lines.Add(q.GetValue(3).ToString());
    return string.Join("\n", lines);
  }

  /// <summary>Whether the plan aggregates below its join: an aggregate's line follows the join's.</summary>
  bool AggregatesFirst(string sql)
  {
    var plan = Plan(sql);
    var join = plan.IndexOf("JOIN", StringComparison.Ordinal);
    return join >= 0 && plan.IndexOf("AGGREGATE", join, StringComparison.Ordinal) > join;
  }

  [Test]
  public void InnerJoinSumsPerCustomer()
  {
    const string sql = "SELECT c.id, SUM(p.amount) FROM customer c JOIN payment p ON p.customer_id = c.id GROUP BY c.id ORDER BY c.id";
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("1|3.75\n2|NULL\n3|4.75\n5|3.00"));
  }

  [Test]
  public void TableOnTheRightOfAnInnerJoin()
  {
    const string sql = "SELECT c.id, count(*), max(p.amount) FROM payment p JOIN customer c ON p.customer_id = c.id GROUP BY c.id ORDER BY c.id";
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("1|2|2.25\n2|1|NULL\n3|2|4.00\n5|1|3.00"));
  }

  [Test]
  public void CommaJoinWithFilterOnTheOtherSide()
  {
    const string sql = """
        SELECT c.id, c.name, count(p.amount) FROM customer c, payment p
        WHERE p.customer_id = c.id AND p.amount > 1 GROUP BY c.id ORDER BY c.id
        """;
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("1|ann|2\n3|cid|1\n5|eve|1"));
  }

  [Test]
  public void LeftJoinFillsUnmatchedRows()
  {
    const string sql = """
        SELECT c.id, count(p.amount), count(*), sum(p.amount), total(p.amount), min(p.note), max(p.id), count(DISTINCT p.note)
        FROM customer c LEFT JOIN payment p ON p.customer_id = c.id AND p.note NOT LIKE '%special%'
        GROUP BY c.id ORDER BY c.id
        """;
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo(
        "1|2|2|3.75|3.75|a|2|2\n" +
        "2|0|1|NULL|0|c|3|1\n" +
        "3|0|1|NULL|0|NULL|NULL|0\n" +
        "4|0|1|NULL|0|NULL|NULL|0\n" +
        "5|1|1|3.00|3|f|8|1"));
  }

  [Test]
  public void LeftJoinCountsForTheOrdersQuery()
  {
    const string sql = """
        SELECT n, count(*) FROM (
          SELECT c.id, count(p.id) AS n FROM customer c LEFT OUTER JOIN payment p
          ON c.id = p.customer_id AND p.note NOT LIKE '%special%requests%' GROUP BY c.id
        ) counts GROUP BY n ORDER BY n
        """;
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("0|2\n1|2\n2|1"));
  }

  [TestCase("sum(CAST(p.amount AS REAL) * p.id)", "1|6\n2|NULL\n3|19.75\n5|24")]
  [TestCase("sum(p.amount * p.id)", "1|6.00\n2|NULL\n3|19.75\n5|24.00")]
  [TestCase("sum((p.id + 1) * (p.id - 1))", "1|3\n2|8\n3|39\n5|63")]
  [TestCase("sum(p.id / 100.0)", "1|0.03\n2|0.03\n3|0.09\n5|0.08")]
  [TestCase("sum(p.id % (1 + 2))", "1|3\n2|0\n3|3\n5|2")]
  [TestCase("sum(round(p.amount * p.id))", "1|7\n2|NULL\n3|20\n5|24")]
  [TestCase("sum(abs(p.id))", "1|3\n2|3\n3|9\n5|8")]
  [TestCase("sum(CASE WHEN p.note = 'a' THEN -p.id ELSE p.id END)", "1|1\n2|3\n3|9\n5|8")]
  [TestCase("sum(CAST(p.id AS DECIMAL(10,2)))", "1|3.00\n2|3.00\n3|9.00\n5|8.00")]
  [TestCase("group_concat(p.id ORDER BY p.id)", "1|1,2\n2|3\n3|4,5\n5|8")]
  [TestCase("count(DISTINCT substr(replace(p.note, 'a', 'b'), 1, 1))", "1|1\n2|1\n3|1\n5|1")]
  public void ExpressionsAggregateBeforeTheInnerJoin(string expression, string expected)
  {
    var sql = $"""
        SELECT c.id, {expression} FROM customer c JOIN payment p ON p.customer_id = c.id
        GROUP BY c.id ORDER BY c.id
        """;
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo(expected));
    // Both keys are equal, but grouping across the two tables keeps the join first.
    var reference = sql.Replace("GROUP BY c.id", "GROUP BY c.id, p.customer_id");
    Assert.That(AggregatesFirst(reference), Is.False, Plan(reference));
    Assert.That(Query(reference), Is.EqualTo(expected));
  }

  [Test]
  public void TimestampDatesAggregateBeforeTheJoin()
  {
    Exec("""
        CREATE TABLE entry(customer_id INTEGER, created TIMESTAMP);
        INSERT INTO entry VALUES (1,'2026-04-04 01:00:00'), (1,'2026-04-04 02:00:00'),
                                 (1,'2026-04-05 01:00:00'), (99,'2026-04-06 01:00:00');
        """);
    const string sql = """
        SELECT c.id, count(DISTINCT CAST(e.created AS DATE))
        FROM customer c JOIN entry e ON e.customer_id = c.id GROUP BY c.id
        """;
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("1|2"));
  }

  [TestCase("group_concat(e.payload)", "cannot convert BLOB")]
  [TestCase("sum(CAST(e.amount AS REAL))", "cannot cast TEXT")]
  [TestCase("sum(CAST(e.amount AS DECIMAL))", "cannot cast TEXT")]
  [TestCase("max(CAST(e.amount AS BOOLEAN))", "cannot cast TEXT")]
  [TestCase("max(CAST(e.code AS INTEGER))", "cannot cast UUID")]
  [TestCase("max(CAST(e.code AS BOOLEAN))", "cannot cast UUID")]
  public void FallibleConversionsStayAfterTheJoin(string expression, string error)
  {
    Exec("""
        CREATE TABLE entry(customer_id INTEGER, payload BLOB, code UUID, amount TEXT);
        INSERT INTO entry VALUES (1, NULL, NULL, NULL), (99, X'01', '11111111-2222-3333-4444-555555555555','bad');
        """);
    var sql = $"""
        SELECT c.id, {expression} FROM customer c JOIN entry e ON e.customer_id = c.id GROUP BY c.id
        """;
    Assert.That(AggregatesFirst(sql), Is.False, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("1|NULL"));
    Exec("INSERT INTO customer VALUES (99, 'new', 1)");
    Assert.That(() => Query(sql), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains(error));
  }

  [Test]
  public void SafeBuiltInsAggregateBeforeTheJoin()
  {
    Exec("UPDATE payment SET note = ' A ' WHERE id = 2");
    const string sql = """
        SELECT c.id, count(DISTINCT lower(trim(p.note))), sum(round(abs(p.amount))),
               count(*) FILTER (WHERE length(coalesce(p.note, '')) > 0)
        FROM customer c JOIN payment p ON p.customer_id = c.id
        GROUP BY c.id ORDER BY c.id
        """;
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("1|1|4|2\n2|1|NULL|1\n3|1|5|1\n5|1|3|1"));
  }

  [Test]
  public void LeftJoinRecognizesFunctionsThatPropagateTheMissingRow()
  {
    const string sql = """
        SELECT c.id, count(lcase(trim(p.note))), max(upper(p.note))
        FROM customer c LEFT JOIN payment p ON p.customer_id = c.id
        GROUP BY c.id ORDER BY c.id
        """;
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("1|2|B\n2|1|C\n3|1|SPECIAL REQUESTS\n4|0|NULL\n5|1|F"));
  }

  [Test]
  public void SafeWrapperDoesNotMoveJsonParsingBeforeTheJoin()
  {
    Exec("""
        CREATE TABLE event(customer_id INTEGER, payload TEXT);
        INSERT INTO event VALUES (1, '{"country":"CA"}'), (99, 'invalid');
        """);
    const string sql = """
        SELECT c.id, max(lower(json_extract(e.payload, '$.country')))
        FROM customer c JOIN event e ON e.customer_id = c.id GROUP BY c.id
        """;
    Assert.That(AggregatesFirst(sql), Is.False, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("1|ca"));
    Exec("UPDATE event SET customer_id = 1 WHERE customer_id = 99");
    Assert.That(() => Query(sql), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("malformed JSON"));
  }

  [Test]
  public void ApplicationOverrideOfLowerOnlySeesJoinedRows()
  {
    var sawUnmatched = false;
    Database.CreateFunction("lower", 1, SqlType.Text, args =>
    {
      if (!args[0].IsNull && args[0].TextValue == "e")
        sawUnmatched = true;
      return args[0];
    });
    const string sql = """
        SELECT c.id, count(lower(p.note)) FROM customer c JOIN payment p ON p.customer_id = c.id
        GROUP BY c.id ORDER BY c.id
        """;
    Assert.That(AggregatesFirst(sql), Is.False, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("1|2\n2|1\n3|1\n5|1"));
    Assert.That(sawUnmatched, Is.False);
  }

  [TestCase("/", "1|25\n2|10")]
  [TestCase("%", "1|0\n2|0")]
  public void ZeroDivisorsOnlyFailOnJoinedRows(string op, string expected)
  {
    Exec("CREATE TABLE sale(customer_id INTEGER, price INTEGER, units INTEGER)");
    Exec("INSERT INTO sale VALUES (1, 42, 2), (1, 12, 3), (2, 20, 2), (99, 5, 0), (NULL, 2, 0)");
    var sql = $"""
        SELECT c.id, sum(s.price {op} s.units) FROM customer c JOIN sale s ON s.customer_id = c.id
        GROUP BY c.id ORDER BY c.id
        """;
    Assert.That(AggregatesFirst(sql), Is.False, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo(expected));
    Assert.That(AggregatesFirst(sql.Replace("s.units", "0")), Is.False);
    Exec("INSERT INTO sale VALUES (2, 4, 0)");
    var error = Assert.Throws<ZoneTreeSqlException>(() => Query(sql));
    Assert.That(error.Message, Does.Contain("division by zero"));
  }

  [Test]
  public void VirtualColumnsDoNotPreventEarlyTotals()
  {
    Exec("CREATE TABLE entry(customer_id INTEGER, amount INTEGER, fee INTEGER AS (amount / 10) VIRTUAL)");
    Exec("INSERT INTO entry(customer_id, amount) VALUES (1, 7), (1, 5), (99, 1)");
    const string sql = """
        SELECT c.id, sum(e.amount) FROM customer c JOIN entry e ON e.customer_id = c.id
        GROUP BY c.id
        """;
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("1|12"));

    Exec("INSERT INTO entry(customer_id, amount) VALUES (1, 9223372036854775807)");
    var error = Assert.Throws<ZoneTreeSqlException>(() => Query(sql));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Range));
    Assert.That(error.Message, Does.Contain("integer overflow"));
  }

  [Test]
  public void AggregateFiltersAndSortKeysOnlySeeRowsThatJoin()
  {
    Exec("CREATE TABLE entry(customer_id INTEGER, seq TEXT)");
    Exec("INSERT INTO entry VALUES (1, '12'), (1, '3'), (2, '4'), (99, 'invalid')");
    const string sql = """
        SELECT c.id, count(*) FILTER (WHERE CAST(e.seq AS INTEGER) > 3),
               group_concat(e.seq ORDER BY CAST(e.seq AS INTEGER))
        FROM customer c JOIN entry e ON e.customer_id = c.id
        GROUP BY c.id ORDER BY c.id
        """;
    Assert.That(Query(sql), Is.EqualTo("1|1|3,12\n2|1|4"));
  }

  [Test]
  public void LeftJoinSkipsBadNumbersOnUnmatchedRows()
  {
    Exec("CREATE TABLE entry(customer_id INTEGER, amount TEXT)");
    Exec("INSERT INTO entry VALUES (1, '12'), (1, '3'), (2, '4'), (99, 'invalid')");
    const string sql = """
        SELECT c.id, sum(CAST(e.amount AS INTEGER)) FROM customer c LEFT JOIN entry e ON e.customer_id = c.id
        GROUP BY c.id ORDER BY c.id
        """;
    Assert.That(Query(sql), Is.EqualTo("1|15\n2|4\n3|NULL\n4|NULL\n5|NULL"));
  }

  [Test]
  public void SharedJoinValuesGiveEachRowTheGroup()
  {
    Exec("CREATE TABLE target (region INTEGER, goal INTEGER)");
    Exec("INSERT INTO target VALUES (1, 10), (1, 20), (2, 5), (NULL, 7)");
    const string sql = "SELECT c.id, sum(t.goal), count(*) FROM customer c JOIN target t ON t.region = c.region GROUP BY c.id ORDER BY c.id";
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("1|30|2\n2|5|1\n5|30|2"));
    const string left = "SELECT c.id, sum(t.goal), count(t.goal) FROM customer c LEFT JOIN target t ON t.region = c.region GROUP BY c.id ORDER BY c.id";
    Assert.That(Query(left), Is.EqualTo("1|30|2\n2|5|1\n3|NULL|0\n4|NULL|0\n5|30|2"));
  }

  [Test]
  public void ThreeTablesAggregateTheOtherTwo()
  {
    Exec("CREATE TABLE item (payment_id INTEGER, qty INTEGER)");
    Exec("INSERT INTO item VALUES (1, 2), (1, 3), (2, 4), (4, 1), (7, 8), (8, 6)");
    const string sql = """
        SELECT c.id, sum(i.qty), count(DISTINCT p.id) FROM customer c
        JOIN payment p ON p.customer_id = c.id JOIN item i ON i.payment_id = p.id
        GROUP BY c.id ORDER BY c.id
        """;
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("1|9|2\n3|1|1\n5|6|1"));
  }

  [Test]
  public void TextKeysJoinUnderTheGroupingCollation()
  {
    Exec("CREATE TABLE tag (name TEXT COLLATE NOCASE PRIMARY KEY)");
    Exec("CREATE TABLE tagged (tag TEXT COLLATE NOCASE, weight INTEGER)");
    Exec("INSERT INTO tag VALUES ('Red'), ('blue'), ('green')");
    Exec("INSERT INTO tagged VALUES ('red', 1), ('RED', 2), ('Blue', 4), ('pink', 8)");
    const string sql = "SELECT t.name, sum(x.weight) FROM tag t LEFT JOIN tagged x ON x.tag = t.name GROUP BY t.name ORDER BY t.name";
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("blue|4\ngreen|NULL\nRed|3"));
  }

  [Test]
  public void BareColumnsTakeTheExtremumRow()
  {
    const string sql = """
        SELECT c.id, c.name, max(p.amount), p.note FROM customer c JOIN payment p ON p.customer_id = c.id
        WHERE p.amount IS NOT NULL GROUP BY c.id ORDER BY c.id
        """;
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("1|ann|2.25|b\n3|cid|4.00|special requests\n5|eve|3.00|f"));
  }

  [Test]
  public void HavingFiltersTheGroups()
  {
    const string sql = "SELECT c.id, sum(p.amount) FROM customer c JOIN payment p ON p.customer_id = c.id GROUP BY c.id HAVING sum(p.amount) > 3.5 ORDER BY c.id";
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("1|3.75\n3|4.75"));
  }

  [Test]
  public void OuterReferencesFilterTheOtherSide()
  {
    const string sql = """
        SELECT x.id, (SELECT max(s) FROM (
          SELECT c.id, sum(p.amount) AS s FROM customer c JOIN payment p ON p.customer_id = c.id
          WHERE p.id <= x.id GROUP BY c.id))
        FROM customer x ORDER BY x.id
        """;
    // EXPLAIN shows no subquery plan. A constant in place of the outer column reads no column either.
    const string inner = "SELECT c.id, sum(p.amount) AS s FROM customer c JOIN payment p ON p.customer_id = c.id WHERE p.id <= 3 GROUP BY c.id";
    Assert.That(AggregatesFirst(inner), Is.True, Plan(inner));
    Assert.That(Query(sql), Is.EqualTo("1|1.50\n2|3.75\n3|3.75\n4|4.00\n5|4.75"));
  }

  [Test]
  public void SemiJoinWithoutAggregates()
  {
    const string sql = "SELECT c.id FROM customer c JOIN payment p ON p.customer_id = c.id GROUP BY c.id ORDER BY c.id";
    Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo("1\n2\n3\n5"));
  }

  [TestCase("SELECT c.id, sum(p.amount) FROM customer c JOIN payment p ON p.customer_id = c.id WHERE c.region = 1 GROUP BY c.id ORDER BY c.id",
      "1|3.75\n5|3.00")]
  [TestCase("SELECT c.region, sum(p.amount) FROM customer c JOIN payment p ON p.customer_id = c.id GROUP BY c.region ORDER BY c.region",
      "1|6.75\n2|NULL\n3|4.75")]
  [TestCase("SELECT c.id, sum(p.amount * c.region) FROM customer c JOIN payment p ON p.customer_id = c.id GROUP BY c.id ORDER BY c.id",
      "1|3.75\n2|NULL\n3|14.25\n5|3.00")]
  [TestCase("SELECT c.id, sum(p.amount) FROM customer c LEFT JOIN payment p ON p.customer_id = c.id WHERE p.note IS NULL GROUP BY c.id ORDER BY c.id",
      "3|0.75\n4|NULL")]
  [TestCase("SELECT c.id, sum(coalesce(p.amount, 1)) FROM customer c LEFT JOIN payment p ON p.customer_id = c.id GROUP BY c.id ORDER BY c.id",
      "1|3.75\n2|1\n3|4.75\n4|1\n5|3.00")]
  [TestCase("SELECT c.id, count(lower(coalesce(p.note, ''))) FROM customer c LEFT JOIN payment p ON p.customer_id = c.id GROUP BY c.id ORDER BY c.id",
      "1|2\n2|1\n3|2\n4|1\n5|1")]
  [TestCase("SELECT p.customer_id, sum(c.region) FROM customer c RIGHT JOIN payment p ON p.customer_id = c.id GROUP BY p.customer_id ORDER BY p.customer_id",
      "NULL|NULL\n1|2\n2|2\n3|6\n5|1\n99|NULL")]
  [TestCase("SELECT c.id, sum(p.amount) FROM customer c JOIN payment p ON p.customer_id = c.id + 0 GROUP BY c.id ORDER BY c.id",
      "1|3.75\n2|NULL\n3|4.75\n5|3.00")]
  public void ShapesThatKeepTheJoinFirst(string sql, string expected)
  {
    Assert.That(AggregatesFirst(sql), Is.False, Plan(sql));
    Assert.That(Query(sql), Is.EqualTo(expected));
  }

  [Test]
  public void MatchesTheAggregateOverTheJoin()
  {
    Exec("CREATE TABLE a (id INTEGER PRIMARY KEY, k INTEGER)");
    Exec("CREATE TABLE b (k INTEGER, v INTEGER, w REAL)");
    var random = new Random(7);
    for (var i = 0; i < 300; ++i)
      Exec("INSERT INTO a VALUES (?1, ?2)", i, random.Next(5) == 0 ? null : random.Next(120));
    for (var i = 0; i < 2000; ++i)
      Exec("INSERT INTO b VALUES (?1, ?2, ?3)", random.Next(10) == 0 ? null : random.Next(150),
          random.Next(8) == 0 ? null : random.Next(-50, 50), random.NextDouble());
    foreach (var join in new[] { "JOIN", "LEFT JOIN" })
    {
      var sql = $"""
          SELECT a.id, count(b.v), count(*), sum(b.v), min(b.v), max(b.v), avg(b.v), total(b.w),
                 max(abs(b.w)), min(round(b.w, 2)), count(sign(b.v))
          FROM a {join} b ON b.k = a.k GROUP BY a.id ORDER BY a.id
          """;
      // Grouping by an expression keeps the join first.
      var reference = sql.Replace("a.id, count", "a.id + 0, count").Replace("GROUP BY a.id ORDER BY a.id", "GROUP BY a.id + 0 ORDER BY 1");
      Assert.That(AggregatesFirst(sql), Is.True, Plan(sql));
      Assert.That(AggregatesFirst(reference), Is.False, Plan(reference));
      Assert.That(Query(sql), Is.EqualTo(Query(reference)), join);
    }
  }
}
