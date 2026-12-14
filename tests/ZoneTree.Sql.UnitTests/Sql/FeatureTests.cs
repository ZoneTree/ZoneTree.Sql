namespace ZoneTree.Sql.UnitTests.Sql;

/// <remarks>Runs on an in-memory database and on a single-file database.</remarks>
[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class FeatureTests : SqlTestBase
{
  public FeatureTests(string storage)
      : base(storage)
  {
  }

  [Test]
  public void WindowFunctions()
  {
    Exec("CREATE TABLE s (dept TEXT, name TEXT, pay INTEGER)");
    Exec("INSERT INTO s VALUES ('a', 'x', 10), ('a', 'y', 20), ('a', 'z', 20), ('b', 'p', 5), ('b', 'q', 7)");
    Assert.That(Query("SELECT name, row_number() OVER (PARTITION BY dept ORDER BY pay DESC, name) FROM s ORDER BY name"),
        Is.EqualTo("p|2\nq|1\nx|3\ny|1\nz|2"));
    Assert.That(Query("SELECT name, rank() OVER w, dense_rank() OVER w FROM s WHERE dept = 'a' WINDOW w AS (ORDER BY pay) ORDER BY name"),
        Is.EqualTo("x|1|1\ny|2|2\nz|2|2"));
    Assert.That(Query("SELECT name, sum(pay) OVER (PARTITION BY dept ORDER BY name) FROM s ORDER BY name"),
        Is.EqualTo("p|5\nq|12\nx|10\ny|30\nz|50"));
    Assert.That(Query("SELECT name, sum(pay) OVER (ORDER BY name ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM s ORDER BY name"),
        Is.EqualTo("p|12\nq|22\nx|37\ny|50\nz|40"));
    Assert.That(Query("SELECT name, lag(pay) OVER (ORDER BY name), lead(pay, 1, 0) OVER (ORDER BY name) FROM s ORDER BY name"),
        Is.EqualTo("p|NULL|7\nq|5|10\nx|7|20\ny|10|20\nz|20|0"));
    Assert.That(Query("SELECT dept, count(*) OVER (), first_value(name) OVER (PARTITION BY dept ORDER BY pay) FROM s WHERE pay > 6 ORDER BY 3"),
        Is.EqualTo("b|4|q\na|4|x\na|4|x\na|4|x"));
    Assert.That(Query("SELECT dept, sum(pay), rank() OVER (ORDER BY sum(pay) DESC) FROM s GROUP BY dept ORDER BY 1"),
        Is.EqualTo("a|50|1\nb|12|2"));
  }

  [Test]
  public void Triggers()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
    Exec("CREATE TABLE log (what TEXT, oldv INTEGER, newv INTEGER)");
    Exec("CREATE TRIGGER t_ins AFTER INSERT ON t BEGIN INSERT INTO log VALUES ('ins', NULL, new.v); END");
    Exec("CREATE TRIGGER t_upd AFTER UPDATE OF v ON t WHEN new.v > old.v BEGIN INSERT INTO log VALUES ('up', old.v, new.v); END");
    Exec("CREATE TRIGGER t_del BEFORE DELETE ON t BEGIN INSERT INTO log VALUES ('del', old.v, NULL); END");
    Exec("CREATE TRIGGER t_guard BEFORE INSERT ON t WHEN new.v < 0 BEGIN SELECT RAISE(ABORT, 'negative'); END");
    Exec("INSERT INTO t VALUES (1, 10), (2, 20)");
    Exec("UPDATE t SET v = v + 1");
    Exec("UPDATE t SET v = v - 5 WHERE id = 1");
    Exec("DELETE FROM t WHERE id = 2");
    Assert.That(Query("SELECT what, oldv, newv FROM log"), Is.EqualTo("ins|NULL|10\nins|NULL|20\nup|10|11\nup|20|21\ndel|21|NULL"));
    var e = Assert.Catch<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES (3, -1)"));
    Assert.That(e.Message, Is.EqualTo("negative"));
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("1"));
    Exec("DROP TRIGGER t_guard");
    Exec("INSERT INTO t VALUES (3, -1)");
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("2"));
  }

  /// <summary>A trigger whose statements failed to bind fails the statement that fired it, and fires again once they bind.</summary>
  [Test]
  public void ATriggerThatFailedToBindFiresOnceItBinds()
  {
    Exec("CREATE TABLE t (x INTEGER)");
    Exec("CREATE TABLE log (x INTEGER)");
    Exec("CREATE TRIGGER g AFTER INSERT ON t BEGIN INSERT INTO log VALUES (new.x); END");
    Exec("DROP TABLE log");
    var e = Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES (1)"));
    Assert.That(e.Message, Is.EqualTo("no such table: log"));
    Exec("CREATE TABLE log (x INTEGER)");
    Exec("INSERT INTO t VALUES (1)");
    Assert.That(Query("SELECT x FROM log"), Is.EqualTo("1"));
  }

  [Test]
  public void CrossTypeLiteralComparisons()
  {
    Exec("CREATE TABLE t (x INTEGER)");
    Exec("INSERT INTO t VALUES (1), (2), (NULL)");
    Assert.That(Query("SELECT 'hello' IN (SELECT x FROM t)"), Is.EqualTo("NULL"));
    Assert.That(Query("SELECT count(*) FROM t WHERE x = 'hello'"), Is.EqualTo("0"));
    Assert.That(Query("SELECT count(*) FROM t WHERE x < 'hello'"), Is.EqualTo("2"));
    Assert.That(Query("SELECT 'hello' IN (1, 2), 'hello' NOT IN (1, 2)"), Is.EqualTo("0|1"));
    Assert.That(Query("SELECT x FROM t WHERE x IS NULL"), Is.EqualTo("NULL"));
  }

  [Test]
  public void CorrelatedSubqueryUsesIndex()
  {
    Exec("CREATE TABLE a (id INTEGER PRIMARY KEY, v INTEGER)");
    Exec("CREATE TABLE b (id INTEGER PRIMARY KEY, a_id INTEGER, w INTEGER)");
    Exec("CREATE INDEX b_a ON b (a_id)");
    Exec("INSERT INTO a VALUES (1, 1), (2, 2), (3, 3)");
    Exec("INSERT INTO b VALUES (1, 1, 5), (2, 1, 6), (3, 3, 7)");
    Assert.That(Query("SELECT id, (SELECT sum(w) FROM b WHERE b.a_id = a.id) FROM a ORDER BY id"), Is.EqualTo("1|11\n2|NULL\n3|7"));
    Assert.That(Query("SELECT id FROM a WHERE id = (SELECT max(a_id) FROM b)"), Is.EqualTo("3"));
  }
}

