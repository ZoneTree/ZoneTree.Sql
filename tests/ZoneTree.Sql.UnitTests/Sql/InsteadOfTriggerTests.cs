namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// INSERT, UPDATE and DELETE on views through INSTEAD OF triggers, against results from
/// SQLite 3.53.
/// </summary>
public sealed class InsteadOfTriggerTests : SqlTestBase
{
  [SetUp]
  public void CreateView()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, b INTEGER)");
    Exec("CREATE VIEW v AS SELECT id, upper(a) AS ua, b * 2 AS b2 FROM t");
    Exec("CREATE TABLE log (msg TEXT)");
    Exec("CREATE TRIGGER vi INSTEAD OF INSERT ON v BEGIN " +
        "INSERT INTO t VALUES (NEW.id, lower(NEW.ua), NEW.b2 / 2); " +
        "INSERT INTO log VALUES ('ins ' || NEW.id || ' ' || coalesce(NEW.ua, 'null') || ' ' || coalesce(NEW.b2, 'null')); END");
    Exec("CREATE TRIGGER vu INSTEAD OF UPDATE OF b2 ON v BEGIN " +
        "UPDATE t SET b = NEW.b2 / 2 WHERE id = OLD.id; INSERT INTO log VALUES ('upd ' || OLD.id || ' ' || OLD.b2 || '->' || NEW.b2); END");
    Exec("CREATE TRIGGER vd INSTEAD OF DELETE ON v BEGIN DELETE FROM t WHERE id = OLD.id; INSERT INTO log VALUES ('del ' || OLD.id); END");
  }

  [Test]
  public void RunsTheTriggers()
  {
    Assert.That(Exec("INSERT INTO v VALUES (1, 'X', 10), (2, 'Y', 20)"), Is.EqualTo(0));
    Exec("INSERT INTO v (id) VALUES (3)");
    Assert.That(Query("SELECT * FROM v ORDER BY id"), Is.EqualTo("1|X|10\n2|Y|20\n3|NULL|NULL"));
    Assert.That(Exec("UPDATE v SET b2 = b2 + 2 WHERE id < 3"), Is.EqualTo(0));
    Assert.That(Query("SELECT * FROM v ORDER BY id"), Is.EqualTo("1|X|12\n2|Y|22\n3|NULL|NULL"));
    Exec("DELETE FROM v WHERE b2 > 20");
    Assert.That(Query("SELECT msg FROM log"), Is.EqualTo("ins 1 X 10\nins 2 Y 20\nins 3 null null\nupd 1 10->12\nupd 2 20->22\ndel 2"));
    Exec("INSERT INTO v SELECT id + 10, ua, b2 FROM v");
    Assert.That(Query("SELECT id, a, b FROM t ORDER BY id"), Is.EqualTo("1|x|6\n3|NULL|NULL\n11|x|6\n13|NULL|NULL"));
  }

  [Test]
  public void Returning()
  {
    Assert.That(Query("INSERT INTO v VALUES (9, 'z', 2) RETURNING *"), Is.EqualTo("9|z|2"));
    Assert.That(Query("UPDATE v SET b2 = 8 RETURNING id, b2"), Is.EqualTo("9|8"));
    Assert.That(Query("DELETE FROM v RETURNING ua"), Is.EqualTo("Z"));
  }

  [Test]
  public void ReturningSkipsRowsIgnoredByInsteadOfTriggers()
  {
    Exec("""
        CREATE VIEW w AS SELECT id FROM t;
        CREATE TRIGGER wi INSTEAD OF INSERT ON w BEGIN
          SELECT RAISE(IGNORE) WHERE NEW.id=2;
          INSERT INTO t(id) VALUES(NEW.id);
        END;
        CREATE TRIGGER wu INSTEAD OF UPDATE ON w BEGIN
          SELECT RAISE(IGNORE) WHERE OLD.id=1;
          UPDATE t SET id=NEW.id WHERE id=OLD.id;
        END;
        CREATE TRIGGER wd INSTEAD OF DELETE ON w BEGIN
          SELECT RAISE(IGNORE) WHERE OLD.id=13;
          DELETE FROM t WHERE id=OLD.id;
        END;
        """);
    Assert.That(Query("INSERT INTO w VALUES(1),(2),(3) RETURNING id"), Is.EqualTo("1\n3"));
    Assert.That(Query("UPDATE w SET id=id+10 RETURNING id"), Is.EqualTo("13"));
    Assert.That(Query("DELETE FROM w RETURNING id"), Is.EqualTo("1"));
    Assert.That(Query("SELECT id FROM t"), Is.EqualTo("13"));
  }

  [Test]
  public void ViewWritesReserveBufferedInputsAndAssignmentsBeforeFiringTriggers()
  {
    Exec("""
        CREATE VIEW w AS SELECT id,a FROM t;
        CREATE TRIGGER wi INSTEAD OF INSERT ON w BEGIN INSERT INTO log VALUES('insert'); END;
        CREATE TRIGGER wu INSTEAD OF UPDATE ON w BEGIN INSERT INTO log VALUES('update'); END;
        CREATE TRIGGER wd INSTEAD OF DELETE ON w BEGIN INSERT INTO log VALUES('delete'); END;
        INSERT INTO t(id,a) VALUES(1,'x'),(2,repeat('y',8192));
        """);
    Session.QueryMemoryLimit = 4096;
    foreach (var sql in new[]
    {
      "INSERT INTO w SELECT id,a FROM t",
      "UPDATE w SET a=repeat(a,8192) WHERE id=1",
      "DELETE FROM w",
    })
      Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(sql), sql).Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Assert.That(Query("SELECT msg FROM log"), Is.Empty);
    Exec("UPDATE w SET a='small' WHERE id=1");
    Assert.That(Query("SELECT msg FROM log"), Is.EqualTo("update"));
  }

  [Test]
  public void UpdateFrom()
  {
    Exec("INSERT INTO v VALUES (1, 'X', 10), (2, 'Y', 20)");
    Exec("CREATE TABLE n (id INTEGER PRIMARY KEY, v INTEGER)");
    Exec("INSERT INTO n VALUES (2, 40)");
    Exec("UPDATE v SET b2 = n.v FROM n WHERE n.id = v.id");
    Assert.That(Query("SELECT id, b2 FROM v ORDER BY id"), Is.EqualTo("1|10\n2|40"));
  }

  [Test]
  public void Errors()
  {
    Assert.That(() => Exec("UPDATE v SET ua = 'q'"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("cannot modify v because it is a view"));
    Assert.That(() => Exec("INSERT INTO v VALUES (10, 'z', 2) ON CONFLICT DO NOTHING"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("cannot UPSERT a view"));
    Exec("CREATE VIEW w AS SELECT * FROM t");
    Assert.That(() => Exec("DELETE FROM w"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("cannot modify w because it is a view"));
    // DROP VIEW drops its triggers.
    Exec("DROP VIEW v");
    Assert.That(Query("SELECT count(*) FROM sqlite_schema WHERE type = 'trigger'"), Is.EqualTo("0"));
  }

  [Test]
  public void PreparedStatementSeesNewTriggers()
  {
    Exec("DROP TRIGGER vd");
    Assert.That(() => Exec("DELETE FROM v"), Throws.TypeOf<ZoneTreeSqlException>());
    Exec("INSERT INTO v VALUES (1, 'X', 10)");
    Exec("CREATE TRIGGER vd INSTEAD OF DELETE ON v BEGIN DELETE FROM t WHERE id = OLD.id; END");
    Exec("DELETE FROM v");
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("0"));
  }
}
