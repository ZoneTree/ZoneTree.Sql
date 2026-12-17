namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class TriggerStateTests(string storage) : SqlTestBase(storage)
{
  [TestCase("AFTER UPDATE OF amuont ON t")]
  [TestCase("BEFORE UPDATE OF id,amuont ON t")]
  [TestCase("AFTER UPDATE OF rowid ON keyed")]
  [TestCase("INSTEAD OF UPDATE OF amount ON v")]
  public void UpdateOfMustNameColumnsOfTheTriggerTarget(string clause)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY,amount INTEGER); " +
         "CREATE TABLE keyed(k TEXT PRIMARY KEY); CREATE VIEW v AS SELECT amount AS total FROM t");
    Assert.Throws<ZoneTreeSqlException>(() => Exec($"CREATE TRIGGER tr {clause} BEGIN SELECT 1; END"));
    Assert.That(Query("SELECT name FROM sqlite_schema WHERE type='trigger'"), Is.Empty);
  }

  [TestCase("t", "AFTER")]
  [TestCase("v", "INSTEAD OF")]
  public void DropCannotSilentlyDisableAnUpdateOfTrigger(string target, string timing)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, amount INTEGER); CREATE VIEW v AS SELECT * FROM t; " +
         "CREATE TABLE log(x INTEGER); INSERT INTO t VALUES(1,0); " +
         $"CREATE TRIGGER tr {timing} UPDATE OF Amount ON {target} BEGIN INSERT INTO log VALUES(1); END");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("ALTER TABLE t DROP COLUMN amount"));
    Exec($"UPDATE {target} SET amount=5");
    Assert.That(Query("SELECT x FROM log"), Is.EqualTo("1"));
  }

  [Test]
  public void InsertRowidIsVisibleToAfterTriggersAndRestoredOnExit()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY); CREATE TABLE log(id INTEGER PRIMARY KEY,a INTEGER,b INTEGER); " +
         "CREATE TRIGGER ti AFTER INSERT ON t BEGIN " +
         "INSERT INTO log VALUES(NEW.id*2,last_insert_rowid(),0); UPDATE log SET b=last_insert_rowid(); END; " +
         "CREATE TRIGGER tu AFTER UPDATE ON t BEGIN INSERT INTO log VALUES(41,last_insert_rowid(),0); END; " +
         "INSERT INTO t VALUES(13); UPDATE t SET id=14");
    Assert.That(Query("SELECT * FROM log ORDER BY id"), Is.EqualTo("26|13|26\n41|13|0"));
    Assert.That(Session.LastInsertRowid, Is.EqualTo(13));
  }

  [Test]
  public void NestedChangesCountThePreviousDmlStepAtTheSameDepth()
  {
    Exec("CREATE TABLE a(x INTEGER); CREATE TABLE b(x INTEGER); CREATE TABLE c(x INTEGER); CREATE TABLE log(n INTEGER); " +
         "CREATE TRIGGER ai BEFORE INSERT ON a BEGIN INSERT INTO b VALUES(1),(2); SELECT 1; INSERT INTO log VALUES(changes()); END; " +
         "CREATE TRIGGER bi AFTER INSERT ON b BEGIN INSERT INTO c VALUES(1),(2),(3); INSERT INTO log VALUES(changes()); END");
    Assert.That(Exec("INSERT INTO a VALUES(1)"), Is.EqualTo(1));
    Assert.That(Query("SELECT n FROM log ORDER BY rowid"), Is.EqualTo("3\n3\n2"));
    Assert.That(Query("SELECT changes()"), Is.EqualTo("1"));
  }

  [Test]
  public void TotalCountsTriggerStepsAndCascadeWritesButChangesOnlyCountsDirectRows()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY); CREATE TABLE child(k INTEGER REFERENCES t ON DELETE CASCADE); " +
         "CREATE TABLE log(n INTEGER); CREATE TRIGGER cd AFTER DELETE ON child BEGIN INSERT INTO log VALUES(OLD.k); END; " +
         "INSERT INTO t VALUES(1); INSERT INTO child VALUES(1),(1)");
    Assert.That(Exec("DELETE FROM t"), Is.EqualTo(1));
    Assert.That(Query("SELECT changes(),total_changes()"), Is.EqualTo("1|8"));
  }

  [Test]
  public void RetriedDropCascadeCountsOnlyCommittedTriggerSteps()
  {
    using var other = Database.OpenSession();
    var calls = 0;
    Database.CreateFunction("update_child_once", 1, Types.SqlType.Integer, args =>
    {
      if (++calls == 1)
        other.Execute("UPDATE child SET value=value+1 WHERE id=1");
      return args[0];
    }, deterministic: false);
    Exec("""
        CREATE TABLE p(id INTEGER PRIMARY KEY);
        CREATE TABLE child(id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p ON DELETE CASCADE, value INTEGER);
        CREATE TABLE log(previous INTEGER, before_delete INTEGER);
        INSERT INTO p VALUES(1);
        INSERT INTO child VALUES(1,1,7);
        CREATE TRIGGER bd BEFORE DELETE ON child BEGIN
          INSERT INTO log VALUES(total_changes(),OLD.value);
          SELECT update_child_once(OLD.id);
        END;
        """);
    Exec("DROP TABLE p");
    Assert.That(calls, Is.EqualTo(2));
    Assert.That(Query("SELECT previous,before_delete FROM log"), Is.EqualTo("2|8"));
    Assert.That(Query("SELECT total_changes()"), Is.EqualTo("4"));
    Assert.That(Query("SELECT count(*) FROM child"), Is.EqualTo("0"));
  }

  [Test]
  public void SchemaRetryRestoresSessionValuesReadByTheInsert()
  {
    using var other = Database.OpenSession();
    var calls = 0;
    Database.CreateFunction("rebuild_once", 1, Types.SqlType.Integer, args =>
    {
      if (++calls == 1)
        other.Execute("CREATE INDEX ix ON t(prior)");
      return args[0];
    }, deterministic: false);
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, prior INTEGER, total INTEGER);
        INSERT INTO t VALUES(7,NULL,NULL);
        CREATE TABLE log(n INTEGER);
        CREATE TRIGGER ai AFTER INSERT ON t BEGIN
          INSERT INTO log VALUES(NEW.id);
          SELECT rebuild_once(NEW.id);
        END;
        """);
    Assert.That(Exec("INSERT INTO t VALUES(10,last_insert_rowid(),total_changes())"), Is.EqualTo(1));
    Assert.That(calls, Is.EqualTo(2));
    Assert.That(Query("SELECT prior,total FROM t WHERE id=10"), Is.EqualTo("7|1"));
    Assert.That(Query("SELECT n FROM log"), Is.EqualTo("10"));
    Assert.That(Query("SELECT changes(),total_changes(),last_insert_rowid()"), Is.EqualTo("1|3|10"));
  }

  [Test]
  public void RetryDoesNotDoubleCountDiscardedTriggerWrites()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER); INSERT INTO t VALUES(1,1); " +
         "CREATE TABLE log(n INTEGER); CREATE TRIGGER bu BEFORE UPDATE ON t BEGIN INSERT INTO log VALUES(NEW.x); END");
    using var other = Database.OpenSession();
    var first = true;
    Database.CreateFunction("interfere", 1, Types.SqlType.Integer, args =>
    {
      if (first)
      {
        first = false;
        other.Execute("UPDATE t SET x=x+10 WHERE id=1");
      }
      return args[0];
    }, deterministic: false);
    Exec("UPDATE t SET x=interfere(x)+1 WHERE id=1");
    Assert.That(Query("SELECT changes(),total_changes(),x FROM t"), Is.EqualTo("1|3|12"));
    Assert.That(Query("SELECT count(*) FROM log"), Is.EqualTo("2"));
  }

  [TestCase("BEFORE")]
  [TestCase("AFTER")]
  public void WhenSubqueriesObservePreviousFiringsInTheSameStatement(string time)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY); CREATE TABLE log(n INTEGER); " +
         $"CREATE TRIGGER ti {time} INSERT ON t WHEN NOT EXISTS (SELECT 1 FROM log) " +
         "BEGIN INSERT INTO log VALUES(new.id); END; INSERT INTO t VALUES(1),(2),(3)");
    Assert.That(Query("SELECT n FROM log"), Is.EqualTo("1"));
    Exec("DELETE FROM log; INSERT INTO t VALUES(4),(5)");
    Assert.That(Query("SELECT n FROM log"), Is.EqualTo("4"));
  }

  [TestCase("id INTEGER PRIMARY KEY")]
  [TestCase("id INTEGER")]
  public void UpdateOfUsesTheWrittenNameEvenForAliasesOfOnePhysicalKey(string id)
  {
    Exec($"CREATE TABLE t({id},x INTEGER UNIQUE); INSERT INTO t VALUES(1,1); CREATE TABLE log(n TEXT)");
    foreach (var column in new[] { "id", "rowid", "oid", "_rowid_" })
      Exec($"CREATE TRIGGER tr_{column} AFTER UPDATE OF {column} ON t BEGIN INSERT INTO log VALUES('{column}'); END");
    Exec("UPDATE t SET RoWiD=2; UPDATE t SET (oid,x)=(3,2); UPDATE t SET id=4; " +
         "INSERT INTO t(x) VALUES(2) ON CONFLICT(x) DO UPDATE SET _rowid_=5");
    Assert.That(Query("SELECT n FROM log ORDER BY rowid"), Is.EqualTo("rowid\noid\nid\n_rowid_"));
  }

  [TestCase("BEFORE")]
  [TestCase("AFTER")]
  public void TriggerInsertsCannotExtendALiveUpdateScan(string time)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY,x INTEGER NOT NULL); " +
         "INSERT INTO t SELECT value,0 FROM generate_series(1,6000); " +
         $"CREATE TRIGGER tu {time} UPDATE OF x ON t WHEN old.id=1 BEGIN INSERT INTO t VALUES(8000,50); END");
    Assert.That(Exec("UPDATE t SET x=x+1"), Is.EqualTo(6_000));
    Assert.That(Query("SELECT count(*),sum(x),max(x) FROM t"), Is.EqualTo("6001|6050|50"));
  }

  [Test]
  public void TriggerStepsAndCascadesShareTheOuterStatementClock()
  {
    Exec("""
        CREATE TABLE p(id INTEGER PRIMARY KEY,stamp TEXT);
        CREATE TABLE c(pid INTEGER REFERENCES p ON UPDATE CASCADE);
        CREATE TABLE log(first TEXT,second TEXT);
        INSERT INTO p VALUES(1,NULL);
        INSERT INTO c VALUES(1);
        CREATE TRIGGER u AFTER UPDATE ON c BEGIN
          INSERT INTO log SELECT stamp,datetime('now','subsec') FROM p WHERE id=new.pid;
        END;
        CREATE TRIGGER v AFTER UPDATE ON p BEGIN
          INSERT INTO log VALUES(new.stamp,datetime('now','subsec'));
        END;
        UPDATE p SET id=2,stamp=datetime('now','subsec');
        """);
    Assert.That(Query("SELECT count(*),count(DISTINCT first),sum(first=second) FROM log"), Is.EqualTo("2|1|2"));
  }

  [Test]
  public void RecursionGuardDoesNotSuppressTriggersInAnIndependentSession()
  {
    using var other = Database.OpenSession();
    Database.CreateFunction("insert_other", 1, Types.SqlType.Integer, args =>
    {
      if (args[0].Int64 == 1)
        other.Execute("INSERT INTO t VALUES(2)");
      return args[0];
    }, deterministic: false);
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY);
        CREATE TABLE log(n INTEGER PRIMARY KEY);
        CREATE TRIGGER ti AFTER INSERT ON t BEGIN
          INSERT INTO log VALUES(insert_other(new.id));
        END;
        INSERT INTO t VALUES(1);
        """);
    Assert.That(Query("SELECT n FROM log ORDER BY n"), Is.EqualTo("1\n2"));
  }

  [TestCase("INSERT", "old.x", "INSERT INTO t VALUES(2)")]
  [TestCase("DELETE", "new.x", "DELETE FROM t")]
  [TestCase("INSERT", "x", "INSERT INTO t VALUES(2)")]
  [TestCase("UPDATE", "x", "UPDATE t SET x=2")]
  public void MissingTriggerRowsAndUnqualifiedNamesCannotSilentlyBind(string action, string reference, string sql)
  {
    Exec("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(1); CREATE TABLE log(n INTEGER); " +
         $"CREATE TRIGGER tr AFTER {action} ON t BEGIN INSERT INTO log VALUES({reference}); END");
    var error = Assert.Throws<ZoneTreeSqlException>(() => Exec(sql));
    Assert.That(error.Message, Does.Contain("no such column"));
    Assert.That(Query("SELECT x FROM t"), Is.EqualTo("1"));
    Assert.That(Query("SELECT * FROM log"), Is.Empty);
  }

  [TestCase("AFTER INSERT", "INSERT OR IGNORE INTO t VALUES (1,1)")]
  [TestCase("AFTER INSERT", "INSERT INTO t VALUES (1,1)")]
  [TestCase("BEFORE INSERT", "INSERT INTO t SELECT * FROM t WHERE 0")]
  [TestCase("AFTER UPDATE OF v", "UPDATE t SET v=7 WHERE 0")]
  [TestCase("AFTER UPDATE OF v", "INSERT INTO t VALUES (2,1) ON CONFLICT(id) DO UPDATE SET v=excluded.v")]
  [TestCase("BEFORE DELETE", "DELETE FROM t WHERE 0")]
  public void BindMatchingTriggerBodiesBeforeLookingForRowsOrConflicts(string action, string sql)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER); INSERT INTO t VALUES(1,1); " +
         $"CREATE TRIGGER broken {action} ON t BEGIN SELECT wen.id; END");
    Assert.That(() => Exec(sql), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("wen.id"));
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("1|1"));
    if (action.Contains("UPDATE OF"))
      Assert.That(Exec("UPDATE t SET id=2"), Is.EqualTo(1));
  }
}