/// <remarks>Runs on an in-memory database and on a single-file database.</remarks>
[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class ForeignKeyTests : SqlTestBase
{
  public ForeignKeyTests(string storage)
      : base(storage)
  {
  }

  [Test]
  public void ChildNeedsParent()
  {
    Exec("CREATE TABLE p (id INTEGER PRIMARY KEY, name TEXT)");
    Exec("CREATE TABLE c (id INTEGER PRIMARY KEY, p_id INTEGER REFERENCES p(id), v TEXT)");
    Exec("INSERT INTO p VALUES (1, 'a')");
    Exec("INSERT INTO c VALUES (1, 1, 'x'), (2, NULL, 'y')");
    var e = Assert.Catch<ZoneTreeSqlException>(() => Exec("INSERT INTO c VALUES (3, 9, 'z')"));
    Assert.That(e.Message, Is.EqualTo("FOREIGN KEY constraint failed"));
    Assert.Catch<ZoneTreeSqlException>(() => Exec("UPDATE c SET p_id = 5 WHERE id = 1"));
    Assert.Catch<ZoneTreeSqlException>(() => Exec("DELETE FROM p WHERE id = 1"));
    Exec("PRAGMA foreign_keys = OFF");
    Exec("INSERT INTO c VALUES (3, 9, 'z')");
    Exec("PRAGMA foreign_keys = ON");
    Assert.That(Query("SELECT count(*) FROM c"), Is.EqualTo("3"));
  }

  [Test]
  public void Actions()
  {
    Exec("CREATE TABLE p (id INTEGER PRIMARY KEY, code TEXT UNIQUE)");
    Exec("CREATE TABLE c1 (id INTEGER PRIMARY KEY, p_id INTEGER REFERENCES p ON DELETE CASCADE ON UPDATE CASCADE)");
    Exec("CREATE TABLE c2 (id INTEGER PRIMARY KEY, code TEXT REFERENCES p(code) ON DELETE SET NULL)");
    Exec("CREATE INDEX c1_p ON c1 (p_id)");
    Exec("INSERT INTO p VALUES (1, 'a'), (2, 'b')");
    Exec("INSERT INTO c1 VALUES (10, 1), (11, 1), (12, 2)");
    Exec("INSERT INTO c2 VALUES (20, 'a'), (21, 'b')");
    Exec("UPDATE p SET id = 3 WHERE id = 2");
    Assert.That(Query("SELECT p_id FROM c1 WHERE id = 12"), Is.EqualTo("3"));
    Exec("DELETE FROM p WHERE id = 1");
    Assert.That(Query("SELECT id FROM c1"), Is.EqualTo("12"));
    Assert.That(Query("SELECT id, code FROM c2"), Is.EqualTo("20|NULL\n21|b"));
  }
}

/// <remarks>Runs on an in-memory database and on a single-file database.</remarks>
[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class GeneratedColumnTests : SqlTestBase
{
  public GeneratedColumnTests(string storage)
      : base(storage)
  {
  }

  [Test]
  public void ComputedOnWrite()
  {
    Exec("CREATE TABLE t (a INTEGER, b INTEGER, total INTEGER GENERATED ALWAYS AS (a + b) STORED, label TEXT AS ('#' || total))");
    Exec("CREATE INDEX t_total ON t (total)");
    Exec("INSERT INTO t (a, b) VALUES (1, 2), (10, 20)");
    Assert.That(Query("SELECT a, b, total, label FROM t ORDER BY a"), Is.EqualTo("1|2|3|#3\n10|20|30|#30"));
    Exec("UPDATE t SET b = 5 WHERE a = 1");
    Assert.That(Query("SELECT label FROM t WHERE total = 6"), Is.EqualTo("#6"));
    Assert.Catch<ZoneTreeSqlException>(() => Exec("INSERT INTO t (a, b, total) VALUES (1, 1, 1)"));
  }
}

/// <remarks>Runs on an in-memory database and on a single-file database.</remarks>
[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class WriteBehindTests : SqlTestBase
{
  public WriteBehindTests(string storage)
      : base(storage)
  {
  }

  [Test]
  public void RecycledGenerationsKeepTheLatestWriteAndRespectRollback()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
    Exec("INSERT INTO t VALUES (0, 0)");
    Exec("BEGIN");
    for (var pass = 1; pass <= 4; ++pass)
    {
      var end = pass * 20000;
      Exec($"INSERT INTO t SELECT value, value FROM generate_series({end - 19999}, {end})");
      Exec("DELETE FROM t WHERE id = 0");
      Exec($"INSERT INTO t VALUES (0, {pass})");
      Assert.That(Query("SELECT v FROM t WHERE id = 0"), Is.EqualTo(pass.ToString()));
    }
    Assert.That(Query("SELECT count(*),sum(v) FROM t"), Is.EqualTo("80001|3200040004"));
    Exec("ROLLBACK");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("0|0"));
  }

  [Test]
  public void IndexBatchesBetweenLargeLoadsPreservePendingWritesAndUndo()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
    Exec("BEGIN");
    Exec("INSERT INTO t SELECT value, value * 2 FROM generate_series(1, 6000)");
    Exec("CREATE INDEX t_v ON t(v)");
    Exec("CREATE UNIQUE INDEX t_unique ON t(v, id)");
    Exec("INSERT INTO t SELECT value, value * 2 FROM generate_series(6001, 12000)");
    Assert.That(Query("SELECT count(*) FROM t WHERE v BETWEEN 11998 AND 12002"), Is.EqualTo("3"));
    Exec("UPDATE t SET v = -v WHERE id > 8000");
    Assert.That(Query("SELECT count(*) FROM t WHERE v < 0"), Is.EqualTo("4000"));
    Exec("ROLLBACK");
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("0"));
    Assert.That(Query("SELECT count(*) FROM sqlite_master WHERE type = 'index' AND tbl_name = 't'"), Is.EqualTo("0"));
  }

  [Test]
  public void LargeTransactionsStayCorrect()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, email TEXT NOT NULL UNIQUE, v INTEGER)");
    Exec("CREATE INDEX t_v ON t (v)");
    Exec("BEGIN");
    using (var insert = Session.Prepare("INSERT INTO t VALUES (?1, ?2, ?3)"))
    {
      for (var i = 1; i <= 20_000; ++i)
      {
        insert.Bind(1, (long)i);
        insert.Bind(2, $"u{i}@x");
        insert.Bind(3, (long)(i % 100));
        insert.Execute();
      }
      // A duplicate of a row still waiting in the background must be seen.
      insert.Bind(1, 20_001L);
      insert.Bind(2, "u19999@x");
      insert.Bind(3, 1L);
      Assert.Catch<ZoneTreeSqlException>(() => insert.Execute());
      insert.Bind(1, 19_998L);
      insert.Bind(2, "new@x");
      Assert.Catch<ZoneTreeSqlException>(() => insert.Execute());
    }
    Exec("UPDATE t SET v = v + 1000 WHERE id > 19990");
    Exec("SAVEPOINT s");
    Exec("DELETE FROM t WHERE id <= 100");
    Exec("ROLLBACK TO s");
    Exec("COMMIT");
    Assert.That(Query("SELECT count(*), sum(v) FROM t"), Is.EqualTo($"20000|{Enumerable.Range(1, 20_000).Sum(i => (long)(i % 100)) + 10_000}"));
    Assert.That(Query("SELECT count(*) FROM t WHERE v >= 1000"), Is.EqualTo("10"));
    Exec("BEGIN");
    for (var i = 0; i < 10; ++i)
      Exec("UPDATE t SET v = v + 1");
    Exec("ROLLBACK");
    Assert.That(Query("SELECT count(*) FROM t WHERE v >= 1000"), Is.EqualTo("10"));
  }
}

