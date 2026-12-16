namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// Indexes on expressions, and ALTER TABLE RENAME COLUMN rewriting the SQL that names a
/// column, against results from SQLite 3.53.
/// </summary>
/// <remarks>Runs on an in-memory database and on a single-file database.</remarks>
[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class ExpressionIndexTests : SqlTestBase
{
  public ExpressionIndexTests(string storage)
      : base(storage)
  {
  }

  [SetUp]
  public void Fill()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, a INTEGER, b INTEGER, CHECK (a >= 0))");
    Exec("INSERT INTO t VALUES (1, 'Alpha', 1, 2), (2, 'beta', 2, 2)");
    // Created over rows: the entries are backfilled.
    Exec("CREATE INDEX t_lower ON t (lower(name))");
    Exec("CREATE UNIQUE INDEX t_sum ON t (a + b)");
    Exec("INSERT INTO t VALUES (3, 'ALPHA', 5, 5), (4, NULL, NULL, 1)");
  }

  string Plan(string sql)
  {
    var lines = new List<string>();
    using var q = Session.Prepare("EXPLAIN QUERY PLAN " + sql);
    while (q.Step())
      lines.Add(q.GetValue(3).ToString());
    return string.Join("\n", lines);
  }

  [TestCase("DECIMAL", "1.00", "1", "2")]
  [TestCase("DECIMAL", "-10.012300", "-10.0123", "2")]
  [TestCase("DECIMAL", "0.000", "0", "2")]
  [TestCase("DECIMAL", "0.0000000000000000000000000001", "0.0000000000000000000000000001", "2")]
  [TestCase("DECIMAL", "7922816251426433759354395033.5", "7922816251426433759354395033.5", "2")]
  [TestCase("DECIMAL(8,2)", "1", "1.00", "2.00")]
  [TestCase("REAL", "-0.0", "0.0", "2.0")]
  public void PrimaryKeyExpressionsSeeTheValueThatWillBeReadBack(string type, string input, string stored, string updated)
  {
    Exec($"""
        CREATE TABLE keys(tenant INTEGER, k {type}, s TEXT AS (CAST(k AS TEXT)) STORED, PRIMARY KEY(tenant,k DESC));
        CREATE INDEX ix ON keys(CAST(k AS TEXT));
        """);
    Assert.That(Query($"INSERT INTO keys(tenant,k) VALUES(1,'{input}') RETURNING CAST(k AS TEXT),s"),
        Is.EqualTo($"{stored}|{stored}"));
    Assert.That(Query($"SELECT s FROM keys WHERE CAST(k AS TEXT)='{stored}'"), Is.EqualTo(stored));
    Assert.That(Query("UPDATE keys SET k='2.00' RETURNING CAST(k AS TEXT),s"), Is.EqualTo($"{updated}|{updated}"));
    Assert.That(Query("SELECT CAST(k AS TEXT),s FROM keys"), Is.EqualTo($"{updated}|{updated}"));
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [TestCase("DECIMAL", "-0.00", "0")]
  [TestCase("DECIMAL(8,2)", "-0.001", "0.00")]
  public void DecimalKeyZeroHasTheStoredSignBeforeIndexing(string type, string input, string stored)
  {
    const string sign = "CAST(CAST(k AS REAL) AS TEXT)";
    Exec($"""
        CREATE TABLE keys(k {type} PRIMARY KEY, s TEXT AS ({sign}) STORED);
        CREATE INDEX ix ON keys({sign});
        """);
    Assert.That(Query($"INSERT INTO keys(k) VALUES('{input}') RETURNING CAST(k AS TEXT),s"),
        Is.EqualTo($"{stored}|0.0"));
    Assert.That(Query($"SELECT s FROM keys WHERE {sign}='0.0'"), Is.EqualTo("0.0"));
    Exec($"UPDATE keys SET k=1; UPDATE keys SET k='{input}'");
    Assert.That(Query($"SELECT {sign},s FROM keys"), Is.EqualTo("0.0|0.0"));
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void NumericConstantRepresentationMattersForAggregateSharing()
  {
    Exec("CREATE TABLE nums(x DECIMAL); INSERT INTO nums VALUES(1)");
    Assert.That(Query("""
        SELECT group_concat(x+CAST(1.0 AS DECIMAL)), group_concat(x+CAST(1 AS DECIMAL))
        FROM nums
        """), Is.EqualTo("2.0|2"));
  }

  [TestCase("REAL", "NULL", "coalesce(x,-0.0)", "coalesce(x,0.0)", "-0.0", "0.0")]
  [TestCase("DECIMAL", "1", "x+CAST(1.0 AS DECIMAL)", "x+CAST(1 AS DECIMAL)", "2.0", "2")]
  [TestCase("DECIMAL", "1", "CAST(x*CAST('-0' AS DECIMAL) AS REAL)", "CAST(x*CAST('0' AS DECIMAL) AS REAL)", "-0.0", "0.0")]
  public void IndexMatchingPreservesObservableNumericConstants(string type, string input,
      string indexed, string other, string stored, string expected)
  {
    Exec($"CREATE TABLE nums(x {type}); INSERT INTO nums VALUES({input})");
    var predicate = $"CAST({other} AS TEXT)";
    var read = $"SELECT rowid FROM nums WHERE {predicate}='{expected}'";
    Assert.That(Query(read), Is.EqualTo("1"));
    Exec($"CREATE INDEX ix ON nums(CAST({indexed} AS TEXT))");
    Assert.That(Exec($"DELETE FROM nums WHERE {predicate}='{stored}'"), Is.Zero);
    Assert.That(Query(read), Is.EqualTo("1"));
    var matching = $"SELECT rowid FROM nums WHERE CAST({indexed} AS TEXT)='{stored}'";
    Assert.That(Plan(matching), Does.Contain("USING INDEX ix"));
    Assert.That(Query(matching), Is.EqualTo("1"));
  }

  [Test]
  public void Seeks()
  {
    Assert.That(Plan("SELECT id FROM t WHERE lower(name) = 'alpha'"), Does.Contain("USING INDEX t_lower"));
    Assert.That(Plan("SELECT id FROM t WHERE a + b > 3"), Does.Contain("USING INDEX t_sum"));
    Assert.That(Query("SELECT id FROM t WHERE lower(name) = 'alpha' ORDER BY id"), Is.EqualTo("1\n3"));
    Assert.That(Query("SELECT id FROM t WHERE 'alpha' = lower(name) ORDER BY id"), Is.EqualTo("1\n3"));
    Assert.That(Query("SELECT id FROM t WHERE a + b = 4"), Is.EqualTo("2"));
    Assert.That(Query("SELECT id FROM t WHERE a + b > 3 ORDER BY id"), Is.EqualTo("2\n3"));
    Assert.That(Query("SELECT id FROM t WHERE lower(name) IN ('beta', 'gamma')"), Is.EqualTo("2"));
    Assert.That(Query("SELECT id FROM t WHERE lower(name) IS NULL"), Is.EqualTo("4"));
    Assert.That(Query("SELECT id FROM t WHERE lower(name) = ?", "beta"), Is.EqualTo("2"));
    // Another expression does not use the index, and still answers.
    Assert.That(Query("SELECT id FROM t WHERE upper(name) = 'BETA'"), Is.EqualTo("2"));
  }

  [Test]
  public void LikeIndexRequiresTheSameCaseRule()
  {
    Exec("CREATE INDEX ix ON t(name LIKE 'Alpha')");
    const string sql = "SELECT id FROM t WHERE (name LIKE 'Alpha')=TRUE";
    Assert.That(Plan(sql), Does.Contain("USING INDEX ix"));
    Assert.That(Query(sql), Is.EqualTo("1\n3"));
    Exec("PRAGMA case_sensitive_like=ON");
    Assert.That(Query(sql), Is.EqualTo("1"));
    Exec("DELETE FROM t WHERE (name LIKE 'Alpha')=TRUE");
    Assert.That(Query("SELECT name FROM t WHERE id=3"), Is.EqualTo("ALPHA"));
    Exec("PRAGMA case_sensitive_like=OFF");
    Assert.That(Query(sql), Is.EqualTo("3"));
  }

  [Test]
  public void OverriddenFunctionCannotSeekTheBuiltInIndex()
  {
    Database.CreateFunction("lower", 1, Types.SqlType.Text, _ => Types.SqlValue.Text("other"));
    Exec("DELETE FROM t WHERE lower(name)='alpha'");
    Assert.That(Query("SELECT id FROM t WHERE lower(name)='other' ORDER BY id"), Is.EqualTo("1\n2\n3\n4"));
  }

  [Test]
  public void MaintainsEntries()
  {
    Assert.That(() => Exec("INSERT INTO t VALUES (5, 'x', 3, 0)"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("UNIQUE constraint failed: index 't_sum'"));
    Assert.That(() => Exec("UPDATE t SET b = 9 WHERE id = 1"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("UNIQUE constraint failed: index 't_sum'"));
    Assert.That(Query("SELECT id FROM t WHERE a + b = 3"), Is.EqualTo("1"));
    Assert.That(Query("SELECT id FROM t WHERE a + b = 10 ORDER BY id"), Is.EqualTo("3"));
    Exec("UPDATE t SET name = 'Gamma' WHERE id = 2");
    Assert.That(Query("SELECT id FROM t WHERE lower(name) = 'gamma'"), Is.EqualTo("2"));
    Assert.That(Query("SELECT id FROM t WHERE lower(name) = 'beta'"), Is.EqualTo(""));
    // Halloween: the update changes the key the scan reads.
    Exec("UPDATE t SET a = a + 100 WHERE a + b > 3");
    Assert.That(Query("SELECT id, a FROM t ORDER BY id"), Is.EqualTo("1|1\n2|102\n3|105\n4|NULL"));
    Exec("DELETE FROM t WHERE id = 3");
    Assert.That(Query("SELECT id FROM t WHERE lower(name) = 'alpha'"), Is.EqualTo("1"));
    Exec("REPLACE INTO t VALUES (9, 'z', 1, 2)");
    Assert.That(Query("SELECT id FROM t ORDER BY id"), Is.EqualTo("2\n4\n9"));
  }

  [Test]
  public void Catalog()
  {
    Assert.That(Query("PRAGMA index_info(t_lower)"), Is.EqualTo("0|-2|NULL"));
    Assert.That(() => Exec("CREATE INDEX bad ON t (random())"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("non-deterministic functions prohibited in index expressions"));
    Assert.That(() => Exec("CREATE INDEX bad ON t ((SELECT 1))"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("subqueries prohibited in index expressions"));
    Assert.That(() => Exec("CREATE INDEX bad ON t (?)"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("parameters prohibited in index expressions"));
    Assert.That(() => Exec("CREATE INDEX bad ON t (nope + 1)"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("no such column"));
    Assert.That(() => Exec("ALTER TABLE t DROP COLUMN name"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("error in index t_lower after drop column: no such column: name"));
    Exec("DROP INDEX t_sum");
    Assert.That(() => Exec("ALTER TABLE t DROP COLUMN a"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("error in table t after drop column: no such column: a"));
    // Dropping another column moves the ordinals the expressions read.
    Exec("CREATE TABLE u (x INTEGER CHECK (x > 0), name TEXT, y INTEGER)");
    Exec("CREATE INDEX u_key ON u (lower(name) || y)");
    Exec("INSERT INTO u VALUES (1, 'A', 1), (2, 'b', 2)");
    Exec("ALTER TABLE u ADD COLUMN extra TEXT");
    Exec("ALTER TABLE u DROP COLUMN x");
    Assert.That(Query("SELECT sql FROM sqlite_schema WHERE name = 'u'"), Is.EqualTo("CREATE TABLE u (name TEXT, y INTEGER, extra TEXT)"));
    Exec("INSERT INTO u VALUES ('C', 3, NULL)");
    Assert.That(Plan("SELECT y FROM u WHERE lower(name) || y = 'c3'"), Does.Contain("USING INDEX u_key"));
    Assert.That(Query("SELECT y FROM u WHERE lower(name) || y IN ('a1', 'c3') ORDER BY y"), Is.EqualTo("1\n3"));
  }

  [Test]
  public void RenameColumnRewritesItsReferences()
  {
    Exec("CREATE TABLE c (id INTEGER PRIMARY KEY, tname TEXT REFERENCES t (name))");
    Exec("ALTER TABLE t RENAME COLUMN name TO title");
    Assert.That(Query("SELECT sql FROM sqlite_schema WHERE name IN ('t', 'c', 't_lower') ORDER BY name"), Is.EqualTo(
        "CREATE TABLE c (id INTEGER PRIMARY KEY, tname TEXT REFERENCES t (title))\n" +
        "CREATE TABLE t (id INTEGER PRIMARY KEY, title TEXT, a INTEGER, b INTEGER, CHECK (a >= 0))\n" +
        "CREATE INDEX t_lower ON t (lower(title))"));
    Assert.That(Query("SELECT id FROM t WHERE lower(title) = 'alpha' ORDER BY id"), Is.EqualTo("1\n3"));
    Exec("ALTER TABLE t RENAME COLUMN a TO aa");
    Assert.That(Query("SELECT sql FROM sqlite_schema WHERE name IN ('t', 't_sum') ORDER BY name"), Is.EqualTo(
        "CREATE TABLE t (id INTEGER PRIMARY KEY, title TEXT, aa INTEGER, b INTEGER, CHECK (aa >= 0))\n" +
        "CREATE UNIQUE INDEX t_sum ON t (aa + b)"));
    Assert.That(() => Exec("INSERT INTO t VALUES (6, 'y', -1, 0)"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("CHECK constraint failed: aa >= 0"));
    Exec("PRAGMA foreign_keys = ON");
    Exec("CREATE UNIQUE INDEX t_title ON t (title)");
    Exec("INSERT INTO c VALUES (1, 'beta')");
    Assert.That(() => Exec("INSERT INTO c VALUES (2, 'nope')"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("FOREIGN KEY"));
  }

  [Test]
  public void RenameColumnRewritesViewsAndTriggers()
  {
    Exec("CREATE TABLE log (msg TEXT)");
    Exec("CREATE VIEW v AS SELECT name, t.a AS x FROM t WHERE name IS NOT NULL ORDER BY name");
    Exec("CREATE TRIGGER tr AFTER UPDATE OF name, a ON t WHEN NEW.name <> OLD.name BEGIN INSERT INTO log (msg) VALUES (OLD.name || '>' || NEW.name); " +
        "UPDATE t SET name = upper(name), b = 1 WHERE id = NEW.id AND name = lower(name); END");
    Exec("CREATE TRIGGER ti AFTER INSERT ON log BEGIN INSERT INTO t (id, name) SELECT 100 + count(*), 'x' FROM t WHERE name = 'never'; END");
    Exec("ALTER TABLE t RENAME COLUMN name TO title");
    Assert.That(Query("SELECT name, sql FROM sqlite_schema WHERE type IN ('view', 'trigger') ORDER BY name"), Is.EqualTo(
        "ti|CREATE TRIGGER ti AFTER INSERT ON log BEGIN INSERT INTO t (id, title) SELECT 100 + count(*), 'x' FROM t WHERE title = 'never'; END\n" +
        "tr|CREATE TRIGGER tr AFTER UPDATE OF title, a ON t WHEN NEW.title <> OLD.title BEGIN INSERT INTO log (msg) VALUES (OLD.title || '>' || NEW.title); " +
        "UPDATE t SET title = upper(title), b = 1 WHERE id = NEW.id AND title = lower(title); END\n" +
        "v|CREATE VIEW v AS SELECT title, t.a AS x FROM t WHERE title IS NOT NULL ORDER BY title"));
    Exec("DELETE FROM t");
    Exec("INSERT INTO t VALUES (1, 'b', 1, 0)");
    Exec("UPDATE t SET title = 'c' WHERE id = 1");
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo("1|C|1|1\n100|x|NULL|NULL"));
    Assert.That(Query("SELECT msg FROM log"), Is.EqualTo("b>c"));
    Assert.That(Query("SELECT * FROM v"), Is.EqualTo("C|1\nx|NULL"));
  }

  /// <summary>As in SQLite: references through another view or a derived table are not rewritten, and fail the rename.</summary>
  [Test]
  public void RenameColumnFailsWhenAViewWouldBreak()
  {
    Exec("CREATE VIEW v AS SELECT name FROM t");
    Exec("CREATE VIEW v2 AS SELECT name FROM v");
    Assert.That(() => Exec("ALTER TABLE t RENAME COLUMN name TO title"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("error in view v2 after rename: no such column: name"));
    Assert.That(Query("SELECT sql FROM sqlite_schema WHERE name = 'v'"), Is.EqualTo("CREATE VIEW v AS SELECT name FROM t"));
    Exec("DROP VIEW v2");
    Exec("CREATE VIEW w AS SELECT n.name AS nn FROM (SELECT name FROM t) AS n");
    Assert.That(() => Exec("ALTER TABLE t RENAME COLUMN name TO title"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("error in view w after rename: no such column: n.name"));
    Exec("DROP VIEW w");
    Exec("ALTER TABLE t RENAME COLUMN name TO title");
    Assert.That(Query("SELECT count(*) FROM v WHERE title IS NOT NULL"), Is.EqualTo("3"));
  }

  [Test]
  public void SurvivesReopen()
  {
    var root = Path.Combine(Path.GetTempPath(), "ztsql-exprindex-" + Guid.NewGuid().ToString("N"));
    try
    {
      using (var db = ZoneTreeSqlDatabase.Open(root))
      using (var s = db.OpenSession())
      {
        s.Execute("CREATE TABLE p (id INTEGER PRIMARY KEY, email TEXT)");
        s.Execute("CREATE UNIQUE INDEX p_email ON p (lower(trim(email)))");
        s.Execute("INSERT INTO p VALUES (1, ' A@x.io')");
      }
      using (var db = ZoneTreeSqlDatabase.Open(root))
      using (var s = db.OpenSession())
      {
        Assert.That(() => s.Execute("INSERT INTO p VALUES (2, 'a@X.io ')"),
            Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("UNIQUE constraint failed: index 'p_email'"));
        using var q = s.Prepare("SELECT id FROM p WHERE lower(trim(email)) = 'a@x.io'");
        Assert.That(q.Step(), Is.True);
        Assert.That(q.GetValue(0).ToString(), Is.EqualTo("1"));
      }
    }
    finally
    {
      if (Directory.Exists(root))
        Directory.Delete(root, true);
    }
  }

  [TestCase("random()>0")]
  [TestCase("abs(changes())=1")]
  [TestCase("id IN (SELECT 1)")]
  [TestCase("EXISTS (SELECT 1)")]
  [TestCase("id=(SELECT 1)")]
  public void PartialIndexRequiresStableRowLocalPredicate(string predicate)
  {
    Exec("CREATE TABLE empty(id INTEGER)");
    Assert.That(() => Exec($"CREATE UNIQUE INDEX bad ON empty(id) WHERE {predicate}"),
        Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("partial index predicates"));
    Exec("INSERT INTO empty VALUES(1),(1)");
    Assert.That(Query("SELECT count(*) FROM empty"), Is.EqualTo("2"));
  }
}
