using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <remarks>Runs on an in-memory database and on a single-file database.</remarks>
[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class BasicSqlTests : SqlTestBase
{
  public BasicSqlTests(string storage)
      : base(storage)
  {
  }

  [Test]
  public void AStatementTellsItsKind()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    var kinds = new (string Sql, ZoneTreeSqlStatementKind Kind)[]
    {
      ("SELECT 1", ZoneTreeSqlStatementKind.Query),
      ("VALUES (1)", ZoneTreeSqlStatementKind.Query),
      ("WITH x AS (SELECT 1) SELECT * FROM x", ZoneTreeSqlStatementKind.Query),
      ("INSERT INTO t VALUES (1)", ZoneTreeSqlStatementKind.Insert),
      ("REPLACE INTO t VALUES (1)", ZoneTreeSqlStatementKind.Insert),
      ("UPDATE t SET id = 2 RETURNING id", ZoneTreeSqlStatementKind.Update),
      ("DELETE FROM t", ZoneTreeSqlStatementKind.Delete),
      ("CREATE INDEX i ON t (id)", ZoneTreeSqlStatementKind.Ddl),
      ("DROP TABLE t", ZoneTreeSqlStatementKind.Ddl),
      ("ALTER TABLE t ADD COLUMN v INTEGER", ZoneTreeSqlStatementKind.Ddl),
      ("BEGIN", ZoneTreeSqlStatementKind.Begin),
      ("END", ZoneTreeSqlStatementKind.Commit),
      ("ROLLBACK TO s", ZoneTreeSqlStatementKind.Rollback),
      ("SAVEPOINT s", ZoneTreeSqlStatementKind.Savepoint),
      ("RELEASE s", ZoneTreeSqlStatementKind.Release),
      ("PRAGMA foreign_keys", ZoneTreeSqlStatementKind.Pragma),
      ("EXPLAIN SELECT 1", ZoneTreeSqlStatementKind.Explain),
      ("REINDEX", ZoneTreeSqlStatementKind.Reindex),
      ("ANALYZE", ZoneTreeSqlStatementKind.Analyze),
      ("VACUUM", ZoneTreeSqlStatementKind.Vacuum),
    };
    foreach (var (sql, kind) in kinds)
    {
      using var s = Session.Prepare(sql);
      Assert.That(s.Kind, Is.EqualTo(kind), sql);
    }
  }

  [Test]
  public void SelectWithoutFrom()
  {
    Assert.That(Query("SELECT 1, 'a', 2.5, NULL"), Is.EqualTo("1|a|2.5|NULL"));
    Assert.That(Query("SELECT 1 + 2 * 3, 7 / 2, 7 % 3, -5"), Is.EqualTo("7|3|1|-5"));
    Assert.That(Query("SELECT 'a' || 'b', 1 = 1, 1 < 0"), Is.EqualTo("ab|1|0"));
  }

  [Test]
  public void CreateInsertSelect()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score REAL)");
    Exec("INSERT INTO t (name, score) VALUES ('ada', 9.5), ('grace', 8.0), ('linus', NULL)");
    Assert.That(Query("SELECT id, name, score FROM t"), Is.EqualTo("1|ada|9.5\n2|grace|8\n3|linus|NULL"));
    Assert.That(Query("SELECT name FROM t WHERE id = 2"), Is.EqualTo("grace"));
    Assert.That(Query("SELECT name FROM t WHERE id = ?", 3L), Is.EqualTo("linus"));
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("3"));
    Assert.That(Query("SELECT last_insert_rowid()"), Is.EqualTo("3"));
  }

  [Test]
  public void UpdateAndDelete()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
    for (var i = 1; i <= 10; ++i)
      Exec("INSERT INTO t VALUES (?, ?)", i, i * 10);
    Assert.That(Exec("UPDATE t SET v = v + 1 WHERE id <= 3"), Is.EqualTo(3));
    Assert.That(Query("SELECT v FROM t WHERE id IN (1, 2, 3, 4) ORDER BY id"), Is.EqualTo("11\n21\n31\n40"));
    Assert.That(Exec("DELETE FROM t WHERE v > 50"), Is.EqualTo(5));
    Assert.That(Query("SELECT count(*), sum(v), min(v), max(v) FROM t"), Is.EqualTo("5|153|11|50"));
    Exec("UPDATE t SET id = id + 100");
    Assert.That(Query("SELECT id FROM t ORDER BY id"), Is.EqualTo("101\n102\n103\n104\n105"));
  }

  [Test]
  public void SecondaryIndexes()
  {
    Exec("CREATE TABLE users (id INTEGER PRIMARY KEY, email TEXT NOT NULL UNIQUE, country TEXT, age INTEGER)");
    Exec("CREATE INDEX users_country_age ON users (country, age)");
    Exec("INSERT INTO users (email, country, age) VALUES ('a@x', 'tr', 30), ('b@x', 'us', 25), ('c@x', 'tr', 41), ('d@x', 'de', 30)");
    Assert.That(Query("SELECT id FROM users WHERE email = 'c@x'"), Is.EqualTo("3"));
    Assert.That(Query("SELECT email FROM users WHERE country = 'tr' AND age > 35"), Is.EqualTo("c@x"));
    Assert.That(Query("SELECT email FROM users WHERE country = 'tr' ORDER BY age DESC"), Is.EqualTo("c@x\na@x"));
    var e = Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO users (email, country, age) VALUES ('a@x', 'fr', 1)"));
    Assert.That(e.Message, Does.Contain("UNIQUE constraint failed: users.email"));
    Exec("UPDATE users SET country = 'fr' WHERE email = 'a@x'");
    Assert.That(Query("SELECT email FROM users WHERE country = 'fr'"), Is.EqualTo("a@x"));
    Assert.That(Query("SELECT email FROM users WHERE country = 'tr'"), Is.EqualTo("c@x"));
  }

  [Test]
  public void CompositePrimaryKey()
  {
    Exec("CREATE TABLE kv (a TEXT, b INTEGER, v TEXT, PRIMARY KEY (a, b))");
    Exec("INSERT INTO kv VALUES ('x', 2, 'x2'), ('x', 1, 'x1'), ('y', 1, 'y1')");
    Assert.That(Query("SELECT a, b, v FROM kv"), Is.EqualTo("x|1|x1\nx|2|x2\ny|1|y1"));
    Assert.That(Query("SELECT v FROM kv WHERE a = 'x' AND b = 2"), Is.EqualTo("x2"));
    Assert.That(Query("SELECT v FROM kv WHERE a = 'x' ORDER BY b DESC"), Is.EqualTo("x2\nx1"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO kv VALUES ('x', 1, 'dup')"));
  }

  [Test]
  public void GroupByAndHaving()
  {
    Exec("CREATE TABLE s (k TEXT, v INTEGER)");
    Exec("INSERT INTO s VALUES ('a', 1), ('b', 2), ('a', 3), ('c', 4), ('b', 5)");
    Assert.That(Query("SELECT k, sum(v), count(*) FROM s GROUP BY k ORDER BY k"), Is.EqualTo("a|4|2\nb|7|2\nc|4|1"));
    Assert.That(Query("SELECT k FROM s GROUP BY k HAVING sum(v) > 4 ORDER BY 1"), Is.EqualTo("b"));
    Assert.That(Query("SELECT avg(v) FROM s"), Is.EqualTo("3"));
    Assert.That(Query("SELECT count(DISTINCT k) FROM s"), Is.EqualTo("3"));
  }

  [Test]
  public void Joins()
  {
    Exec("CREATE TABLE a (id INTEGER PRIMARY KEY, name TEXT)");
    Exec("CREATE TABLE b (id INTEGER PRIMARY KEY, a_id INTEGER, v INTEGER)");
    Exec("INSERT INTO a VALUES (1, 'one'), (2, 'two'), (3, 'three')");
    Exec("INSERT INTO b VALUES (10, 1, 100), (11, 1, 101), (12, 2, 200)");
    Assert.That(Query("SELECT a.name, b.v FROM a JOIN b ON a.id = b.a_id ORDER BY b.v"), Is.EqualTo("one|100\none|101\ntwo|200"));
    Assert.That(Query("SELECT a.name, b.v FROM a LEFT JOIN b ON a.id = b.a_id ORDER BY a.id, b.v"), Is.EqualTo("one|100\none|101\ntwo|200\nthree|NULL"));
    Assert.That(Query("SELECT count(*) FROM a, b"), Is.EqualTo("9"));
    Assert.That(Query("SELECT a.name FROM a WHERE EXISTS (SELECT 1 FROM b WHERE b.a_id = a.id) ORDER BY 1"), Is.EqualTo("one\ntwo"));
    Assert.That(Query("SELECT name FROM a WHERE id IN (SELECT a_id FROM b) ORDER BY 1"), Is.EqualTo("one\ntwo"));
    Assert.That(Query("SELECT name, (SELECT count(*) FROM b WHERE b.a_id = a.id) FROM a ORDER BY id"), Is.EqualTo("one|2\ntwo|1\nthree|0"));
  }

  [Test]
  public void OrderLimitOffsetDistinct()
  {
    Exec("CREATE TABLE n (x INTEGER)");
    for (var i = 0; i < 100; ++i)
      Exec("INSERT INTO n VALUES (?)", i % 10);
    Assert.That(Query("SELECT DISTINCT x FROM n ORDER BY x DESC LIMIT 3"), Is.EqualTo("9\n8\n7"));
    Assert.That(Query("SELECT x FROM n ORDER BY x LIMIT 2 OFFSET 19"), Is.EqualTo("1\n2"));
    Assert.That(Query("SELECT x FROM n UNION SELECT x + 100 FROM n WHERE x < 2 ORDER BY 1 DESC LIMIT 3"), Is.EqualTo("101\n100\n9"));
  }

  [Test]
  public void SingleStoredColumnReadsNullsAndOlderLayouts()
  {
    Exec("CREATE TABLE readings (id INTEGER, day DATE, v REAL, PRIMARY KEY (id, day))");
    Exec("INSERT INTO readings VALUES (1, '2022-01-01', 2.5), (2, '2022-01-02', NULL)");
    Exec("ALTER TABLE readings ADD COLUMN score INTEGER DEFAULT 10");
    Exec("INSERT INTO readings VALUES (3, '2022-01-03', NULL, 4), (4, '2022-01-04', -1.5, NULL)");
    Assert.That(Query("SELECT v FROM readings"), Is.EqualTo("2.5\nNULL\nNULL\n-1.5"));
    Assert.That(Query("SELECT score FROM readings"), Is.EqualTo("10\n10\n4\nNULL"));
    Assert.That(Query("SELECT avg(score) FROM readings"), Is.EqualTo("8"));
    Assert.That(Query("SELECT id FROM readings WHERE score >= 5"), Is.EqualTo("1\n2"));
  }

  [Test]
  public void SingleIntegerProjectionResumesAtNullOverflowAndOlderRows()
  {
    Exec("""
      CREATE TABLE samples (id INTEGER PRIMARY KEY, note TEXT, a INTEGER, b INTEGER,
          c INTEGER, d INTEGER, e INTEGER, f INTEGER, g INTEGER)
      """);
    Exec("INSERT INTO samples (id) VALUES (4098)");
    // The projected column uses the second byte of the null bitmap.
    Exec("ALTER TABLE samples ADD COLUMN reading INTEGER DEFAULT 93");
    Exec("INSERT INTO samples (id, reading) SELECT value, -value FROM generate_series(1,4100) WHERE value <> 4098");
    Exec("UPDATE samples SET reading = NULL WHERE id = 21");
    Exec("UPDATE samples SET note = ? WHERE id = 2055", new string('x', 50000));
    using var q = Session.Prepare("SELECT reading FROM samples");
    for (var pass = 0; pass < 2; ++pass)
    {
      var id = 0;
      while (q.Step())
      {
        ++id;
        if (id == 21)
          Assert.That(q.GetValue(0).IsNull, Is.True);
        else
          Assert.That(q.GetInt64(0), Is.EqualTo(id == 4098 ? 93 : -id));
      }
      Assert.That(id, Is.EqualTo(4100));
      q.Reset();
    }
  }

  [Test]
  public void FixedWidthProjectionReadsMixedLayoutsAndPreservesDecimalBits()
  {
    Exec("CREATE TABLE readings (id INTEGER, seq INTEGER, note TEXT, amount DECIMAL, tag UUID, PRIMARY KEY (id, seq))");
    Exec("INSERT INTO readings VALUES (1, 1, 'old', 1.25, NULL)");
    Exec("ALTER TABLE readings ADD COLUMN factor REAL DEFAULT 2.5");
    var tag = Guid.Parse("a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11");
    const decimal amount = -123456789012345678901234.5670m;
    Exec("INSERT INTO readings VALUES (2, 1, ?, ?, ?, NULL), (3, 1, NULL, NULL, NULL, 0.5)",
        new string('x', 50000), amount, tag);
    using var q = Session.Prepare("SELECT id, factor, tag, amount FROM readings ORDER BY id, seq");
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetDouble(1), Is.EqualTo(2.5));
    Assert.That(q.GetValue(2).IsNull, Is.True);
    Assert.That(q.GetDecimal(3), Is.EqualTo(1.25m));
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetInt64(0), Is.EqualTo(2));
    Assert.That(q.GetValue(1).IsNull, Is.True);
    Assert.That(q.GetValue(2).Guid, Is.EqualTo(tag));
    Assert.That(decimal.GetBits(q.GetDecimal(3)), Is.EqualTo(decimal.GetBits(amount)));
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetDouble(1), Is.EqualTo(0.5));
    Assert.That(q.GetValue(2).IsNull, Is.True);
    Assert.That(q.GetValue(3).IsNull, Is.True);
    Assert.That(q.Step(), Is.False);
  }

  [Test]
  public void JoinedDecimalGroupsCombineSeparatedRunsAndResetBetweenExecutions()
  {
    Session.MaxDegreeOfParallelism = 1;
    Exec("CREATE TABLE accounts (id INTEGER PRIMARY KEY, label TEXT)");
    Exec("INSERT INTO accounts VALUES (1,'a'),(2,'b'),(3,'c')");
    Exec("CREATE TABLE payments (id INTEGER PRIMARY KEY, account INTEGER, note TEXT, amount DECIMAL(8,2))");
    Exec("""
      INSERT INTO payments VALUES (1,1,'a',1.25),(2,1,'b',2.50),(3,2,'c',NULL),
        (4,1,'d',-0.75),(5,NULL,'e',100),(6,3,'f',5),(7,4,'g',50)
      """);
    using var q = Session.Prepare("""
      SELECT a.id, SUM(p.amount), AVG(p.amount)
      FROM accounts a JOIN payments p ON a.id = p.account GROUP BY a.id ORDER BY a.id
      """);
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetInt64(0), Is.EqualTo(1));
    Assert.That(q.GetDecimal(1), Is.EqualTo(3m));
    Assert.That(q.GetDecimal(2), Is.EqualTo(1m));
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetInt64(0), Is.EqualTo(2));
    Assert.That(q.GetValue(1).IsNull, Is.True);
    Assert.That(q.GetValue(2).IsNull, Is.True);
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetDecimal(1), Is.EqualTo(5m));
    Assert.That(q.Step(), Is.False);
    q.Reset();
    Exec("UPDATE payments SET amount = NULL WHERE account = 1");
    Exec("UPDATE payments SET amount = 0.25 WHERE account = 2");
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetValue(1).IsNull, Is.True);
    Assert.That(q.GetValue(2).IsNull, Is.True);
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetDecimal(1), Is.EqualTo(0.25m));
    Assert.That(q.GetDecimal(2), Is.EqualTo(0.25m));
  }

  [Test]
  public void StoredComparisonsRebindAndSkipEmptyBatches()
  {
    Exec("CREATE TABLE readings (id INTEGER PRIMARY KEY, day DATE, score INTEGER)");
    Exec("INSERT INTO readings SELECT value, '2022-01-01', value FROM generate_series(1,6000)");
    Exec("INSERT INTO readings VALUES (6001, NULL, 6100), (6002, '2022-01-01', NULL), (6003, '2022-01-02', 6200)");
    using var q = Session.Prepare("SELECT id FROM readings WHERE day = ? AND ? < score ORDER BY id DESC");
    long[] Read(string day, long? cutoff)
    {
      q.Bind(1, day);
      if (cutoff.HasValue)
        q.Bind(2, cutoff.Value);
      else
        q.BindNull(2);
      var ids = new List<long>();
      while (q.Step())
        ids.Add(q.GetInt64(0));
      q.Reset();
      return ids.ToArray();
    }

    Assert.That(Read("2022-01-01", 5998), Is.EqualTo(new long[] { 6000, 5999 }));
    Assert.That(Read("2022-01-01", null), Is.Empty);
    Assert.That(Read("2022-01-02", 6000), Is.EqualTo(new long[] { 6003 }));
    Assert.That(Query("SELECT id FROM readings WHERE score <> 0 AND 3 >= score"), Is.EqualTo("1\n2\n3"));
  }

  [Test]
  public void TopNMatchesStableSortAcrossBatchesAndLayoutChanges()
  {
    Exec("CREATE TABLE scores (id INTEGER PRIMARY KEY, score INTEGER, name TEXT)");
    Exec("INSERT INTO scores SELECT value, value % 10, 'A' FROM generate_series(1,3000)");
    Exec("ALTER TABLE scores ADD COLUMN bonus INTEGER DEFAULT 1");
    Exec("""
      INSERT INTO scores SELECT value, CASE WHEN value % 197 = 0 THEN NULL ELSE value % 10 END,
          CASE WHEN value % 2 = 0 THEN 'a' ELSE 'B' END, 2 FROM generate_series(3001,8500)
      """);
    foreach (var order in new[]
    {
      "score DESC NULLS LAST, id DESC",
      "score ASC NULLS FIRST, id DESC",
      "score DESC NULLS FIRST, name COLLATE NOCASE",
      "name COLLATE NOCASE, score DESC",
      "bonus, id DESC",
      "score",
    })
    {
      var sql = "SELECT id, name FROM scores ORDER BY " + order;
      var sorted = Query(sql).Split('\n');
      Assert.That(Query(sql + " LIMIT 55 OFFSET 9"), Is.EqualTo(string.Join('\n', sorted.Skip(9).Take(55))), order);
    }
  }

  [Test]
  public void TopNClearsTheCutoffWhenAStatementRunsAgain()
  {
    Exec("CREATE TABLE scores (id INTEGER PRIMARY KEY, score INTEGER)");
    Exec("INSERT INTO scores SELECT value, value FROM generate_series(1,5000)");
    using var q = Session.Prepare("SELECT id FROM scores ORDER BY score DESC LIMIT ?");
    q.Bind(1, 1);
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetInt64(0), Is.EqualTo(5000L));
    q.Reset();
    Exec("UPDATE scores SET score = -id");
    q.Bind(1, 3);
    var ids = new List<long>();
    while (q.Step())
      ids.Add(q.GetInt64(0));
    Assert.That(ids, Is.EqualTo(new long[] { 1, 2, 3 }));
  }

  [Test]
  public void Transactions()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    Exec("BEGIN");
    Exec("INSERT INTO t VALUES (1, 'a')");
    Assert.That(Query("SELECT v FROM t"), Is.EqualTo("a"));
    Exec("ROLLBACK");
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("0"));
    Exec("BEGIN");
    Exec("INSERT INTO t VALUES (1, 'a')");
    Exec("SAVEPOINT s1");
    Exec("INSERT INTO t VALUES (2, 'b')");
    Exec("ROLLBACK TO s1");
    Exec("INSERT INTO t VALUES (3, 'c')");
    Exec("COMMIT");
    Assert.That(Query("SELECT id FROM t"), Is.EqualTo("1\n3"));
    // A failing statement in a transaction undoes only itself.
    Exec("BEGIN");
    Exec("INSERT INTO t VALUES (4, 'd')");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES (5, 'e'), (1, 'dup')"));
    Exec("COMMIT");
    Assert.That(Query("SELECT id FROM t"), Is.EqualTo("1\n3\n4"));
  }

  /// <summary>A failing DDL statement in a transaction undoes only itself too, the transaction's first included.</summary>
  [Test]
  public void AFailingDdlStatementInATransactionLeavesTheRestToCommit()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    Exec("BEGIN");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE nope ADD COLUMN c TEXT"));
    Exec("INSERT INTO t VALUES (1)");
    Exec("COMMIT");
    Assert.That(Session.InTransaction, Is.False);
    Assert.That(Query("SELECT id FROM t"), Is.EqualTo("1"));
    // Alone, and after a DDL statement that stands.
    Exec("BEGIN");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("DROP TABLE nope"));
    Exec("COMMIT");
    Exec("BEGIN");
    Exec("CREATE TABLE u (id INTEGER PRIMARY KEY)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE TABLE u (id INTEGER PRIMARY KEY)"));
    Exec("INSERT INTO u VALUES (2)");
    Exec("COMMIT");
    Assert.That(Query("SELECT id FROM u"), Is.EqualTo("2"));
    Exec("CREATE TABLE w (id INTEGER PRIMARY KEY)");
    Assert.That(Query("SELECT count(*) FROM w"), Is.EqualTo("0"));
  }

  [Test]
  public void ConflictClauses()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT UNIQUE)");
    Exec("INSERT INTO t VALUES (1, 'a'), (2, 'b')");
    Exec("INSERT OR IGNORE INTO t VALUES (1, 'x')");
    Assert.That(Query("SELECT v FROM t WHERE id = 1"), Is.EqualTo("a"));
    Exec("INSERT OR REPLACE INTO t VALUES (3, 'a')");
    Assert.That(Query("SELECT id, v FROM t"), Is.EqualTo("2|b\n3|a"));
    Exec("INSERT INTO t VALUES (2, 'z') ON CONFLICT (id) DO UPDATE SET v = excluded.v || '!'");
    Assert.That(Query("SELECT v FROM t WHERE id = 2"), Is.EqualTo("z!"));
    Assert.That(Query("INSERT INTO t VALUES (9, 'q') RETURNING id, v"), Is.EqualTo("9|q"));
  }

  [Test]
  public void CaseCastCoalesce()
  {
    Assert.That(Query("SELECT CASE WHEN 1 > 2 THEN 'a' ELSE 'b' END, CAST('12' AS INTEGER) + 1, coalesce(NULL, 3)"), Is.EqualTo("b|13|3"));
    Assert.That(Query("SELECT upper('abc'), length('héllo'), substr('hello', 2, 3), abs(-4)"), Is.EqualTo("ABC|5|ell|4"));
    Assert.That(Query("SELECT 'abc' LIKE 'A%', 'abc' GLOB 'A*', 5 BETWEEN 1 AND 10"), Is.EqualTo("1|0|1"));
  }

  /// <summary>
  /// LIKE with _, or with % past a prefix, suffix or substring, as SQLite matches it. A mismatch goes back to the
  /// last % only, so a pattern of many % matches in time that grows with the text and the pattern, not as their
  /// combinations, and needs no stack per %.
  /// </summary>
  [Test]
  public void LikeMatchesAPatternOfManyPercentsWithoutBacktrackingEach()
  {
    var cases = new (string Text, string Pattern, int Match)[]
    {
      ("abc", "a_c", 1), ("ac", "a_c", 0), ("ABC", "a_c", 1), ("héllo", "h_llo", 1), ("abbbc", "a%b%c", 1), ("acb", "a%b%c", 0),
      ("aXbXc", "%b%c", 1), ("abc", "%b%c%", 1), ("", "%%", 1), ("a", "_%", 1), ("", "_%", 0), ("abcabd", "%ab_", 1),
      ("abcab", "%ab_", 0), ("abab", "%ab%ab", 1), ("aab", "%a%ab", 1), ("ab", "%a%ab", 0), ("mississippi", "%iss%ip_i", 1),
    };
    foreach (var (text, pattern, match) in cases)
      Assert.That(Query("SELECT ? LIKE ?", text, pattern), Is.EqualTo(match == 1 ? "1" : "0"), $"'{text}' LIKE '{pattern}'");
    Assert.That(Query(@"SELECT 'a%c' LIKE 'a\%_' ESCAPE '\', 'abc' LIKE 'a\%_' ESCAPE '\'"), Is.EqualTo("1|0"));
    Assert.That(Query(@"SELECT 'a%c' LIKE 'a\%c' ESCAPE '\', 'a%cd' LIKE 'a\%c_' ESCAPE '\'"), Is.EqualTo("1|1"));
    var watch = System.Diagnostics.Stopwatch.StartNew();
    // Backtracking each % would try the ways to place 14 a's among 40, some 23 billion.
    Assert.That(Query("SELECT ? LIKE ?", new string('a', 40), string.Concat(Enumerable.Repeat("%a", 14)) + "%b"), Is.EqualTo("0"));
    Assert.That(Query("SELECT ? LIKE ?", new string('a', 20_000), string.Concat(Enumerable.Repeat("%a", 20_000))), Is.EqualTo("1"));
    Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
  }

  [Test]
  public void CommonTableExpressions()
  {
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 5) SELECT sum(x) FROM c"), Is.EqualTo("15"));
    Assert.That(Query("WITH t(a, b) AS (VALUES (1, 2), (3, 4)) SELECT b FROM t WHERE a = 3"), Is.EqualTo("4"));
  }

  /// <summary>
  /// A recursive CTE's LIMIT bounds the rows it produces and stops the recursion, and OFFSET skips rows from
  /// its result that still recur, as in SQLite; without them a recursion that never ends ran until it ran out
  /// of memory. ORDER BY, which in SQLite picks the queued row taken next, is refused.
  /// </summary>
  [Test]
  public void ARecursiveCtesLimitStopsTheRecursion()
  {
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c LIMIT 3) SELECT x FROM c"), Is.EqualTo("1\n2\n3"));
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c LIMIT 3 OFFSET 2) SELECT x FROM c"), Is.EqualTo("3\n4\n5"));
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c LIMIT 0) SELECT count(*) FROM c"), Is.EqualTo("0"));
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 5 LIMIT -1) SELECT count(*) FROM c"), Is.EqualTo("5"));
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c LIMIT ?1) SELECT sum(x) FROM c", 4), Is.EqualTo("10"));
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 1 UNION SELECT x % 3 + 1 FROM c LIMIT 10) SELECT x FROM c"), Is.EqualTo("1\n2\n3"));
    // A step of several rows: the result takes the first, in the order they come.
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT x * 10 FROM c LIMIT 5) SELECT x FROM c"),
        Is.EqualTo("1\n2\n10\n20\n100"));
    // The columns keep the common type of the parts.
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 0.5 FROM c LIMIT 4) SELECT x, typeof(x) FROM c"),
        Is.EqualTo("1|real\n1.5|real\n2|real\n2.5|real"));
    var e = Assert.Throws<ZoneTreeSqlException>(() => Query("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 3 ORDER BY 1) SELECT x FROM c"));
    Assert.That(e.Message, Does.Contain("ORDER BY in the recursive CTE c is not supported"));
  }

  [Test]
  public void SubqueriesCanStopASingleRecursiveReader()
  {
    const string definition = """
        WITH RECURSIVE c(x) AS (
          SELECT 1 UNION ALL SELECT CASE WHEN x>=3 THEN abs(-9223372036854775808) ELSE x+1 END FROM c
        )
        """;
    Assert.That(Query($"SELECT ({definition} SELECT x FROM c WHERE x>2)"), Is.EqualTo("3"));
    Assert.That(Query($"{definition} SELECT EXISTS(SELECT 1 FROM c WHERE x=3)"), Is.EqualTo("1"));
    Assert.That(Query($"SELECT 3 IN ({definition} SELECT x FROM c LIMIT 3)"), Is.EqualTo("1"));
  }

  [Test]
  public void ARecursiveReaderCanRestartForEachDefiningOuterRow()
  {
    Assert.That(Query("""
        SELECT (WITH RECURSIVE c(x) AS (
          SELECT g.value UNION ALL
          SELECT CASE WHEN x>=g.value+2 THEN abs(-9223372036854775808) ELSE x+1 END FROM c
        ) SELECT x FROM c LIMIT 1 OFFSET 2)
        FROM generate_series(1,3) AS g
        """), Is.EqualTo("3\n4\n5"));
  }

  [Test]
  public void AScalarRecursiveReaderStartsEveryAnchorWithTheSameDemand()
  {
    Assert.That(Query("""
        SELECT (WITH RECURSIVE c(x) AS (
          SELECT CASE WHEN value>g.value THEN abs(-9223372036854775808) ELSE value END
          FROM generate_series(g.value,10)
          UNION ALL SELECT x+1 FROM c LIMIT 5
        ) SELECT x FROM c)
        FROM generate_series(1,3) AS g
        """), Is.EqualTo("1\n2\n3"));
  }

  [Test]
  public void NestedReadersKeepTheDefiningRowsRecursiveResult()
  {
    var calls = 0;
    Database.CreateFunction("observe", 1, SqlType.Integer, args =>
    {
      ++calls;
      return args[0];
    });
    Assert.That(Query("""
        SELECT (WITH RECURSIVE c(x) AS (
          SELECT observe(g.value) UNION ALL SELECT x+1 FROM c LIMIT 3
        ) SELECT sum((SELECT x FROM c WHERE x>=h.value)) FROM generate_series(1,3) h)
        FROM generate_series(1,2) g
        """), Is.EqualTo("6\n7"));
    Assert.That(calls, Is.EqualTo(2));
  }

  [Test]
  public void OuterLimitStopsRecursionAfterFilteringAndSkippingRows()
  {
    foreach (var operation in new[] { "UNION", "UNION ALL" })
      Assert.That(Query($"""
          WITH RECURSIVE c(x) AS (
            SELECT 1 {operation}
            SELECT CASE WHEN x>=6 THEN abs(-9223372036854775808) ELSE x+1 END FROM c WHERE x<10
          ) SELECT x FROM c WHERE x%2=0 LIMIT 2 OFFSET 1
          """), Is.EqualTo("4\n6"));
  }

  [Test]
  public void ARecursiveStreamKeepsOnlyTheWorkingStepsAndReopensCleanly()
  {
    Session.QueryMemoryLimit = 4096;
    using var q = Session.Prepare("""
        WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c WHERE x<2000)
        SELECT x FROM c LIMIT ?1 OFFSET ?2
        """);
    q.Bind(1, 2);
    q.Bind(2, 1000);
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetInt64(0), Is.EqualTo(1001));
    q.Reset();
    q.Bind(1, 0);
    Assert.That(q.Step(), Is.False);
    q.Reset();
    q.Bind(1, 1);
    q.Bind(2, 0);
    Assert.That(q.Step(), Is.True);
    Assert.That(q.GetInt64(0), Is.EqualTo(1));
    Assert.That(q.Step(), Is.False);
  }

  [TestCase("SELECT DISTINCT x FROM c LIMIT 2")]
  [TestCase("SELECT x FROM c UNION ALL SELECT 5 LIMIT 2")]
  public void ASinglePassOverRecursiveRowsStopsBeforeTheNextStep(string consumer)
  {
    Assert.That(Query($"""
        WITH RECURSIVE c(x) AS (
          SELECT 1 UNION ALL SELECT CASE WHEN x=2 THEN abs(-9223372036854775808) ELSE x+1 END FROM c
        ) {consumer}
        """), Is.EqualTo("1\n2"));
  }

  [Test]
  public void ARecursiveConsumerStillHonorsMaterializationAndOrdering()
  {
    var calls = 0;
    Database.CreateFunction("observe", 1, SqlType.Integer, args =>
    {
      ++calls;
      return args[0];
    });
    const string body = "(SELECT observe(1) UNION ALL SELECT observe(x+1) FROM c WHERE x<4)";
    Assert.That(Query($"WITH RECURSIVE c(x) AS MATERIALIZED {body} SELECT x FROM c LIMIT 1"), Is.EqualTo("1"));
    Assert.That(calls, Is.EqualTo(4));
    Assert.That(Query($"WITH RECURSIVE c(x) AS {body} SELECT x FROM c ORDER BY x DESC LIMIT 1"), Is.EqualTo("4"));
    Assert.That(calls, Is.EqualTo(8));
    Assert.That(Query($"WITH RECURSIVE c(x) AS {body} SELECT x,(SELECT max(x) FROM c) FROM c LIMIT 1"), Is.EqualTo("1|4"));
    Assert.That(calls, Is.EqualTo(12));
    Assert.That(Query($"""
        WITH RECURSIVE c(x) AS {body}
        SELECT (SELECT max(x) FROM c WHERE x<=g.value) FROM generate_series(1,3) AS g
        """), Is.EqualTo("1\n2\n3"));
    Assert.That(calls, Is.EqualTo(16));
  }

  [Test]
  public void OuterLimitCanStopWithinARecursiveStep()
  {
    Session.QueryMemoryLimit = 4096;
    Assert.That(Query("""
        WITH RECURSIVE c(x) AS (
          SELECT value FROM generate_series(1,5000) UNION ALL SELECT x+1 FROM c
        ) SELECT x FROM c LIMIT 2 OFFSET 3
        """), Is.EqualTo("4\n5"));
    Assert.That(Query("""
        WITH RECURSIVE c(x) AS (
          SELECT 5000 UNION SELECT value FROM c,generate_series(1,c.x) LIMIT 4000 OFFSET 1
        ) SELECT x FROM c LIMIT 2 OFFSET 3
        """), Is.EqualTo("4\n5"));
  }

  [Test]
  public void RecursiveStepsResumeAcrossBatchesWhenAFilterNeedsMoreRows()
  {
    Assert.That(Query("""
        WITH RECURSIVE c(x) AS (
          SELECT 5000 UNION ALL
          SELECT CASE WHEN value>3000 THEN abs(-9223372036854775808) ELSE value END
          FROM c,generate_series(1,c.x)
        ) SELECT x FROM c WHERE x BETWEEN 100 AND 200 LIMIT 2
        """), Is.EqualTo("100\n101"));
    // Both batches must feed the following step, including rows skipped by the CTE.
    Assert.That(Query("""
        WITH RECURSIVE c(x) AS (
          SELECT value FROM generate_series(1,2050) UNION SELECT x+10000 FROM c WHERE x<10000
          LIMIT 4099 OFFSET 1
        ) SELECT x FROM c LIMIT 3 OFFSET 4096
        """), Is.EqualTo("12048\n12049\n12050"));
  }

  [Test]
  public void RecursiveLimitBoundsBothTheAnchorAndTheLastWorkingSet()
  {
    Session.QueryMemoryLimit = 4096;
    Assert.That(Query("""
        WITH RECURSIVE c(x) AS (
          SELECT value FROM generate_series(1,5000)
          UNION ALL SELECT x+1 FROM c LIMIT 3 OFFSET 2
        ) SELECT x FROM c
        """), Is.EqualTo("3\n4\n5"));
    Assert.That(Query("""
        WITH RECURSIVE c(x) AS (
          SELECT 5000
          UNION ALL SELECT value FROM c,generate_series(1,c.x) LIMIT 3 OFFSET 2
        ) SELECT x FROM c
        """), Is.EqualTo("2\n3\n4"));
    Assert.That(Query("""
        WITH RECURSIVE c(x) AS (
          SELECT 0
          UNION SELECT value/3 FROM c,generate_series(c.x,5000) LIMIT 3 OFFSET 2
        ) SELECT x FROM c
        """), Is.EqualTo("2\n3\n4"));
  }

  [TestCase("UNION")]
  [TestCase("UNION ALL")]
  public void RecursiveLimitClosesTheInputOnceEnoughRowsHaveBeenAccepted(string operation)
  {
    Assert.That(Query($"""
        WITH RECURSIVE c(x) AS (
          SELECT CASE WHEN value>3000 THEN abs(-9223372036854775808) ELSE value END
          FROM generate_series(1,5000)
          {operation} SELECT x+1 FROM c LIMIT 2 OFFSET 3
        ) SELECT x FROM c
        """), Is.EqualTo("4\n5"));
  }

  [Test]
  public void InsertSelectStopsItsRecursiveSourceBeforeBufferingWrites()
  {
    Exec("CREATE TABLE target(x INTEGER); INSERT INTO target VALUES(1)");
    Session.QueryMemoryLimit = 4096;
    Exec("""
        WITH RECURSIVE c(x) AS (
          SELECT x FROM target UNION ALL
          SELECT CASE WHEN x=5 THEN abs(-9223372036854775808) ELSE x+1 END FROM c
        ) INSERT INTO target SELECT x FROM c LIMIT 2 OFFSET 3
        """);
    Assert.That(Query("SELECT x FROM target ORDER BY rowid"), Is.EqualTo("1\n4\n5"));
  }

  [Test]
  public void InsertSelectKeepsReadingTheOriginalTargetDuringRecursion()
  {
    Exec("CREATE TABLE target(x INTEGER); INSERT INTO target VALUES(1)");
    Exec("""
        WITH RECURSIVE c(x) AS (
          SELECT x FROM target UNION ALL SELECT x+(SELECT count(*) FROM target t WHERE t.x<=c.x) FROM c LIMIT 4
        ) INSERT INTO target SELECT x FROM c
        """);
    Assert.That(Query("SELECT x FROM target ORDER BY rowid"), Is.EqualTo("1\n1\n2\n3\n4"));
  }

  [Test]
  public void RecursiveStepsCheckTheBudgetBeforeReadingAnotherBatch()
  {
    Session.QueryMemoryLimit = 4096;
    Exec("CREATE TABLE target(x INTEGER)");
    foreach (var operation in new[] { "UNION", "UNION ALL" })
    {
      var error = Assert.Throws<ZoneTreeSqlException>(() => Exec($"""
          WITH RECURSIVE c(x) AS (
            SELECT 5000
            {operation} SELECT CASE WHEN value>3000 THEN abs(-9223372036854775808) ELSE value END
              FROM c,generate_series(1,c.x)
          ) INSERT INTO target SELECT x FROM c
          """));
      // The first recursive batch already exceeds the budget. The next one would overflow.
      Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
      Assert.That(Query("SELECT count(*) FROM target"), Is.EqualTo("0"));
    }
  }

  [Test]
  public void RecursiveDistinctLimitCountsNewKeysAcrossChunksUnderTheirCollation()
  {
    Session.QueryMemoryLimit = 4096;
    Assert.That(Query("""
        WITH RECURSIVE c(x) AS (
          SELECT 'A' COLLATE NOCASE
          UNION SELECT CASE WHEN value<=2050 THEN 'a' ELSE CAST(value AS TEXT) END
            FROM c,generate_series(length(c.x),5000) LIMIT 2 OFFSET 1
        ) SELECT x FROM c
        """), Is.EqualTo("2051\n2052"));
  }

  /// <summary>
  /// A recursive CTE's columns have the common type of its two parts, as UNION ALL's columns do: a recursive part
  /// that makes wider values widens them. Other conversions require an explicit CAST.
  /// </summary>
  [Test]
  public void ARecursiveCteHasTheCommonTypeOfItsParts()
  {
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 0.5 FROM c WHERE x < 3) SELECT x, typeof(x) FROM c"),
        Is.EqualTo("1|real\n1.5|real\n2|real\n2.5|real\n3|real"));
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 1 UNION SELECT x + 0.5 FROM c WHERE x < 2) SELECT x FROM c"), Is.EqualTo("1\n1.5\n2"));
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 1.5 UNION ALL SELECT 2 FROM c WHERE x < 2) SELECT x, typeof(x) FROM c"),
        Is.EqualTo("1.5|real\n2|real"));
    Assert.That(Query("WITH RECURSIVE c(x, n) AS (SELECT NULL, 1 UNION ALL SELECT n * 2, n + 1 FROM c WHERE n < 3) SELECT x, typeof(x), n FROM c"),
        Is.EqualTo("NULL|null|1\n2|integer|2\n4|integer|3"));
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT CAST(1 AS TEXT) UNION ALL SELECT x || 'a' FROM c WHERE length(x) < 3) SELECT x, typeof(x) FROM c"),
        Is.EqualTo("1|text\n1a|text\n1aa|text"));
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 19223372036854775808 FROM c WHERE x < 30000) SELECT count(*), typeof(sum(x)) FROM c"),
        Is.EqualTo("2|real"));
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + ?1 FROM c WHERE x < 2) SELECT x FROM c", 0.5), Is.EqualTo("1\n1.5\n2"));
    Assert.That(Query("WITH RECURSIVE c(x) AS (SELECT x'01' UNION ALL SELECT CAST(5 AS BLOB) FROM c WHERE x = x'01') SELECT hex(x) FROM c"), Is.EqualTo("01\n35"));
    // Two recursive CTEs, the second over the first, and in a view.
    const string twice = "WITH RECURSIVE a(x) AS (SELECT 1 UNION ALL SELECT x + 0.5 FROM a WHERE x < 2), " +
        "b(y) AS (SELECT 0 UNION ALL SELECT y + (SELECT max(x) FROM a) FROM b WHERE y < 2) SELECT y, typeof(y) FROM b";
    Assert.That(Query(twice), Is.EqualTo("0|real\n2|real"));
    Exec("CREATE VIEW v AS " + twice);
    Assert.That(Query("SELECT * FROM v"), Is.EqualTo("0|real\n2|real"));
  }

  [Test]
  public void DdlChanges()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT)");
    Exec("INSERT INTO t VALUES (1, 'x')");
    Exec("ALTER TABLE t ADD COLUMN b INTEGER DEFAULT 7");
    Assert.That(Query("SELECT id, a, b FROM t"), Is.EqualTo("1|x|7"));
    Exec("INSERT INTO t VALUES (2, 'y', 8)");
    Assert.That(Query("SELECT b FROM t ORDER BY id"), Is.EqualTo("7\n8"));
    Exec("CREATE INDEX t_b ON t (b)");
    Assert.That(Query("SELECT id FROM t WHERE b = 8"), Is.EqualTo("2"));
    Exec("DROP INDEX t_b");
    Exec("ALTER TABLE t RENAME TO u");
    Assert.That(Query("SELECT count(*) FROM u"), Is.EqualTo("2"));
    Exec("DROP TABLE u");
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT * FROM u"));
  }

  // GLOB matches characters, not UTF-16 units, as LIKE does: '?' and a set each take one
  // character, also outside the Basic Multilingual Plane.
  [Test]
  public void GlobMatchesCharactersOutsideTheBasicPlane()
  {
    Assert.That(Query("SELECT '😀' GLOB '?', '😀' GLOB '??', 'x😀y' GLOB 'x?y', '😀' GLOB '[^a]', '😀' GLOB '[😀]', '😁' GLOB '[😀-😂]'"),
        Is.EqualTo("1|0|1|1|1|1"));
  }

  // Execute returns the rows the last DML statement changed, as its documentation says,
  // even when a query or a schema change follows it in the same text.
  [Test]
  public void ExecuteReturnsTheLastDmlCountWhenOtherStatementsFollow()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
    Assert.That(Session.Execute("INSERT INTO t VALUES (1,1),(2,2),(3,3); SELECT 1"), Is.EqualTo(3));
    Assert.That(Session.Execute("UPDATE t SET v = 0; CREATE INDEX t_v ON t(v)"), Is.EqualTo(3));
  }
}