/// <remarks>Runs on an in-memory database and on a single-file database.</remarks>
[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class SchemaAndUpdateFromTests : SqlTestBase
{
  public SchemaAndUpdateFromTests(string storage)
      : base(storage)
  {
  }

  [Test]
  public void SqliteSchema()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT UNIQUE)");
    Exec("CREATE INDEX t_v2 ON t (v, id)");
    Exec("CREATE VIEW tv AS SELECT v FROM t");
    Assert.That(Query("SELECT type, name, tbl_name FROM sqlite_schema ORDER BY name"),
        Is.EqualTo("index|sqlite_autoindex_t_1|t\ntable|t|t\nindex|t_v2|t\nview|tv|tv"));
    Assert.That(Query("SELECT sql FROM sqlite_master WHERE name = 't'"), Is.EqualTo("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT UNIQUE)"));
  }

  [Test]
  public void UpdateFrom()
  {
    Exec("CREATE TABLE inventory (item TEXT PRIMARY KEY, qty INTEGER)");
    Exec("CREATE TABLE sales (item TEXT, sold INTEGER)");
    Exec("INSERT INTO inventory VALUES ('a', 10), ('b', 20), ('c', 30)");
    Exec("INSERT INTO sales VALUES ('a', 3), ('b', 5)");
    Assert.That(Exec("UPDATE inventory SET qty = qty - sales.sold FROM sales WHERE sales.item = inventory.item"), Is.EqualTo(2));
    Assert.That(Query("SELECT item, qty FROM inventory"), Is.EqualTo("a|7\nb|15\nc|30"));
  }

  [Test]
  public void AutoIncrementNeverReuses()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY AUTOINCREMENT, v TEXT)");
    Exec("INSERT INTO t (v) VALUES ('a'), ('b'), ('c')");
    Exec("DELETE FROM t WHERE id = 3");
    Exec("INSERT INTO t (v) VALUES ('d')");
    Assert.That(Query("SELECT id FROM t WHERE v = 'd'"), Is.EqualTo("4"));
  }
}

