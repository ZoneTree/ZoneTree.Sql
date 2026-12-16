namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// ZoneTreeSqlSession.Reset returns a session to the state of a new one, as a pool hands it to its next user:
/// the transaction rolled back, statements' executions ended, TEMP objects dropped, settings and counters
/// restored; prepared statements, cached plans and the host's restrictions kept.
/// </summary>
public sealed class SessionResetTests : SqlTestBase
{
  [Test]
  public void RollsBackTheTransactionAndItsSavepoints()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    Exec("INSERT INTO t VALUES (1)");
    Exec("BEGIN");
    Exec("INSERT INTO t VALUES (2)");
    Exec("SAVEPOINT a");
    Exec("INSERT INTO t VALUES (3)");
    Exec("SAVEPOINT b");
    Exec("DELETE FROM t WHERE id = 1");
    Session.Reset();
    Assert.That(Session.InTransaction, Is.False);
    Assert.That(Query("SELECT group_concat(id) FROM t"), Is.EqualTo("1"));
    // No savepoint is left, and a transaction begins as in a new session.
    Assert.That(() => Exec("RELEASE a"), Throws.TypeOf<ZoneTreeSqlException>());
    Exec("BEGIN");
    Exec("INSERT INTO t VALUES (4)");
    Exec("COMMIT");
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("2"));
  }

  [Test]
  public void RollsBackASavepointThatStartedTheTransaction()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    Exec("SAVEPOINT outer_one");
    Exec("INSERT INTO t VALUES (1)");
    Session.Reset();
    Assert.That(Session.InTransaction, Is.False);
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("0"));
  }

  [Test]
  public void EndsTheExecutionsOfStatementsAndReleasesTheirSnapshots()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    Exec("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 5000)");
    using var scan = Session.Prepare("SELECT id FROM t ORDER BY id");
    using var other = Session.Prepare("SELECT v FROM t WHERE id > ?1");
    using var pragma = Session.Prepare("PRAGMA table_info(t)");
    Assert.That(scan.Step(), Is.True);
    Assert.That(scan.Step(), Is.True);
    Assert.That(scan.GetInt64(0), Is.EqualTo(2));
    other.Bind(1, 4998L);
    Assert.That(other.Step(), Is.True);
    Assert.That(pragma.Step(), Is.True);
    Assert.That(Session.PinsSnapshot, Is.True);

    Session.Reset();
    Assert.That(Session.PinsSnapshot, Is.False, "no execution, cached read or transaction holds a snapshot");
    Assert.That(() => scan.GetInt64(0), Throws.TypeOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.Misuse));

    // The statements stay prepared, with their bindings, and run again from the start.
    Assert.That(scan.Step(), Is.True);
    Assert.That(scan.GetInt64(0), Is.EqualTo(1));
    var rows = new List<string>();
    while (other.Step())
      rows.Add(other.GetString(0));
    Assert.That(rows, Is.EqualTo(new[] { "v4999", "v5000" }));
    Assert.That(pragma.Step(), Is.True);
    Assert.That(pragma.GetString(1), Is.EqualTo("id"));
    scan.Reset();
    pragma.Reset();
  }

  [Test]
  public void EndsAStatementReadingInTheTransactionBeforeRollingItBack()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    Exec("INSERT INTO t SELECT value FROM generate_series(1, 3000)");
    Exec("BEGIN");
    Exec("DELETE FROM t WHERE id <= 1000");
    using var scan = Session.Prepare("SELECT id FROM t ORDER BY id");
    Assert.That(scan.Step(), Is.True);
    Assert.That(scan.GetInt64(0), Is.EqualTo(1001));
    Session.Reset();
    Assert.That(Session.PinsSnapshot, Is.False);
    Assert.That(scan.Step(), Is.True);
    Assert.That(scan.GetInt64(0), Is.EqualTo(1), "the delete rolled back");
    scan.Reset();
  }

  [Test]
  public void DiscardingTemporaryTablesNeverFiresCascadesAgainstMain()
  {
    Exec("CREATE TABLE audit(k INTEGER)");
    const string setup = """
        CREATE TEMP TABLE p(id INTEGER PRIMARY KEY);
        CREATE TEMP TABLE c(pid INTEGER REFERENCES p ON DELETE CASCADE);
        CREATE TEMP TRIGGER log AFTER DELETE ON c BEGIN INSERT INTO audit VALUES(OLD.pid); END;
        INSERT INTO p VALUES(1); INSERT INTO c VALUES(1);
        """;
    using (var owner = Database.OpenSession())
    {
      owner.Execute(setup);
      owner.Reset();
      Assert.That(Query("SELECT * FROM audit"), Is.Empty);
      owner.Execute(setup);
    }
    Assert.That(Query("SELECT * FROM audit"), Is.Empty);
  }

  [Test]
  public void DropsTheSessionsTempObjectsAndNoOthers()
  {
    Exec("CREATE TABLE main_t (id INTEGER PRIMARY KEY, v TEXT)");
    Exec("CREATE TABLE log (msg TEXT)");
    Exec("CREATE TEMP TABLE scratch (id INTEGER PRIMARY KEY, label TEXT)");
    Exec("CREATE INDEX scratch_label ON scratch (label)");
    Exec("INSERT INTO scratch SELECT value, 'x' || value FROM generate_series(1, 2000)");
    Exec("CREATE TEMP VIEW scratch_view AS SELECT label FROM scratch");
    Exec("CREATE TEMP TRIGGER main_log AFTER INSERT ON main_t BEGIN INSERT INTO log VALUES ('logged'); END");
    // A TEMP table that shadows a main one.
    Exec("CREATE TEMP TABLE main_t (z TEXT)");
    // One created in the open transaction, which the rollback undoes.
    Exec("BEGIN");
    Exec("CREATE TEMP TABLE in_tx (x INTEGER)");
    Exec("INSERT INTO in_tx VALUES (1)");
    using var other = Database.OpenSession();
    other.Execute("CREATE TEMP TABLE scratch (theirs INTEGER)");
    other.Execute("INSERT INTO scratch VALUES (42)");
    Assert.That(Query("SELECT count(*) FROM sqlite_temp_schema"), Is.EqualTo("6"));

    Session.Reset();
    Assert.That(Query("SELECT count(*) FROM sqlite_temp_schema"), Is.EqualTo("0"));
    foreach (var name in new[] { "scratch", "scratch_view", "in_tx" })
      Assert.That(() => Query($"SELECT * FROM {name}"), Throws.TypeOf<ZoneTreeSqlException>(), name);
    // The main table is seen again, and the TEMP trigger on it is gone.
    Exec("INSERT INTO main_t VALUES (1, 'main')");
    Assert.That(Query("SELECT v FROM main_t"), Is.EqualTo("main"));
    Assert.That(Query("SELECT count(*) FROM log"), Is.EqualTo("0"));
    // Another session's TEMP objects stay.
    Assert.That(other.ExecuteScalar("SELECT theirs FROM scratch"), Is.EqualTo(42L));
    // The names are free again.
    Exec("CREATE TEMP TABLE scratch (id INTEGER PRIMARY KEY)");
    Assert.That(Query("SELECT count(*) FROM scratch"), Is.EqualTo("0"));
  }

  [Test]
  public void RestoresTheSettingsOfANewSession()
  {
    // A new session starts at the database's options, read when it opens.
    Database.Options.QueryMemoryLimit = 1 << 20;
    using var fresh = Database.OpenSession();
    var expected = Settings(fresh);

    Exec("PRAGMA synchronous = FULL");
    Exec("PRAGMA case_sensitive_like = 1");
    Exec("PRAGMA foreign_keys = 0");
    Exec("PRAGMA defer_foreign_keys = 1");
    Exec("PRAGMA busy_timeout = 7");
    Exec("PRAGMA query_memory_limit = 4096");
    Exec("PRAGMA threads = 0");
    Exec("PRAGMA query_only = 1");
    Assert.That(Settings(Session), Is.Not.EqualTo(expected));

    Session.Reset();
    Assert.That(Settings(Session), Is.EqualTo(expected));
    Assert.That(Query("PRAGMA query_only"), Is.EqualTo("0"));
    Assert.That(Query("PRAGMA case_sensitive_like"), Is.EqualTo("0"));
    Assert.That(Query("PRAGMA threads"), Is.EqualTo((Database.Options.MaxDegreeOfParallelism - 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
    // Writable again.
    Exec("CREATE TABLE t (x INTEGER)");
    // LIKE ignores case again.
    Assert.That(Query("SELECT 'ABC' LIKE 'abc'"), Is.EqualTo("1"));
  }

  static string Settings(ZoneTreeSqlSession s) =>
      $"{s.Synchronous} {s.CaseSensitiveLike} {s.ForeignKeys} {s.DeferForeignKeys} {s.BusyTimeout} {s.QueryMemoryLimit} {s.ReadOnly} {s.MaxDegreeOfParallelism}";

  [Test]
  public void ClearsTheCounters()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
    Exec("INSERT INTO t (v) VALUES (1), (2), (3)");
    Exec("UPDATE t SET v = v + 1 WHERE id < 3");
    Assert.That((Session.LastInsertRowid, Session.Changes, Session.TotalChanges), Is.EqualTo((3L, 2L, 5L)));
    Session.Reset();
    Assert.That((Session.LastInsertRowid, Session.Changes, Session.TotalChanges), Is.EqualTo((0L, 0L, 0L)));
    Assert.That(Query("SELECT last_insert_rowid(), changes(), total_changes()"), Is.EqualTo("0|0|0"));
  }

  [Test]
  public void KeepsPreparedStatementsCachedPlansAndRestrictions()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    using var insert = Session.Prepare("INSERT INTO t (id, v) VALUES (?1, ?2)");
    insert.Bind(1, 1L);
    insert.Bind(2, "a");
    insert.Execute();
    var restrictions = new ZoneTreeSqlRestrictions { NoFileAccess = true, ReadOnly = true, MaxDegreeOfParallelism = 2 };
    Session.Restrictions = restrictions;
    Session.Reset();
    Assert.That(Session.Restrictions, Is.SameAs(restrictions));
    Assert.That(Session.ReadOnly, Is.True, "the host's read-only stays");
    Assert.That(() => insert.Execute(), Throws.TypeOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    Session.Restrictions = null;
    // The bindings stayed: id 1 again.
    Assert.That(() => insert.Execute(), Throws.TypeOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.Constraint));
    insert.Bind(1, 2L);
    Assert.That(insert.Execute(), Is.EqualTo(1));
    // The session's cached statements run as before.
    Assert.That(Exec("INSERT INTO t (id, v) VALUES (?1, ?2)", 3L, "c"), Is.EqualTo(1));
    Session.Reset();
    Assert.That(Exec("INSERT INTO t (id, v) VALUES (?1, ?2)", 4L, "d"), Is.EqualTo(1));
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("4"));
  }

  [Test]
  public void ForgetsTheBindingsOfTheSessionsCachedStatements()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, owner TEXT)");
    Exec("INSERT INTO t VALUES (1, 'alice'), (2, 'alice'), (3, 'bob')");
    const string sql = "SELECT count(*) FROM t WHERE owner = ?1";
    using (var fresh = Database.OpenSession())
      Assert.That(fresh.ExecuteScalar(sql), Is.EqualTo(0L));
    Assert.That(Session.ExecuteScalar(sql, "alice"), Is.EqualTo(2L));
    Session.Reset();
    // The next user's call without a value finds what a new session finds.
    Assert.That(Session.ExecuteScalar(sql), Is.EqualTo(0L));
    // A call binds its values and NULL to the rest, whatever the call before bound.
    const string two = "SELECT count(*) FROM t WHERE owner = ?1 OR id = ?2";
    Assert.That(Session.ExecuteScalar(two, "bob", 1L), Is.EqualTo(2L));
    Assert.That(Session.ExecuteScalar(two, "bob"), Is.EqualTo(1L));
    Assert.That(Session.Execute("UPDATE t SET owner = ?2 WHERE id = ?1", 3L, "carol"), Is.EqualTo(1));
    Assert.That(Session.Execute("UPDATE t SET owner = ?2 WHERE id = ?1", 3L), Is.EqualTo(1));
    Assert.That(Query("SELECT owner FROM t WHERE id = 3"), Is.EqualTo("NULL"));
  }

  [Test]
  public void CreateTableAsFollowsCaseSensitiveLike()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
    Exec("INSERT INTO t VALUES (1, 'ABC'), (2, 'abc')");
    Exec("CREATE TABLE loose AS SELECT id FROM t WHERE name LIKE 'abc'");
    Exec("PRAGMA case_sensitive_like = 1");
    Exec("CREATE TABLE strict AS SELECT id FROM t WHERE name LIKE 'abc'");
    Assert.That(Query("SELECT count(*) FROM loose"), Is.EqualTo("2"));
    Assert.That(Query("SELECT group_concat(id) FROM strict"), Is.EqualTo("2"));
  }

  [Test]
  public void CachedPlansFollowCaseSensitiveLike()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)");
    Exec("CREATE TABLE log (id INTEGER PRIMARY KEY, matched BOOLEAN)");
    Exec("CREATE TRIGGER t_insert AFTER INSERT ON t BEGIN INSERT INTO log (matched) VALUES (NEW.name LIKE 'abc'); END");
    Exec("INSERT INTO t (id, name) VALUES (1, 'ABC')");
    const string sql = "SELECT count(*) FROM t WHERE name LIKE 'abc'";
    using var prepared = Session.Prepare(sql);
    string Count()
    {
      Assert.That(prepared.Step(), Is.True);
      var n = prepared.GetInt64(0);
      prepared.Reset();
      // The session's cached statement, and the plan a disposed statement left.
      return $"{n} {Session.ExecuteScalar(sql)} {Query(sql)}";
    }
    Assert.That(Count(), Is.EqualTo("1 1 1"));
    // Changed in the session: the plans of SQL already run follow.
    Exec("PRAGMA case_sensitive_like = 1");
    Assert.That(Count(), Is.EqualTo("0 0 0"));
    Exec("INSERT INTO t (id, name) VALUES (?1, ?2)", 2L, "ABC");
    // Reset restores it, and the plans follow again.
    Session.Reset();
    Assert.That(Query("PRAGMA case_sensitive_like"), Is.EqualTo("0"));
    Assert.That(Count(), Is.EqualTo("2 2 2"));
    Exec("INSERT INTO t (id, name) VALUES (?1, ?2)", 3L, "ABC");
    // The trigger's program too: case-insensitive, case-sensitive, then case-insensitive again.
    Assert.That(Query("SELECT group_concat(matched) FROM (SELECT matched FROM log ORDER BY id)"), Is.EqualTo("1,0,1"));
  }

  [Test]
  public void CostsNothingWhenTheSessionHoldsNothing()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    Session.Reset();
    Session.Reset();
    long least = long.MaxValue;
    for (var i = 0; i < 50; ++i)
    {
      var before = GC.GetAllocatedBytesForCurrentThread();
      Session.Reset();
      least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
    }
    Assert.That(least, Is.Zero);
  }

  [Test]
  public void DisposingASessionEndsActiveReaders([Values] bool explicitTransaction)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY); INSERT INTO t VALUES(1),(2)");
    using var s = Database.OpenSession();
    if (explicitTransaction)
      s.Execute("BEGIN; INSERT INTO t VALUES(3)");
    using var first = s.Prepare("SELECT id FROM t");
    using var second = s.Prepare("SELECT id FROM t ORDER BY id DESC");
    Assert.That(first.Step() && second.Step(), Is.True);
    s.Dispose();
    Assert.That(s.PinsSnapshot, Is.False);
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("2"));
    Assert.Throws<ObjectDisposedException>(() => first.Step());
    Assert.ThrowsAsync<ObjectDisposedException>(async () => await second.StepAsync());
  }

  [TestCase("scalar")]
  [TestCase("prepared")]
  [TestCase("async")]
  public void DisposedSessionCannotCommitAWritingStatement(string path)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY)");
    using var s = Database.OpenSession();
    const string sql = "INSERT INTO t VALUES(1) RETURNING id";
    using var insert = s.Prepare(sql);
    s.BeginTransaction();
    s.Dispose();
    if (path == "scalar")
      Assert.Throws<ObjectDisposedException>(() => s.ExecuteScalar(sql));
    else if (path == "async")
      Assert.ThrowsAsync<ObjectDisposedException>(async () => await insert.ExecuteAsync());
    else
      Assert.Throws<ObjectDisposedException>(() => insert.Execute());
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("0"));
  }

  [Test]
  public void FailsOnADisposedSession()
  {
    var s = Database.OpenSession();
    s.Dispose();
    Assert.That(() => s.Reset(), Throws.TypeOf<ObjectDisposedException>());
    Assert.Throws<ObjectDisposedException>(s.BeginTransaction);
  }
}
