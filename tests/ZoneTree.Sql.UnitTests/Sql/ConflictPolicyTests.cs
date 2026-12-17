namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class ConflictPolicyTests(string storage) : SqlTestBase(storage)
{
  [TestCase("FAIL", false, "1\n10")]
  [TestCase("ROLLBACK", false, "")]
  [TestCase("ABORT", false, "10")]
  [TestCase("FAIL", true, "1\n10")]
  [TestCase("ROLLBACK", true, "")]
  [TestCase("ABORT", true, "10")]
  public void ExplicitTransactionHonorsConflictPolicy(string action, bool trigger, string expected)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY)");
    if (trigger)
      Exec($"CREATE TRIGGER stop BEFORE INSERT ON t WHEN NEW.id=2 BEGIN SELECT RAISE({action},'stop'); END");
    Exec("BEGIN; INSERT INTO t VALUES(10)");
    var sql = trigger ? "INSERT INTO t VALUES(1),(2)" : $"INSERT OR {action} INTO t VALUES(1),(1)";
    Assert.Catch<ZoneTreeSqlException>(() => Exec(sql));
    Assert.That(Session.Changes, Is.EqualTo(action == "FAIL" ? 1 : 0));
    Assert.That(Session.InTransaction, Is.EqualTo(action != "ROLLBACK"));
    if (Session.InTransaction)
      Exec("COMMIT");
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo(expected));
  }

  [TestCase("UNIQUE", "1")]
  [TestCase("NOT NULL", "NULL")]
  [TestCase("CHECK(x>0)", "-1")]
  public void AutocommitFailKeepsOnlySuccessfulRows(string constraint, string bad)
  {
    Exec($"CREATE TABLE t(x INTEGER {constraint})");
    Assert.Throws<ZoneTreeSqlException>(() => Exec($"INSERT OR FAIL INTO t VALUES(1),({bad}),(2)"));
    Assert.That(Session.Changes, Is.EqualTo(1));
    Assert.That(Query("SELECT x FROM t"), Is.EqualTo("1"));
  }

  [Test]
  public void AbortedWriteClearsThePreviousChangeCount()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY); INSERT INTO t VALUES(1),(2)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(3),(2)"));
    Assert.That(Query("SELECT changes(),total_changes()"), Is.EqualTo("0|2"));
    Assert.That(Query("SELECT id FROM t ORDER BY id"), Is.EqualTo("1\n2"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT OR FAIL INTO t VALUES(3),(2)"));
    Assert.That(Query("SELECT changes(),total_changes()"), Is.EqualTo("1|3"));
  }

  [Test]
  public void FailedReadsAndBindingErrorsPreserveThePreviousChangeCount()
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(1),(2)");
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT abs(-9223372036854775808)"));
    Assert.That(Session.Changes, Is.EqualTo(2));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE t SET missing=1"));
    Assert.That(Session.Changes, Is.EqualTo(2));
  }

  [TestCase("INSERT INTO t VALUES(3),(abs(-9223372036854775808))")]
  [TestCase("UPDATE t SET x=abs(CASE WHEN x=2 THEN -9223372036854775808 ELSE 3 END)")]
  [TestCase("DELETE FROM t WHERE abs(-9223372036854775808)")]
  [TestCase("UPDATE t SET x=x+1 RETURNING abs(-9223372036854775808)")]
  public void RuntimeWriteErrorsClearThePreviousChangeCount(string sql)
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(1),(2)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec(sql));
    Assert.That(Query("SELECT changes(),total_changes()"), Is.EqualTo("0|2"));
    Assert.That(Query("SELECT x FROM t ORDER BY x"), Is.EqualTo("1\n2"));

    Exec("BEGIN; UPDATE t SET x=x");
    Assert.Throws<ZoneTreeSqlException>(() => Exec(sql));
    Assert.That(Query("SELECT changes(),total_changes()"), Is.EqualTo("0|4"));
    Assert.That(Query("SELECT x FROM t ORDER BY x"), Is.EqualTo("1\n2"));
    Exec("COMMIT");
  }

  [Test]
  public void FailKeepsSavepointUndoAndForeignKeysStillAbortTheStatement()
  {
    Exec("CREATE TABLE p(id INTEGER PRIMARY KEY); CREATE TABLE c(pid INTEGER REFERENCES p(id)); SAVEPOINT s");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT OR FAIL INTO p VALUES(1),(1)"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT OR FAIL INTO c VALUES(1),(2)"));
    Assert.That(Query("SELECT * FROM c"), Is.Empty);
    Assert.That(Query("SELECT * FROM p"), Is.EqualTo("1"));
    Exec("ROLLBACK TO s; RELEASE s");
    Assert.That(Query("SELECT * FROM p"), Is.Empty);
  }

  [Test]
  public void DeclaredActionsSurviveReopenAndYieldToStatementOverrides()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY ON CONFLICT FAIL, k INTEGER NOT NULL ON CONFLICT IGNORE, UNIQUE(k) ON CONFLICT REPLACE)");
    Exec("INSERT INTO t VALUES(1,10),(2,NULL),(3,20)");
    if (Database.Options.SingleFile)
    {
      var options = Database.Options;
      Session.Dispose();
      Database.Dispose();
      Database = ZoneTreeSqlDatabase.Open(options);
      Session = Database.OpenSession();
    }
    Exec("INSERT INTO t VALUES(4,10),(5,NULL)");
    Exec("UPDATE t SET k=NULL WHERE id=3");
    Exec("INSERT OR IGNORE INTO t VALUES(6,20)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE OR ABORT t SET k=NULL WHERE id=3"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(7,70),(3,30)"));
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo("3|20\n4|10\n7|70"));
  }

  [Test]
  public void DeclaredReplaceUsesForeignKeyActionsAndRefreshesPendingUpdates()
  {
    Exec("CREATE TABLE p(id INTEGER PRIMARY KEY, k INTEGER UNIQUE ON CONFLICT REPLACE)");
    Exec("CREATE TABLE c(pid INTEGER REFERENCES p(id) ON DELETE CASCADE)");
    Exec("INSERT INTO p VALUES(1,10),(2,20); INSERT INTO c VALUES(2)");
    Exec("UPDATE p SET k=k+10");
    Assert.That(Query("SELECT * FROM p"), Is.EqualTo("1|20"));
    Assert.That(Query("SELECT * FROM c"), Is.Empty);
  }

  [TestCase("INSERT INTO t VALUES(1,20)")]
  [TestCase("UPDATE t SET id=1,k=20 WHERE id=3")]
  public void IgnoreDoesNotDisplaceAnEarlierConflictingRow(string sql)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY ON CONFLICT REPLACE, k INTEGER UNIQUE ON CONFLICT IGNORE)");
    Exec("INSERT INTO t VALUES(1,10),(2,20),(3,30)");
    Exec(sql);
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo("1|10\n2|20\n3|30"));
  }

  [Test]
  public void IgnoreDoesNotHideANullUpdateRowidBehindACheckViolation()
  {
    Exec("CREATE TABLE t(x INTEGER CHECK(x>0)); INSERT INTO t VALUES(2)");
    var error = Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE OR IGNORE t SET rowid=NULL,x=-1"));
    Assert.That(error.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.DataType));
    Assert.That(Query("SELECT rowid,x FROM t"), Is.EqualTo("1|2"));
  }

  [TestCase("UPDATE t SET id=NULL")]
  [TestCase("UPDATE OR IGNORE t SET oid=NULL")]
  [TestCase("INSERT INTO t VALUES(1,3) ON CONFLICT(id) DO UPDATE SET id=NULL")]
  public void InvalidUpdateRowidFailsBeforeTheTriggerCanSkipIt(string sql)
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER);
        INSERT INTO t VALUES(1,2);
        CREATE TRIGGER bu BEFORE UPDATE ON t BEGIN SELECT RAISE(IGNORE); END
        """);
    var error = Assert.Throws<ZoneTreeSqlException>(() => Exec(sql));
    Assert.That(error.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.DataType));
    Assert.That(Query("SELECT id,x FROM t"), Is.EqualTo("1|2"));
  }

  [Test]
  public void NotNullChecksOrdinaryColumnsBeforeGeneratedColumns(
      [Values("VIRTUAL", "STORED")] string kind, [Values] bool ignoreInput)
  {
    var inputAction = ignoreInput ? "IGNORE" : "ABORT";
    var generatedAction = ignoreInput ? "ABORT" : "IGNORE";
    Exec($"""
        CREATE TABLE t(x INTEGER,
          g INTEGER AS (x) {kind} NOT NULL ON CONFLICT {generatedAction},
          y INTEGER NOT NULL ON CONFLICT {inputAction});
        INSERT INTO t(x,y) VALUES(1,2)
        """);
    foreach (var sql in new[] { "INSERT INTO t(x,y) VALUES(NULL,NULL)", "UPDATE t SET x=NULL,y=NULL" })
    {
      if (ignoreInput)
        Assert.That(Exec(sql), Is.Zero);
      else
        Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(sql)).Message, Does.Contain("t.y"));
    }
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("1|1|2"));
  }

  [Test]
  public void AnEarlierNotNullPolicyCanStopALaterReplacementDefault(
      [Values("IGNORE", "ABORT")] string policy, [Values] bool before)
  {
    Exec($"""
        CREATE TABLE t(x INTEGER NOT NULL ON CONFLICT {policy},
          y INTEGER NOT NULL ON CONFLICT REPLACE DEFAULT (abs(-9223372036854775808)));
        INSERT INTO t VALUES(1,2)
        """);
    if (before)
      Exec("CREATE TRIGGER bu BEFORE UPDATE ON t BEGIN SELECT 1; END");
    foreach (var sql in new[] { "INSERT INTO t VALUES(NULL,NULL)", "UPDATE t SET x=NULL,y=NULL" })
    {
      if (policy == "IGNORE")
        Assert.That(Exec(sql), Is.Zero);
      else
        Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(sql)).Message, Does.Contain("t.x"));
    }
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("1|2"));
  }

  [Test]
  public void ReplacementDefaultsRunInColumnOrderAndNullResultsAreCheckedAgain()
  {
    Exec("""
        CREATE TABLE t(x INTEGER NOT NULL ON CONFLICT REPLACE DEFAULT (abs(-9223372036854775808)),
          y INTEGER NOT NULL ON CONFLICT IGNORE);
        CREATE TABLE u(x INTEGER NOT NULL ON CONFLICT REPLACE DEFAULT (NULLIF(1,1)),
          y INTEGER NOT NULL ON CONFLICT IGNORE)
        """);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(NULL,NULL)")).Message,
        Does.Contain("overflow"));
    Assert.That(Exec("INSERT INTO u VALUES(NULL,NULL)"), Is.Zero);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO u VALUES(NULL,2)")).Message,
        Does.Contain("u.x"));
    Assert.That(Query("SELECT * FROM u"), Is.Empty);
  }

  [Test]
  public void ReplacementCannotHideAnErrorComputingTheCandidateRow(
      [Values("VIRTUAL NOT NULL", "STORED")] string kind, [Values] bool update)
  {
    Exec($"""
        CREATE TABLE t(x INTEGER NOT NULL ON CONFLICT REPLACE DEFAULT 1,
          y INTEGER AS (CASE WHEN x IS NULL THEN abs(-9223372036854775808) ELSE x END) {kind});
        INSERT INTO t(x) VALUES(2)
        """);
    var sql = update ? "UPDATE t SET x=NULL" : "INSERT INTO t(x) VALUES(NULL)";
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(sql)).Message, Does.Contain("overflow"));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("2|2"));
  }

  [TestCase("STORED")]
  [TestCase("VIRTUAL")]
  public void ReplacementRecomputesGeneratedValuesBeforeCheckingAndIndexingThem(string kind)
  {
    Exec($"""
        CREATE TABLE t(x INTEGER NOT NULL DEFAULT 3, y INTEGER AS (x*2) {kind} NOT NULL CHECK(y>0));
        CREATE INDEX ix ON t(y)
        """);
    Assert.That(Query("INSERT OR REPLACE INTO t(x) VALUES(NULL) RETURNING x,y"), Is.EqualTo("3|6"));
    Exec("UPDATE t SET x=5");
    Assert.That(Query("UPDATE OR REPLACE t SET x=NULL RETURNING x,y"), Is.EqualTo("3|6"));
    Assert.That(Query("SELECT x FROM t INDEXED BY ix WHERE y=6"), Is.EqualTo("3"));
  }

  [Test]
  public void BeforeUpdateCanIgnoreANullBeforeItsReplacementDefaultRuns()
  {
    Exec("""
        CREATE TABLE t(x INTEGER NOT NULL DEFAULT (abs(-9223372036854775808)));
        INSERT INTO t VALUES(2);
        CREATE TRIGGER bu BEFORE UPDATE ON t WHEN NEW.x IS NULL BEGIN SELECT RAISE(IGNORE); END
        """);
    Assert.That(Query("UPDATE OR REPLACE t SET x=NULL RETURNING x"), Is.Empty);
    Assert.That(Query("SELECT x FROM t"), Is.EqualTo("2"));
  }

  [TestCase("OR REPLACE", "")]
  [TestCase("", "ON CONFLICT REPLACE")]
  public void BeforeUpdateSeesTheCandidateAndAfterUpdateSeesTheDefault(string action, string policy)
  {
    Exec($"""
        CREATE TABLE t(x INTEGER NOT NULL {policy} DEFAULT 5, y INTEGER AS (x*2) STORED);
        INSERT INTO t(x) VALUES(2);
        CREATE TABLE log(x INTEGER, y INTEGER);
        CREATE TRIGGER bu BEFORE UPDATE ON t BEGIN INSERT INTO log VALUES(NEW.x, NEW.y); END;
        CREATE TRIGGER au AFTER UPDATE ON t BEGIN INSERT INTO log VALUES(NEW.x, NEW.y); END;
        """);
    Assert.That(Query($"UPDATE {action} t SET x=NULL RETURNING x,y"), Is.EqualTo("5|10"));
    Assert.That(Query("SELECT x,y FROM log ORDER BY rowid"), Is.EqualTo("NULL|NULL\n5|10"));
  }

  [Test]
  public void ReplaceUsesTheCompiledDefaultOnlyForTheConstrainedColumn()
  {
    Exec("CREATE TABLE t(x INTEGER NOT NULL ON CONFLICT REPLACE DEFAULT (abs(-7)), y INTEGER DEFAULT 42)");
    Exec("INSERT INTO t VALUES(NULL,NULL),(5,5); UPDATE t SET x=NULL WHERE x=5");
    Assert.That(Query("SELECT * FROM t ORDER BY rowid"), Is.EqualTo("7|NULL\n7|5"));
  }

  [Test]
  public void CompositePrimaryKeyCanRollBackTheTransaction()
  {
    Exec("CREATE TABLE t(a INTEGER, b INTEGER, PRIMARY KEY(a,b) ON CONFLICT ROLLBACK)");
    Exec("BEGIN; INSERT INTO t VALUES(1,2)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(1,2)"));
    Assert.That(Session.InTransaction, Is.False);
    Assert.That(Query("SELECT * FROM t"), Is.Empty);
  }

  [Test]
  public void RowidAliasHonorsRepeatedKeyActions()
  {
    Assert.Throws<ZoneTreeSqlException>(() => Exec(
        "CREATE TABLE bad(id INTEGER PRIMARY KEY ON CONFLICT REPLACE, UNIQUE(id) ON CONFLICT IGNORE)"));
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT, UNIQUE(id) ON CONFLICT IGNORE); " +
         "INSERT INTO t VALUES(1,'first'),(1,'duplicate'),(2,'second'); UPDATE t SET id=1 WHERE id=2");
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo("1|first\n2|second"));
  }

  [Test]
  public void RepeatedKeysShareTheirActionOnlyWhenCollationsAgree()
  {
    Exec("CREATE TABLE t(k TEXT PRIMARY KEY, UNIQUE(k) ON CONFLICT IGNORE, UNIQUE(k COLLATE NOCASE) ON CONFLICT FAIL)");
    Exec("INSERT INTO t VALUES('a'),('a')");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES('A')"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE TABLE bad(k TEXT UNIQUE ON CONFLICT IGNORE, UNIQUE(k) ON CONFLICT ABORT)"));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("a"));
  }

  [Test]
  public void ExplicitTriggerIgnoreProtectsExistingRowsFromOuterReplace()
  {
    Exec("CREATE TABLE t(x INTEGER); CREATE TABLE u(k INTEGER UNIQUE,v TEXT); INSERT INTO u VALUES(1,'old'); " +
         "CREATE TRIGGER ti AFTER INSERT ON t BEGIN INSERT OR IGNORE INTO u VALUES(NEW.x,'new'); END");
    Exec("INSERT OR REPLACE INTO t VALUES(1)");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("1"));
    Assert.That(Query("SELECT v FROM u"), Is.EqualTo("old"));
  }

  [Test]
  public void DefaultStepsInheritTheNearestPolicyWithoutChangingSharedSyntax()
  {
    Exec("CREATE TABLE t(x INTEGER); CREATE TABLE u(k INTEGER); CREATE TABLE v(k INTEGER UNIQUE,n TEXT); " +
         "INSERT INTO v VALUES(1,'old'); " +
         "CREATE TRIGGER ti AFTER INSERT ON t BEGIN INSERT OR IGNORE INTO u VALUES(NEW.x); END; " +
         "CREATE TRIGGER ui AFTER INSERT ON u BEGIN INSERT INTO v VALUES(NEW.k,'new'); END; " +
         "INSERT OR REPLACE INTO t VALUES(1)");
    Assert.That(Query("SELECT n FROM v"), Is.EqualTo("old"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO u VALUES(1)"));
    Assert.That(Query("SELECT * FROM u"), Is.EqualTo("1"));
  }

  [Test]
  public void IgnoreFlowsThroughNestedTriggerSteps()
  {
    Exec("CREATE TABLE t(x INTEGER); CREATE TABLE u(k INTEGER UNIQUE); CREATE TABLE v(x INTEGER); " +
         "INSERT INTO u VALUES(1); INSERT INTO v VALUES(1); " +
         "CREATE TRIGGER ti AFTER INSERT ON t BEGIN DELETE FROM v; END; " +
         "CREATE TRIGGER vd AFTER DELETE ON v BEGIN INSERT INTO u VALUES(OLD.x); END; " +
         "INSERT OR IGNORE INTO t VALUES(1),(2)");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("1\n2"));
    Assert.That(Query("SELECT * FROM v"), Is.Empty);
  }

  [Test]
  public void ExplicitTriggerAbortUndoesOuterUpdateEvenWithIgnore()
  {
    Exec("CREATE TABLE t(x INTEGER); CREATE TABLE u(k INTEGER UNIQUE); INSERT INTO t VALUES(0); INSERT INTO u VALUES(1),(2); " +
         "CREATE TRIGGER tu AFTER UPDATE ON t BEGIN UPDATE OR ABORT u SET k=NEW.x WHERE k=2; END");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE OR IGNORE t SET x=1"));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("0"));
    Assert.That(Query("SELECT * FROM u ORDER BY k"), Is.EqualTo("1\n2"));
  }

  [TestCase("", "ROLLBACK", false)]
  [TestCase("TEMP", "ROLLBACK", false)]
  [TestCase("", "ABORT", true)]
  public void DropCascadeHonorsTriggerRollback(string temp, string action, bool remainsOpen)
  {
    Exec($"CREATE {temp} TABLE p(id INTEGER PRIMARY KEY); " +
         $"CREATE {temp} TABLE c(pid INTEGER REFERENCES p(id) ON DELETE CASCADE); " +
         "INSERT INTO p VALUES(1); INSERT INTO c VALUES(1); " +
         $"CREATE {temp} TRIGGER stop BEFORE DELETE ON c BEGIN SELECT RAISE({action},'stop'); END; " +
         "BEGIN; INSERT INTO p VALUES(9)");
    Assert.Catch<ZoneTreeSqlException>(() => Exec("DROP TABLE p"));
    Assert.That(Session.InTransaction, Is.EqualTo(remainsOpen));
    if (remainsOpen)
      Exec("COMMIT");
    Assert.That(Query("SELECT * FROM p ORDER BY id"), Is.EqualTo(remainsOpen ? "1\n9" : "1"));
    Assert.That(Query("SELECT * FROM c"), Is.EqualTo("1"));
  }
}