/// <summary>DISTINCT aggregates, against results from SQLite 3.53.</summary>
public sealed class DistinctAggregateTests : SqlTestBase
{
  [SetUp]
  public void Fill()
  {
    Exec("CREATE TABLE t (g INTEGER, s TEXT, n INTEGER)");
    Exec("INSERT INTO t VALUES (1,'a',1),(1,'A',1),(1,'b',2),(2,'B',NULL),(2,'b',3),(2,NULL,3)");
    Exec("CREATE TABLE u (s TEXT COLLATE NOCASE)");
    Exec("INSERT INTO u VALUES ('a'),('A'),('b')");
    Exec("CREATE TABLE e (n INTEGER)");
  }

  [Test]
  public void DistinctFollowsCollations()
  {
    Assert.That(Query("SELECT count(DISTINCT s COLLATE NOCASE), count(DISTINCT s) FROM t"), Is.EqualTo("2|4"));
    Assert.That(Query("SELECT count(DISTINCT s), count(DISTINCT s COLLATE BINARY) FROM u"), Is.EqualTo("2|3"));
    Assert.That(Query("SELECT count(DISTINCT s COLLATE NOCASE), count(*) FROM t"), Is.EqualTo("2|6"));
  }

  [Test]
  public void DistinctKeepsOriginalValues()
  {
    Assert.That(Query("SELECT g, count(DISTINCT s COLLATE NOCASE), min(DISTINCT s COLLATE NOCASE), max(DISTINCT s) FROM t GROUP BY g ORDER BY g"),
        Is.EqualTo("1|2|a|b\n2|1|B|b"));
  }

