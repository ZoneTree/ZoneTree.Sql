namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Rules where PostgreSQL and SQL Server agree and SQLite gives a silent answer instead of an error: a zero divisor,
/// a column an aggregate query neither groups nor aggregates, and a value longer than its column's declared length.
/// </summary>
[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class StandardSemanticsTests(string storage) : SqlTestBase(storage)
{
  [TestCase("SELECT 1 / 0")]
  [TestCase("SELECT 5 % 0")]
  [TestCase("SELECT 1.0 / 0")]
  [TestCase("SELECT 5.5 % 0.0")]
  [TestCase("SELECT CAST(1 AS DECIMAL(5,2)) / 0")]
  [TestCase("SELECT CAST(1 AS DECIMAL(5,2)) % 0")]
  public void DivisionByZeroFails(string sql)
  {
    var e = Assert.Throws<ZoneTreeSqlException>(() => Query(sql));
    Assert.That(e.Message, Does.Contain("division by zero"));
  }

  [Test]
  public void DivisionByZeroFailsOnlyForRowsThatDivide()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, a INTEGER, b INTEGER, r REAL)");
    Exec("INSERT INTO t VALUES(1, 10, 2, 2.0), (2, 10, 0, 0.0), (3, 10, NULL, NULL), (4, 9, 3, 3.0)");
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT a / b FROM t"));
    Assert.That(Query("SELECT id, a / b FROM t WHERE b <> 0 ORDER BY id"), Is.EqualTo("1|5\n4|3"));
    Assert.That(Query("SELECT id, CASE WHEN b = 0 THEN -1 ELSE a / b END FROM t ORDER BY id"), Is.EqualTo("1|5\n2|-1\n3|NULL\n4|3"));
    Assert.That(Query("SELECT id, a / NULLIF(b, 0), a % NULLIF(b, 0), a / NULLIF(r, 0) FROM t ORDER BY id"),
        Is.EqualTo("1|5|0|5\n2|NULL|NULL|NULL\n3|NULL|NULL|NULL\n4|3|0|3"));
    // SQLite's % truncates real operands to integers: a divisor that truncates to zero is not a zero divisor.
    Assert.That(Query("SELECT 5.5 % 0.5"), Is.EqualTo("NULL"));
  }

  [TestCase("SELECT name, v FROM t GROUP BY name")]
  [TestCase("SELECT name, count(*) FROM t")]
  [TestCase("SELECT count(*) FROM t ORDER BY name")]
  [TestCase("SELECT name FROM t GROUP BY lower(name)")]
  [TestCase("SELECT name FROM t GROUP BY name HAVING v > 1")]
  [TestCase("SELECT name, min(v), max(v) FROM t")]
  public void AColumnAnAggregateQueryNeitherGroupsNorAggregatesFails(string sql)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT, v INTEGER)");
    Exec("INSERT INTO t VALUES(1, 'a', 1), (2, 'b', 2), (3, 'a', 3)");
    var e = Assert.Throws<ZoneTreeSqlException>(() => Query(sql));
    Assert.That(e.Message, Does.Contain("must appear in the GROUP BY clause or be used in an aggregate function"));
  }

  [Test]
  public void GroupedAggregatedOrNamedRowColumnsStillWork()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT, v INTEGER);
        CREATE TABLE u(id INTEGER PRIMARY KEY, tid INTEGER, x INTEGER);
        CREATE TABLE k(a INTEGER, b INTEGER, c TEXT, PRIMARY KEY(a, b));
        INSERT INTO t VALUES(1, 'a', 10), (2, 'b', 30), (3, 'a', 20);
        INSERT INTO u VALUES(1, 1, 5), (2, 1, 6), (3, 2, 7);
        INSERT INTO k VALUES(1, 1, 'x'), (1, 2, 'y');
        """);
    Assert.That(Query("SELECT name, count(*), sum(v) FROM t GROUP BY name ORDER BY name"), Is.EqualTo("a|2|30\nb|1|30"));
    Assert.That(Query("SELECT lower(name), count(*) FROM t GROUP BY lower(name) ORDER BY 1"), Is.EqualTo("a|2\nb|1"));
    // A single min() or max() names the row the other columns come from.
    Assert.That(Query("SELECT name, max(v) FROM t"), Is.EqualTo("b|30"));
    Assert.That(Query("SELECT name, id, min(v) FROM t GROUP BY name ORDER BY name"), Is.EqualTo("a|1|10\nb|2|30"));
    // A grouped primary key has one row of its table per group.
    Assert.That(Query("SELECT t.id, t.name, t.v, count(u.x) FROM t JOIN u ON u.tid = t.id GROUP BY t.id ORDER BY t.id"),
        Is.EqualTo("1|a|10|2\n2|b|30|1"));
    Assert.That(Query("SELECT * FROM t GROUP BY id ORDER BY id"), Is.EqualTo("1|a|10\n2|b|30\n3|a|20"));
    Assert.That(Query("SELECT a, b, c FROM k GROUP BY a, b ORDER BY b"), Is.EqualTo("1|1|x\n1|2|y"));
    // Not when the key belongs to another table, another FROM item of the same table, or is only partly grouped.
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT u.x, count(*) FROM t JOIN u ON u.tid = t.id GROUP BY t.id"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT p.name FROM t p JOIN t q ON q.id = p.id GROUP BY q.id"));
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT c FROM k GROUP BY a"));
  }

  [Test]
  public void RepeatingTheSameExtremumWithDifferentCasingStillNamesOneRow()
  {
    Exec("""
        CREATE TABLE sale(region TEXT, seller TEXT, amount INTEGER);
        INSERT INTO sale VALUES ('west','Ann',10), ('east','Bob',30), ('west','Cam',20);
        """);
    Assert.That(Query("""
        SELECT region, seller, MAX(amount) FROM sale
        GROUP BY region HAVING Max(amount) > 10 ORDER BY max(amount) DESC
        """), Is.EqualTo("east|Bob|30\nwest|Cam|20"));
    Assert.That(() => Query("SELECT seller, MAX(amount), max(amount + 1) FROM sale"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("must appear in the GROUP BY"));
  }

  [Test]
  public void GroupingByAnIntegerPrimaryKeyRecognizesItsRowidAliases()
  {
    Exec("""
        CREATE TABLE customer(name TEXT, id INTEGER PRIMARY KEY);
        CREATE TABLE sale(customer_id INTEGER);
        INSERT INTO customer VALUES ('Ann',10), ('Bob',20);
        INSERT INTO sale VALUES (10), (10);
        """);
    Assert.That(Query("""
        SELECT c.id, c.name, count(s.customer_id) FROM customer c LEFT JOIN sale s ON s.customer_id = c.id
        GROUP BY c._rowid_ ORDER BY c.id
        """), Is.EqualTo("10|Ann|2\n20|Bob|0"));
    Assert.That(Query("SELECT rowid, name FROM customer GROUP BY id ORDER BY oid"), Is.EqualTo("10|Ann\n20|Bob"));
    Assert.That(() => Query("SELECT b.name FROM customer a JOIN customer b ON a.id < b.id GROUP BY a.rowid"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("must appear in the GROUP BY"));
  }

  [Test]
  public void OnlyTheActualRowidDeterminesTheRowWhenAColumnShadowsAnAlias()
  {
    Exec("""
        CREATE TABLE sale(rowid INTEGER, amount INTEGER);
        INSERT INTO sale VALUES (1,10), (1,20);
        """);
    Assert.That(() => Query("SELECT amount FROM sale GROUP BY rowid"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("must appear in the GROUP BY"));
    Assert.That(Query("SELECT amount FROM sale GROUP BY _rowid_ ORDER BY amount"), Is.EqualTo("10\n20"));
  }

  [Test]
  public void GroupedPrimaryKeyDeterminesColumnsReadByCorrelatedSubqueries()
  {
    Exec("""
        CREATE TABLE customer(id INTEGER PRIMARY KEY, region INTEGER);
        CREATE TABLE sale(customer_id INTEGER);
        CREATE TABLE region(id INTEGER PRIMARY KEY, label TEXT);
        INSERT INTO customer VALUES (1, 20), (2, 10), (3, NULL);
        INSERT INTO sale VALUES (1), (1), (3);
        INSERT INTO region VALUES (10, 'east'), (20, 'west');
        """);
    const string sql = """
        SELECT c.id, (SELECT r.label FROM region r WHERE r.id = c.region), count(s.customer_id)
        FROM customer c LEFT JOIN sale s ON s.customer_id = c.id
        GROUP BY c.id ORDER BY c.id
        """;
    Assert.That(Query(sql), Is.EqualTo("1|west|2\n2|east|0\n3|NULL|1"));
    Assert.That(Query("""
        SELECT c.id FROM customer c GROUP BY c.id
        HAVING EXISTS (SELECT 1 FROM region r WHERE r.id = c.region) ORDER BY c.id
        """), Is.EqualTo("1\n2"));
    Assert.That(() => Query("""
        SELECT (SELECT b.region), count(*) FROM customer a JOIN customer b ON a.id < b.id GROUP BY a.id
        """), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("must appear in the GROUP BY"));
  }

  [Test]
  public void GroupingMustDistinguishThePrimaryKeysToSelectOtherColumns()
  {
    Exec("""
        CREATE TABLE account(tenant INTEGER, code TEXT, owner TEXT, PRIMARY KEY(tenant, code));
        INSERT INTO account VALUES (1,'a','Ann'), (1,'A','Bob');
        """);
    const string group = "FROM account GROUP BY tenant, code COLLATE NOCASE";
    Assert.That(Query("SELECT count(*) " + group), Is.EqualTo("2"));
    Assert.That(() => Query("SELECT owner, count(*) " + group),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("must appear in the GROUP BY"));
    Assert.That(Query("SELECT owner, count(*) FROM account GROUP BY tenant, code ORDER BY owner"),
        Is.EqualTo("Ann|1\nBob|1"));
  }

  [Test]
  public void GroupingUsesTheKeysOwnCollationForUniqueness()
  {
    Exec("""
        CREATE TABLE account(code TEXT COLLATE NOCASE, owner TEXT, PRIMARY KEY(code COLLATE BINARY));
        INSERT INTO account VALUES ('a','Ann'), ('A','Bob');
        """);
    Assert.That(() => Query("SELECT owner, count(*) FROM account GROUP BY code"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("must appear in the GROUP BY"));
    Assert.That(Query("SELECT owner, count(*) FROM account GROUP BY code COLLATE BINARY ORDER BY owner"),
        Is.EqualTo("Ann|1\nBob|1"));
  }

  [Test]
  public void ArithmeticOnTextFollowsTheTypesAsInSqlServer()
  {
    Exec("CREATE TABLE t(s TEXT, n INTEGER); INSERT INTO t VALUES('ab', 2)");
    // + joins two texts, NULL included, as || does.
    Assert.That(Query("SELECT '1' + '1', 'a' + 'b', s + 'c', s + s, 'x' + NULL FROM t"), Is.EqualTo("11|ab|abc|abab|NULL"));
    // A text literal beside a number converts to it.
    Assert.That(Query("SELECT '1' + 1, 2 * '3', '1.5' + 1, n + '1' FROM t"), Is.EqualTo("2|6|2.5|3"));
    string[] failing =
    [
      "SELECT '1' - '1'", "SELECT '1' * '2'", "SELECT 'a' / 'b'", "SELECT '7' % '2'",
      "SELECT 'a' + 1", "SELECT s + 1 FROM t", "SELECT n + s FROM t", "SELECT s - s FROM t",
    ];
    foreach (var sql in failing)
      Assert.Throws<ZoneTreeSqlException>(() => Query(sql), sql);
  }

  [Test]
  public void CastToASizedTypeCutsLongerValues()
  {
    Exec("CREATE TABLE t(s TEXT, b BLOB); INSERT INTO t VALUES('abcdef', x'01020304'), ('éèêë', x'01'), ('ab', NULL)");
    Assert.That(Query("SELECT CAST(s AS VARCHAR(3)), CAST(s AS CHAR(2)), length(CAST(b AS VARBINARY(2))) FROM t ORDER BY s"),
        Is.EqualTo("ab|ab|NULL\nabc|ab|2\néèê|éè|1"));
    Assert.That(Query("SELECT CAST('abcdef' AS NVARCHAR(4)), CAST(12345 AS VARCHAR(2)), CAST('ab' AS VARCHAR(5))"), Is.EqualTo("abcd|12|ab"));
    // A cut value fits a column of that length.
    Exec("CREATE TABLE u(v VARCHAR(3)); INSERT INTO u SELECT CAST(s AS VARCHAR(3)) FROM t");
    Assert.That(Query("SELECT v FROM u ORDER BY v"), Is.EqualTo("ab\nabc\néèê"));
  }

  [TestCase("SELECT name FROM t ORDER BY 'name'", "non-integer constant")]
  [TestCase("SELECT name FROM t ORDER BY 'name' COLLATE NOCASE DESC", "non-integer constant")]
  [TestCase("SELECT name FROM t ORDER BY id, 1.5", "non-integer constant")]
  [TestCase("SELECT name FROM t ORDER BY NULL", "non-integer constant")]
  [TestCase("SELECT name FROM t ORDER BY -2.5", "non-integer constant")]
  [TestCase("SELECT name FROM t ORDER BY 4294967297", "out of range")]
  [TestCase("SELECT name FROM t UNION SELECT name FROM t ORDER BY 'name'", "non-integer constant")]
  [TestCase("SELECT 'pending' UNION ALL SELECT name FROM t ORDER BY 'pending'", "non-integer constant")]
  [TestCase("SELECT id FROM t UNION ALL SELECT 1.5 ORDER BY 1.5", "non-integer constant")]
  [TestCase("SELECT NULL UNION ALL SELECT name FROM t ORDER BY NULL", "non-integer constant")]
  public void AConstantOrderByTermFails(string sql, string message)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT); INSERT INTO t VALUES(1, 'b'), (2, 'a')");
    var e = Assert.Throws<ZoneTreeSqlException>(() => Query(sql));
    Assert.That(e.Message, Does.Contain(message));
  }

  [Test]
  public void PositionsNamesAndExpressionsStillSort()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT); INSERT INTO t VALUES(1, 'b'), (2, 'a')");
    Assert.That(Query("SELECT name FROM t ORDER BY name"), Is.EqualTo("a\nb"));
    Assert.That(Query("SELECT name FROM t ORDER BY \"name\""), Is.EqualTo("a\nb"));
    Assert.That(Query("SELECT name FROM t ORDER BY 1 DESC"), Is.EqualTo("b\na"));
    Assert.That(Query("SELECT name AS n FROM t ORDER BY n"), Is.EqualTo("a\nb"));
    Assert.That(Query("SELECT name FROM t ORDER BY length(name), id DESC"), Is.EqualTo("a\nb"));
    Assert.That(Query("SELECT name FROM t UNION SELECT name FROM t ORDER BY 1"), Is.EqualTo("a\nb"));
    Assert.That(Query("SELECT 'pending' AS status UNION ALL SELECT name FROM t ORDER BY status"), Is.EqualTo("a\nb\npending"));
    Assert.That(Query("SELECT name FROM t ORDER BY ?1, id", "x"), Is.EqualTo("b\na"));
  }

  [Test]
  public void ConditionalResultsKeepTheNumberTypeBesideNumericTextLiterals()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, n INTEGER, s TEXT); INSERT INTO t VALUES(1, 5, 'x'), (2, NULL, 'y'), (3, 10, 'z')");
    // As in PostgreSQL, SQL Server and strict SQLite: integers, so they sort as numbers.
    Assert.That(Query("SELECT v, typeof(v) FROM (SELECT CASE WHEN n > 1 THEN n ELSE '7' END AS v FROM t) ORDER BY v"),
        Is.EqualTo("5|integer\n7|integer\n10|integer"));
    Assert.That(Query("SELECT coalesce(n, '0'), typeof(coalesce(n, '0')), ifnull(n, '-1'), iif(n > 6, n, '6') FROM t ORDER BY id"),
        Is.EqualTo("5|integer|5|6\n0|integer|-1|6\n10|integer|10|10"));
    Assert.That(Query("SELECT typeof(CASE WHEN n > 1 THEN n ELSE '7.5' END) FROM t WHERE id = 1"), Is.EqualTo("real"));
    // A label or a text column keeps the results text.
    Assert.That(Query("""
        SELECT CASE WHEN n > 1 THEN n ELSE 'small' END, typeof(CASE WHEN n > 1 THEN n ELSE 'small' END),
               typeof(CASE WHEN n > 1 THEN n ELSE s END)
        FROM t WHERE id = 1
        """), Is.EqualTo("5|text|text"));
  }

  [Test]
  public void ValuesLongerThanTheDeclaredLengthFail()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, v VARCHAR(3), c CHAR(3), n NVARCHAR(3), b VARBINARY(2), x TEXT);
        INSERT INTO t VALUES(1, 'abc', 'ab', 'ééé', x'0102', 'unlimited text');
        """);
    // Characters, not bytes: 'ééé' is six bytes in three characters. CHAR(3) is not padded.
    Assert.That(Query("SELECT v, c, n, length(b) FROM t"), Is.EqualTo("abc|ab|ééé|2"));
    string[] failing =
    [
      "INSERT INTO t(id, v) VALUES(2, 'abcd')",
      "INSERT INTO t(id, c) VALUES(2, 'abcd')",
      "INSERT INTO t(id, n) VALUES(2, 'éééé')",
      "INSERT INTO t(id, b) VALUES(2, x'010203')",
      "UPDATE t SET v = 'toolong' WHERE id = 1",
      "INSERT INTO t(id, v) VALUES(1, 'x') ON CONFLICT(id) DO UPDATE SET v = 'toolong'",
      "INSERT INTO t(id, v) SELECT 5, 'abcd'",
    ];
    foreach (var sql in failing)
    {
      var e = Assert.Throws<ZoneTreeSqlException>(() => Exec(sql), sql);
      Assert.That(e.Message, Does.Contain("value too long"), sql);
    }
    Assert.That(Query("SELECT id, v FROM t"), Is.EqualTo("1|abc"));
  }
}
