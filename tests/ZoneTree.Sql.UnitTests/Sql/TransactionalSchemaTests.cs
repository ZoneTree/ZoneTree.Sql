namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class TransactionalSchemaTests(string storage) : SqlTestBase(storage)
{
  int Storage(string name, bool temp = false) => Session.ConstraintCatalog(temp).FindIndex(name).StorageId;

  [Test]
  public void ReindexUsesNewStorageWithoutChangingTheDefinition()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, s TEXT, n INTEGER UNIQUE);
        INSERT INTO t VALUES(1,'Alpha',10),(2,'Bravo',20);
        CREATE INDEX ix ON t(lower(s)) WHERE n>10;
        CREATE INDEX names ON t(s COLLATE NOCASE) INCLUDE (n);
        """);
    var old = Session.Catalog.FindIndex("ix");
    var names = Storage("names");
    var auto = Session.Catalog.FindTable("t").Indexes.Single(i => i.IsAutoIndex);
    Exec("REINDEX ix");
    Assert.That(Storage("ix"), Is.Not.EqualTo(old.StorageId));
    Assert.That(Session.Catalog.FindIndex("ix").ObjectId, Is.EqualTo(old.ObjectId));
    Assert.That(Storage("names"), Is.EqualTo(names));
    var replaced = Storage("ix");
    Exec("REINDEX NOCASE");
    Assert.That(Storage("names"), Is.Not.EqualTo(names));
    Assert.That(Storage("ix"), Is.EqualTo(replaced));
    Assert.That(Storage(auto.Name), Is.EqualTo(auto.StorageId));
    Exec("REINDEX t");
    Assert.That(Storage("ix"), Is.Not.EqualTo(replaced));
    Assert.That(Storage(auto.Name), Is.Not.EqualTo(auto.StorageId));
    Assert.That(Query("SELECT n FROM t WHERE s COLLATE NOCASE='alpha'"), Is.EqualTo("10"));
    Assert.That(Query("SELECT id FROM t WHERE lower(s)='bravo' AND n>10"), Is.EqualTo("2"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t(n) VALUES(20)"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("REINDEX nonexistent.ix"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("REINDEX missing"));
  }

  [Test]
  public void ReindexRespectsSchemaAndStatementRollback()
  {
    Exec("""
        CREATE TABLE t(k INTEGER); CREATE INDEX ix ON t(k); INSERT INTO t VALUES(1);
        CREATE TEMP TABLE tmp(k INTEGER); CREATE INDEX temp.ix ON tmp(k); INSERT INTO tmp VALUES(2);
        """);
    var main = Storage("ix");
    var temp = Storage("ix", true);
    Exec("REINDEX ix");
    Assert.That(Storage("ix"), Is.EqualTo(main));
    Assert.That(Storage("ix", true), Is.Not.EqualTo(temp));
    temp = Storage("ix", true);
    Exec("REINDEX main.ix");
    Assert.That(Storage("ix"), Is.Not.EqualTo(main));
    Assert.That(Storage("ix", true), Is.EqualTo(temp));
    main = Storage("ix");
    // Finish the earlier drop before starting the explicit transaction.
    Database.Purger.Wait();
    Exec("BEGIN; INSERT INTO t VALUES(3); SAVEPOINT p; REINDEX");
    Assert.That(Storage("ix"), Is.Not.EqualTo(main));
    Assert.That(Storage("ix", true), Is.Not.EqualTo(temp));
    Assert.That(Query("SELECT k FROM t WHERE k=3"), Is.EqualTo("3"));
    Exec("ROLLBACK TO p; COMMIT");
    Assert.That(Storage("ix"), Is.EqualTo(main));
    Assert.That(Storage("ix", true), Is.EqualTo(temp));
    Assert.That(Query("SELECT k FROM tmp WHERE k=2"), Is.EqualTo("2"));
    Exec("REINDEX");
    Assert.That(Storage("ix"), Is.Not.EqualTo(main));
    Assert.That(Storage("ix", true), Is.Not.EqualTo(temp));
    Exec("BEGIN READ ONLY");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("REINDEX ix"));
    Exec("ROLLBACK");
  }

  [Test]
  public void ReindexRechecksPartialMembershipAndRollsBackOnDuplicateKeys()
  {
    void Register(long threshold) => Database.CreateFunction("included", 1, Types.SqlType.Boolean,
        a => Types.SqlValue.Boolean(a[0].Int64 >= threshold));
    Register(2);
    Exec("""
        CREATE TABLE t(k INTEGER, n INTEGER);
        INSERT INTO t VALUES(1,1),(1,2),(2,3);
        CREATE INDEX other ON t(n);
        CREATE UNIQUE INDEX uq ON t(k) WHERE included(n);
        """);
    var old = Storage("uq");
    var other = Storage("other");
    Register(1);
    Exec("BEGIN; CREATE TABLE before_failure(x INTEGER)");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("REINDEX t")).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.Constraint));
    Assert.That(Storage("uq"), Is.EqualTo(old));
    Assert.That(Storage("other"), Is.EqualTo(other));
    Register(3);
    Exec("REINDEX uq; INSERT INTO before_failure VALUES(1); COMMIT");
    Assert.That(Storage("uq"), Is.Not.EqualTo(old));
    Assert.That(Query("SELECT k FROM t WHERE included(n) AND k=1"), Is.Empty);
    Exec("INSERT INTO t VALUES(1,3)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(1,4)"));
  }

  [TestCase("BEGIN")]
  [TestCase("BEGIN ISOLATION LEVEL SNAPSHOT")]
  public void LaterDdlCannotCommitWritesMissingAConcurrentIndex(string begin)
  {
    Exec("CREATE TABLE t(k INTEGER); CREATE TABLE u(v INTEGER); " + begin + "; INSERT INTO t VALUES(42)");
    using var other = Database.OpenSession();
    other.Execute("CREATE UNIQUE INDEX ix ON t(k)");
    Exec("ALTER TABLE u RENAME TO renamed");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("COMMIT")).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Schema));
    Assert.That(Session.InTransaction, Is.False);
    Assert.That(Query("SELECT * FROM t"), Is.Empty);
    Assert.That(Query("SELECT * FROM u"), Is.Empty);
    Exec("INSERT INTO t VALUES(42)");
    Assert.That(Query("SELECT k FROM t WHERE k=42"), Is.EqualTo("42"));
  }

  [Test]
  public void TemporaryDropValidatesTriggerWritesToMainBeforeCommit()
  {
    using var other = Database.OpenSession();
    Database.CreateFunction("add_index", 1, Types.SqlType.Integer, args =>
    {
      other.Execute("CREATE UNIQUE INDEX ix ON audit(k)");
      return args[0];
    }, deterministic: false);
    Exec("""
        CREATE TABLE audit(k INTEGER);
        CREATE TEMP TABLE p(id INTEGER PRIMARY KEY);
        CREATE TEMP TABLE c(pid INTEGER REFERENCES p ON DELETE CASCADE);
        INSERT INTO p VALUES(1); INSERT INTO c VALUES(1);
        CREATE TEMP TRIGGER log AFTER DELETE ON c BEGIN
          INSERT INTO audit VALUES(OLD.pid);
          SELECT add_index(1);
        END;
        """);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec("DROP TABLE temp.p")).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.Schema));
    Assert.That(Query("SELECT * FROM audit"), Is.Empty);
    Assert.That(Query("SELECT * FROM c"), Is.EqualTo("1"));
    Assert.That(Query("SELECT * FROM p"), Is.EqualTo("1"));
    Exec("DROP TRIGGER log; DROP TABLE temp.p");
  }

  [Test]
  public void FailedIndexBuildDoesNotMutateThePreviousStatementSchema()
  {
    Exec("BEGIN; CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(1),(1)");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE UNIQUE INDEX ux ON t(x)"));
    Assert.That(Query("SELECT x FROM t WHERE x=1"), Is.EqualTo("1\n1"));
    Exec("COMMIT");
    Assert.That(Query("SELECT x FROM t WHERE x=1"), Is.EqualTo("1\n1"));
    Assert.That(Query("PRAGMA index_list(t)"), Is.Empty);
  }

  [Test]
  public void RollbackDiscardsSchemaBeforeObjectIdsCanBeReused()
  {
    Exec("SAVEPOINT s; CREATE TABLE u(x INTEGER); ROLLBACK TO s; RELEASE s");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO u VALUES(999)"));
    Exec("CREATE TABLE v(y INTEGER)");
    Assert.That(Query("SELECT * FROM v"), Is.Empty);
  }

  [Test]
  public void SavepointRollbackIsolatesRowidsOfDiscardedTables()
  {
    Exec("BEGIN; SAVEPOINT s; CREATE TABLE abandoned(id INTEGER PRIMARY KEY); " +
         "INSERT INTO abandoned VALUES(9223372036854775807); ROLLBACK TO s; " +
         "CREATE TABLE fresh(v TEXT); INSERT INTO fresh VALUES('first'); COMMIT");
    Assert.That(Query("SELECT rowid FROM fresh"), Is.EqualTo("1"));
  }

  [Test]
  public void NestedRollbackRestoresEarlierTableAndTempDefinitions()
  {
    Exec("BEGIN; CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(1); CREATE TEMP TABLE tmp(k INTEGER); " +
         "INSERT INTO tmp VALUES(10); SAVEPOINT s; ALTER TABLE t ADD COLUMN n TEXT; SAVEPOINT nested; " +
         "DROP TABLE tmp; CREATE UNIQUE INDEX ux ON t(x); ROLLBACK TO nested");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("1|NULL"));
    Assert.That(Query("SELECT * FROM tmp"), Is.EqualTo("10"));
    Assert.That(Query("PRAGMA index_list(t)"), Is.Empty);
    Exec("ROLLBACK TO s; CREATE TEMP TABLE other(k INTEGER); ROLLBACK TO s; COMMIT");
    Assert.Throws<ZoneTreeSqlException>(() => Query("SELECT * FROM other"));
    Exec("INSERT INTO t VALUES(2)");
    Assert.That(Query("SELECT * FROM t ORDER BY x"), Is.EqualTo("1\n2"));
  }

  [Test]
  public void FailedOuterReleaseKeepsSavepointForRollback()
  {
    Exec("CREATE TABLE p(k INTEGER PRIMARY KEY); " +
         "CREATE TABLE c(pid INTEGER REFERENCES p(k) DEFERRABLE INITIALLY DEFERRED); " +
         "SAVEPOINT s; INSERT INTO c VALUES(1); SAVEPOINT child");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("RELEASE s"));
    Exec("RELEASE child; ROLLBACK TO s; RELEASE s");
    Assert.That(Query("SELECT * FROM c"), Is.Empty);
  }

  [Test]
  public void AddedColumnDoesNotInheritHiddenRowidIndex()
  {
    Exec("CREATE TABLE t(k TEXT); INSERT INTO t VALUES('a'),('b'); CREATE UNIQUE INDEX ix ON t(rowid); " +
         "ALTER TABLE t ADD COLUMN n INTEGER DEFAULT 42; ALTER TABLE t ADD COLUMN z TEXT");
    Assert.That(Query("SELECT k FROM t WHERE n=42 ORDER BY k"), Is.EqualTo("a\nb"));
    Assert.That(Query("SELECT n FROM t WHERE n=1"), Is.Empty);
    Exec("INSERT INTO t(k) VALUES('c')");
    Assert.That(Query("SELECT k FROM t WHERE rowid=3"), Is.EqualTo("c"));
  }

  [TestCase("k INTEGER AS (a*2) PRIMARY KEY")]
  [TestCase("k INTEGER AS (a*2), PRIMARY KEY(k)")]
  [TestCase("k INTEGER AS (a*2) STORED, PRIMARY KEY(a,k)")]
  public void GeneratedColumnCannotServeAsPrimaryKey(string definition)
  {
    Assert.Throws<ZoneTreeSqlException>(() => Exec($"CREATE TABLE t(a INTEGER, {definition})"));
    Exec("CREATE TABLE t(a INTEGER, k INTEGER AS (a*2) UNIQUE); INSERT INTO t(a) VALUES(10)");
    Assert.That(Query("SELECT k FROM t"), Is.EqualTo("20"));
  }

  [TestCase("DROP TABLE tmp")]
  [TestCase("ALTER TABLE tmp ADD COLUMN x INTEGER")]
  [TestCase("CREATE INDEX ix ON tmp(k)")]
  [TestCase("SAVEPOINT s; CREATE TEMP TABLE other(k INTEGER); INSERT INTO other VALUES(1); ROLLBACK TO s")]
  public void OwnTemporarySchemaChangesAreNotConcurrentWrites(string ddl)
  {
    Exec("CREATE TEMP TABLE tmp(k INTEGER); CREATE TABLE t(k INTEGER); BEGIN; " +
         "INSERT INTO t VALUES(2); INSERT INTO tmp VALUES(3); " + ddl + "; COMMIT");
    Assert.That(Query("SELECT * FROM t"), Is.EqualTo("2"));
  }

  [Test]
  public void DirectKeysMustNameTheirOwnTableAndSchema()
  {
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE TABLE t(x INTEGER, PRIMARY KEY(other.x))"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE TEMP TABLE t(x INTEGER, UNIQUE(main.t.x))"));
    Exec("CREATE TABLE t(x INTEGER, UNIQUE(main.t.x)); CREATE TEMP TABLE t(x INTEGER, UNIQUE(temp.t.x))");
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE INDEX ix ON t(other.rowid)"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("CREATE INDEX main.ix ON t(temp.t.x)"));
    Exec("CREATE INDEX main.ix ON t(main.t.x); CREATE INDEX temp.ix ON t(temp.t.x)");
  }

  [Test]
  public void CreatingAnIndexOnAViewDistinguishesItFromAMissingTable()
  {
    Exec("CREATE TABLE t(x INTEGER); CREATE VIEW v AS SELECT x FROM t");
    Assert.That(() => Exec("CREATE INDEX vx ON v(x)"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("view"));
    Assert.That(() => Exec("CREATE INDEX xx ON missing(x)"), Throws.TypeOf<ZoneTreeSqlException>().With.Message.Contains("missing"));
    Assert.That(Exec("CREATE INDEX vx ON t(x)"), Is.Zero);
  }

  // A migration reads only its own table. Writes to the table stored after it, by another
  // session or by the purge of a dropped table, must not make its COMMIT conflict.
  [Test]
  public void CreateIndexCommitsAfterAWriteToTheNextTable()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, email TEXT);
        CREATE TABLE u(id INTEGER PRIMARY KEY, v TEXT);
        INSERT INTO t VALUES(1,'a@x'),(2,'b@x');
        INSERT INTO u VALUES(1,'old');
        """);
    using var other = Database.OpenSession();
    Exec("BEGIN");
    Exec("CREATE INDEX t_email ON t(email)");
    other.Execute("UPDATE u SET v='new' WHERE id=1");
    Assert.That(() => Exec("COMMIT"), Throws.Nothing);
    Assert.That(Query("SELECT name FROM sqlite_schema WHERE type='index'"), Is.EqualTo("t_email"));
  }

  [Test]
  public void AddColumnToAnEmptyTableCommitsAfterAWriteToTheNextTable()
  {
    Exec("""
        CREATE TABLE e(id INTEGER PRIMARY KEY);
        CREATE TABLE w(id INTEGER PRIMARY KEY, v TEXT);
        INSERT INTO w VALUES(1,'x');
        """);
    using var other = Database.OpenSession();
    Exec("BEGIN");
    Exec("ALTER TABLE e ADD COLUMN flag INTEGER NOT NULL DEFAULT 0");
    other.Execute("UPDATE w SET v='y' WHERE id=1");
    Assert.That(() => Exec("COMMIT"), Throws.Nothing);
    Assert.That(Query("SELECT sql FROM sqlite_schema WHERE name='e'"), Does.Contain("flag"));
  }
}