  [Test]
  public void DistinctOverGroups()
  {
    Assert.That(Query("SELECT g, count(DISTINCT n), sum(DISTINCT n), avg(DISTINCT n), total(DISTINCT n) FROM t GROUP BY g ORDER BY g"),
        Is.EqualTo("1|2|3|1.5|3\n2|1|3|3|3"));
    Assert.That(Query("SELECT count(DISTINCT n), sum(DISTINCT n) FROM e"), Is.EqualTo("0|NULL"));
  }
}

/// <summary>x IN (SELECT ...) seeking a key by the subquery's values.</summary>
public sealed class InSubquerySeekTests : SqlTestBase
{
  [SetUp]
  public void Fill()
  {
    Exec("CREATE TABLE big (k INTEGER NOT NULL, n INTEGER NOT NULL, v TEXT, PRIMARY KEY (k, n))");
    Exec("CREATE TABLE tags (id INTEGER PRIMARY KEY, name TEXT, big_k INTEGER)");
    Exec("CREATE INDEX big_v ON big (v)");
    Exec("BEGIN");
    for (var k = 1; k <= 2000; ++k)
    {
      for (var n = 1; n <= 3; ++n)
        Exec("INSERT INTO big VALUES (?, ?, ?)", k, n, "v" + (k % 50));
    }
    for (var i = 1; i <= 40; ++i)
      Exec("INSERT INTO tags VALUES (?, ?, ?)", i, i % 4 == 0 ? "keep" : "drop", i % 7 == 0 ? null : i * 37 % 2100);
    Exec("COMMIT");
    Exec("ANALYZE");
  }

  string Plan(string sql)
  {
    var lines = new List<string>();
    using var q = Session.Prepare("EXPLAIN QUERY PLAN " + sql);
    while (q.Step())
      lines.Add(q.GetValue(3).ToString());
    return string.Join("\n", lines);
  }

  [Test]
  public void SeeksByTheSubquerysValues()
  {
    const string sql = "SELECT k, n FROM big WHERE k IN (SELECT big_k FROM tags WHERE name = 'keep') ORDER BY k, n";
    Assert.That(Plan(sql), Does.Contain("SEARCH big"));
    var expected = Query("SELECT k, n FROM big WHERE k IN (SELECT big_k + 0 FROM tags WHERE name = 'keep') ORDER BY k, n");
    Assert.That(Query(sql), Is.EqualTo(expected));
    Assert.That(Query("SELECT count(*) FROM big WHERE k IN (SELECT big_k FROM tags)"), Is.EqualTo(Query("SELECT count(*) FROM big WHERE k + 0 IN (SELECT big_k FROM tags)")));
    Assert.That(Query("SELECT count(*) FROM big WHERE v IN (SELECT 'v' || id FROM tags WHERE id < 3)"), Is.EqualTo("240"));
    Assert.That(Query("SELECT count(*) FROM big WHERE k NOT IN (SELECT big_k FROM tags WHERE big_k IS NOT NULL)"),
        Is.EqualTo(Query("SELECT count(*) FROM big WHERE k + 0 NOT IN (SELECT big_k FROM tags WHERE big_k IS NOT NULL)")));
    Assert.That(Query("SELECT count(*) FROM tags t WHERE t.big_k IN (SELECT k FROM big WHERE big.n = t.id % 3 + 1)"),
        Is.EqualTo(Query("SELECT count(*) FROM tags t WHERE t.big_k + 0 IN (SELECT k + 0 FROM big WHERE big.n = t.id % 3 + 1)")));
  }
}
