namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class SchemaNameTests(string storage) : SqlTestBase(storage)
{

  [Test]
  public void MainAndTempRemainIndependentlyAddressable()
  {
    Exec("CREATE TABLE t(x INTEGER); CREATE TEMP TABLE t(y INTEGER); INSERT INTO main.t VALUES(3); " +
         "INSERT INTO temp.t VALUES(5); UPDATE main.t SET x=x+1; DELETE FROM temp.t WHERE y=4");
    Assert.That(Query("SELECT * FROM main.t CROSS JOIN temp.t"), Is.EqualTo("4|5"));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("5"));
    Assert.That(Query("SELECT name FROM main.sqlite_schema WHERE type='table'"), Is.EqualTo("t"));
    Assert.That(Query("SELECT name FROM temp.sqlite_schema WHERE type='table'"), Is.EqualTo("t"));
    Assert.That(Query("PRAGMA main.table_info(t)"), Does.Contain("|x|"));
    Assert.That(Query("PRAGMA temp.table_info(t)"), Does.Contain("|y|"));
  }

  [Test]
  public void TableListReportsBothSchemasAndResolvesEachViewsColumns()
  {
    Exec("CREATE TABLE t(x INTEGER); CREATE VIEW v AS SELECT * FROM t; " +
         "CREATE TEMP TABLE t(y TEXT, z INTEGER); CREATE TEMP VIEW v AS SELECT * FROM t");
    const string tables = "main|t|table|1|0|1\ntemp|t|table|2|0|1";
    const string views = "main|v|view|1|0|0\ntemp|v|view|2|0|0";
    Assert.That(Query("PRAGMA table_list"), Is.EqualTo(tables + "\n" + views));
    Assert.That(Query("PRAGMA table_list(T)"), Is.EqualTo(tables));
    Assert.That(Query("PRAGMA table_list(v)"), Is.EqualTo(views));
    Assert.That(Query("PRAGMA temp.table_list"), Is.EqualTo("temp|t|table|2|0|1\ntemp|v|view|2|0|0"));
    Assert.That(Query("PRAGMA main.table_list(v)"), Is.EqualTo("main|v|view|1|0|0"));
    Assert.That(Query("PRAGMA table_list(missing)"), Is.Empty);
  }

  [TestCase("SELECT * FROM temp.t")]
  [TestCase("DELETE FROM temp.t")]
  [TestCase("UPDATE wrong.t SET k=9")]
  [TestCase("INSERT INTO temp.t VALUES(2)")]
  public void QualifiedNameNeverFallsBackToAnotherSchema(string sql)
  {
    Exec("CREATE TABLE t(k INTEGER); INSERT INTO t VALUES(1)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec(sql));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("1"));
  }

  [Test]
  public void TemporaryViewShadowsMainTableOnlyForUnqualifiedReads()
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(1); CREATE TEMP VIEW t AS SELECT 2 AS x");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("2"));
    Assert.That(Query("SELECT * FROM main.t"), Is.EqualTo("1"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("DELETE FROM t"));
  }

  [TestCase("ALTER TABLE temp.t ADD COLUMN z TEXT")]
  [TestCase("CREATE INDEX temp.ix ON t(k)")]
  [TestCase("DROP TABLE unknown.t")]
  [TestCase("CREATE TEMP TABLE main.other(x INTEGER)")]
  [TestCase("CREATE TABLE unknown.other(x INTEGER)")]
  public void DdlNeverFallsThroughToMain(string sql)
  {
    Exec("CREATE TABLE t(k INTEGER)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec(sql));
    Exec("INSERT INTO main.t VALUES(1)");
    Assert.That(Query("SELECT name FROM main.sqlite_schema"), Is.EqualTo("t"));
  }

  [Test]
  public void StoredRelationsCannotBeHiddenByBuiltInNames()
  {
    Exec("CREATE TABLE t(k INTEGER); INSERT INTO t VALUES(41)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE t RENAME TO SQLite_Schema"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE t RENAME TO sqlite_sequence"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE VIEW sqlite_master AS SELECT k FROM t"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE TEMP VIEW sqlite_temp_schema AS SELECT 1"));
    Assert.That(Query("SELECT k FROM t"), Is.EqualTo("41"));
    Assert.That(Query("SELECT name FROM sqlite_schema"), Is.EqualTo("t"));
  }

  [Test]
  public void StoredViewKeepsItsMainBindingsWithoutChangingOuterResolution()
  {
    Exec("CREATE TABLE t(k INTEGER); INSERT INTO t VALUES(3); CREATE VIEW v AS SELECT * FROM t; " +
         "CREATE TEMP TABLE t(k INTEGER); INSERT INTO t VALUES(4); CREATE TEMP VIEW w AS SELECT * FROM t");
    Assert.That(Query("SELECT v.k,t.k,w.k FROM v CROSS JOIN t CROSS JOIN w"), Is.EqualTo("3|4|4"));
  }

  [Test]
  public void StoredTriggerCannotBeRedirectedToTemporaryLog()
  {
    Exec("CREATE TABLE t(k INTEGER); CREATE TABLE logs(k INTEGER); " +
         "CREATE TRIGGER ti AFTER INSERT ON t BEGIN INSERT INTO logs VALUES(NEW.k); END; " +
         "CREATE TEMP TABLE logs(k INTEGER); INSERT INTO t VALUES(1)");
    Assert.That(Query("SELECT * FROM temp.logs"), Is.Empty);
    Assert.That(Query("SELECT * FROM main.logs"), Is.EqualTo("1"));
  }

  [TestCase("")]
  [TestCase("TEMP")]
  public void TriggerRemainsAttachedToOriginalTarget(string temp)
  {
    Exec("CREATE TABLE t(k INTEGER); CREATE TABLE logs(k INTEGER); " +
         $"CREATE {temp} TRIGGER ti AFTER INSERT ON t BEGIN INSERT INTO logs VALUES(NEW.k); END; " +
         "CREATE TEMP TABLE t(k INTEGER); INSERT INTO t VALUES(1); DROP TABLE temp.t; INSERT INTO t VALUES(2)");
    Assert.That(Query("SELECT * FROM logs"), Is.EqualTo("2"));
  }

  [Test]
  public void SameNamedTriggersInDifferentSchemasBothFire()
  {
    Exec("CREATE TABLE t(k INTEGER); CREATE TABLE logs(k INTEGER); " +
         "CREATE TRIGGER ti AFTER INSERT ON t BEGIN INSERT INTO logs VALUES(NEW.k); END; " +
         "CREATE TEMP TRIGGER ti AFTER INSERT ON t BEGIN INSERT INTO logs VALUES(NEW.k+10); END; " +
         "INSERT INTO t VALUES(1),(2)");
    Assert.That(Query("SELECT * FROM logs ORDER BY k"), Is.EqualTo("1\n2\n11\n12"));
  }

  [Test]
  public void DroppedTargetCannotTransferItsTemporaryTrigger()
  {
    Exec("CREATE TABLE t(k INTEGER); CREATE TABLE logs(k INTEGER); " +
         "CREATE TEMP TRIGGER ti AFTER INSERT ON t BEGIN INSERT INTO logs VALUES(NEW.k); END; " +
         "DROP TABLE t; CREATE TABLE t(k INTEGER); INSERT INTO t VALUES(1)");
    Assert.That(Query("SELECT * FROM logs"), Is.Empty);
  }

  [Test]
  public void CreateAsSelectResolvesSourcesBeforeInstallingTheDestination()
  {
    Exec("CREATE TABLE t(k INTEGER); INSERT INTO t VALUES(3); CREATE TEMP TABLE t AS SELECT * FROM main.t; " +
         "UPDATE temp.t SET k=5; CREATE TABLE v AS SELECT * FROM t; " +
         "CREATE TABLE joined AS SELECT a.k, b.k AS x FROM main.t a CROSS JOIN temp.t b");
    Assert.That(Query("SELECT * FROM v"), Is.EqualTo("5"));
    Assert.That(Query("SELECT * FROM joined"), Is.EqualTo("3|5"));
  }

  [Test]
  public void MaterializedDefinitionSurvivesAlterAndCanBeReplayedWithoutSource()
  {
    Exec("CREATE TEMP TABLE src(k INTEGER, v TEXT COLLATE NOCASE); INSERT INTO src VALUES(1,'A'); " +
         "CREATE TABLE copy AS SELECT k AS \"select\", v FROM src; DROP TABLE src; " +
         "ALTER TABLE copy ADD COLUMN n INTEGER DEFAULT 10; ALTER TABLE copy RENAME COLUMN v TO label");
    var sql = Query("SELECT sql FROM sqlite_schema WHERE name='copy'");
    Exec("DROP TABLE copy");
    Exec(sql);
    Assert.That(Query("SELECT * FROM copy"), Is.Empty);
    Exec("INSERT INTO copy(\"select\",label) VALUES(2,'A')");
    Assert.That(Query("SELECT * FROM copy WHERE label='a'"), Is.EqualTo("2|A|10"));
  }

  [Test]
  public void DroppedTargetReleasesTemporaryTriggerNameAndRollbackRestoresIt()
  {
    const string create = "CREATE TEMP TRIGGER trig AFTER INSERT ON t BEGIN SELECT 1; END";
    const string list = "SELECT name FROM sqlite_temp_schema WHERE type='trigger'";
    Exec("CREATE TABLE t(k INTEGER); " + create + "; SAVEPOINT s; DROP TABLE t");
    Assert.That(Query(list), Is.Empty);
    Exec("ROLLBACK TO s; RELEASE s");
    Assert.That(Query(list), Is.EqualTo("trig"));
    using var other = Database.OpenSession();
    other.Execute("DROP TABLE t; CREATE TABLE t(k INTEGER)");
    Exec(create);
    Assert.That(Query(list), Is.EqualTo("trig"));
  }

  [Test]
  public void QualifiedColumnsDistinguishMainAndTemporaryRowsAcrossScopes()
  {
    Exec("CREATE TABLE t(x INTEGER); CREATE TEMP TABLE t(x INTEGER); INSERT INTO main.t VALUES(3); " +
         "INSERT INTO temp.t VALUES(5); CREATE VIEW v AS SELECT x FROM t; CREATE TEMP VIEW v AS SELECT x FROM t");
    Assert.That(Query("SELECT main.t.x,temp.t.x FROM main.t CROSS JOIN temp.t"), Is.EqualTo("3|5"));
    Assert.That(Query("SELECT main.v.x,temp.v.x FROM main.v CROSS JOIN temp.v"), Is.EqualTo("3|5"));
    Assert.That(Query("SELECT (SELECT main.t.x+temp.t.x FROM temp.t) FROM main.t"), Is.EqualTo("8"));
    Assert.That(Query("SELECT main.t.rowid,temp.t.rowid FROM main.t CROSS JOIN temp.t"), Is.EqualTo("1|1"));
    Assert.That(Query("SELECT main.sqlite_schema.name FROM main.sqlite_schema WHERE type='table'"), Is.EqualTo("t"));
  }

  [TestCase("UPDATE temp.t SET x=9 WHERE main.t.x=2")]
  [TestCase("DELETE FROM temp.t WHERE bogus.t.rowid=1")]
  [TestCase("WITH t AS (SELECT 2 AS x) DELETE FROM temp.t WHERE x IN (SELECT main.t.x FROM t)")]
  public void WrongColumnSchemaCannotSelectATarget(string sql)
  {
    Exec("CREATE TEMP TABLE t(x INTEGER); INSERT INTO t VALUES(2)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec(sql));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("2"));
  }

  [TestCase("")]
  [TestCase("TEMP")]
  public void CreateAsSelectConsumesBindingsWithoutStoringThem(string schema)
  {
    Exec("CREATE TABLE src(id INTEGER PRIMARY KEY); INSERT INTO src VALUES(1),(2),(3); BEGIN");
    using (var statement = Session.Prepare($"CREATE {schema} TABLE dst AS SELECT id,?1 AS label FROM src WHERE id IN ?2"))
    {
      statement.Bind(1, "abc");
      statement.BindList(2, new[] { 1, 3 });
      Assert.That(statement.Step(), Is.False);
    }
    Exec("COMMIT; DROP TABLE src");
    Assert.That(Query("SELECT * FROM dst ORDER BY id"), Is.EqualTo("1|abc\n3|abc"));
    Assert.That(Query($"SELECT sql FROM {(schema.Length == 0 ? "main" : "temp")}.sqlite_schema WHERE name='dst'"),
        Does.Not.Contain("?"));
  }

  [Test]
  public void ParameterizedCreateAsSelectUsesScriptSlotsAndRollsBackOnFailure()
  {
    Exec("SELECT ?1; CREATE TABLE dst AS SELECT ?2 AS n", "ignore", 42);
    Assert.That(Query("SELECT n+1 FROM dst"), Is.EqualTo("43"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE TABLE bad AS SELECT 1 IN ?1 AS v"));
    Assert.That(Query("SELECT name FROM sqlite_schema"), Is.EqualTo("dst"));
  }

  [TestCase("DROP TABLE t")]
  [TestCase("DROP TABLE IF EXISTS t")]
  [TestCase("ALTER TABLE t ADD COLUMN extra INTEGER")]
  [TestCase("CREATE INDEX ix ON t(x)")]
  public void TemporaryViewProtectsShadowedTableFromUnqualifiedDdl(string ddl)
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(41); CREATE TEMP VIEW t AS SELECT 3 AS x");
    Assert.Throws<ZoneTreeSqlException>(() => Exec(ddl));
    Assert.That(Query("SELECT * FROM main.t"), Is.EqualTo("41"));
    Assert.That(Query("SELECT name FROM main.sqlite_schema"), Is.EqualTo("t"));
    Exec("CREATE INDEX main.ix ON t(x); ALTER TABLE main.t ADD COLUMN y INTEGER; DROP TABLE main.t");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("3"));
  }

  [Test]
  public void TemporaryTableProtectsShadowedViewFromUnqualifiedDrop()
  {
    Exec("CREATE VIEW v AS SELECT 41 AS x; CREATE TEMP TABLE v(x INTEGER)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("DROP VIEW IF EXISTS v"));
    Assert.That(Query("SELECT * FROM main.v"), Is.EqualTo("41"));
    Exec("DROP VIEW main.v; INSERT INTO v VALUES(1)");
    Assert.That(Query("SELECT * FROM v"), Is.EqualTo("1"));
  }

  [Test]
  public void RenameOfTemporaryColumnRewritesItsViewAndTrigger()
  {
    Exec("CREATE TABLE t(x INTEGER); CREATE TEMP TABLE t(x INTEGER); CREATE TEMP VIEW v AS SELECT x FROM t; " +
         "CREATE TEMP TABLE log(n INTEGER); CREATE TEMP TRIGGER ti AFTER INSERT ON t BEGIN INSERT INTO log VALUES(NEW.x); END; " +
         "ALTER TABLE temp.t RENAME COLUMN x TO y; INSERT INTO t(y) VALUES(7); INSERT INTO main.t(x) VALUES(9)");
    Assert.That(Query("SELECT y FROM v"), Is.EqualTo("7"));
    Assert.That(Query("SELECT n FROM log"), Is.EqualTo("7"));
    Assert.That(Query("SELECT x FROM main.t"), Is.EqualTo("9"));
  }
}
