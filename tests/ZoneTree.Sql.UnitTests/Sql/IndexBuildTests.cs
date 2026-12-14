namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// CREATE INDEX builds its entries from a sorted gather of the table, serially or in parallel
/// partitions, and inserts check unique keys with an insert if absent.
/// </summary>
public sealed class IndexBuildTests
{
  static ZoneTreeSqlDatabase Open(bool parallel) => ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
  {
    InMemory = true,
    MaxDegreeOfParallelism = parallel ? 4 : 1,
    ForceParallelPartitions = parallel ? 7 : 0,
  });

  static void Fill(ZoneTreeSqlSession s, int rows, Func<int, long> v)
  {
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER, s TEXT, g INTEGER)");
    s.Execute("BEGIN");
    using var insert = s.Prepare("INSERT INTO t VALUES (?1, ?2, ?3, ?4)");
    for (var i = 1; i <= rows; ++i)
    {
      insert.Bind(1, (long)i);
      insert.Bind(2, v(i));
      insert.Bind(3, i % 97 == 0 ? null : (object)("Name" + i));
      insert.Bind(4, (long)(i % 10));
      insert.Execute();
    }
    s.Execute("COMMIT");
  }

  static long Count(ZoneTreeSqlSession s, string sql, params object[] args) => (long)s.ExecuteScalar(sql, args);

  [Test]
  public void BackfillReadsKeyColumnsAndDefaultsFromOlderLayouts()
  {
    using var db = Open(false);
    using var s = db.OpenSession();
    s.Execute("""
        CREATE TABLE t (a INTEGER, b INTEGER, payload TEXT, PRIMARY KEY (a, b));
        INSERT INTO t VALUES (1, 2, 'original'), (2, 1, 'another');
        ALTER TABLE t ADD COLUMN n INTEGER DEFAULT 7;
        INSERT INTO t VALUES (3, 2, 'new', NULL), (4, 1, 'last', 8);
        CREATE INDEX ix ON t (n, b);
        CREATE TABLE u (msg TEXT);
        INSERT INTO u VALUES ('first'), ('second');
        CREATE INDEX irow ON u (rowid);
        """);
    Assert.That(Count(s, "SELECT a FROM t WHERE n = 7 AND b = 2"), Is.EqualTo(1));
    Assert.That(Count(s, "SELECT a FROM t WHERE n IS NULL AND b = 2"), Is.EqualTo(3));
    Assert.That(Count(s, "SELECT a FROM t WHERE n = 8 AND b = 1"), Is.EqualTo(4));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void AUniqueIndexOverDuplicatesInDifferentPartsFailsAndLeavesNothing(bool parallel)
  {
    const int rows = 3000;
    using var db = Open(parallel);
    using var s = db.OpenSession();
    // Row 1 and the last row share a value: they are in the first and the last part of the scan.
    Fill(s, rows, i => i == rows ? 1 : i);
    var e = Assert.Throws<ZoneTreeSqlException>(() => s.Execute("CREATE UNIQUE INDEX t_v ON t (v)"));
    Assert.That(e.Message, Is.EqualTo("UNIQUE constraint failed: t.v"));
    Assert.That(Count(s, "SELECT count(*) FROM sqlite_master WHERE name = 't_v'"), Is.Zero);
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
    s.Execute("UPDATE t SET v = 0 WHERE id = ?1", (long)rows);
    s.Execute("CREATE UNIQUE INDEX t_v ON t (v)");
    Assert.That(s.ExecuteScalar("SELECT id FROM t WHERE v = 1500"), Is.EqualTo(1500L));
    Assert.That(s.ExecuteScalar("SELECT id FROM t WHERE v = 0"), Is.EqualTo((long)rows));
    Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO t VALUES (?1, 7, 'x', 1)", rows + 1L));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void ConsecutiveBuildsUseOnlyTheRowsOfEachIndex()
  {
    using var db = Open(false);
    using var s = db.OpenSession();
    // One row beyond a full write batch, then a short batch, then no entries.
    // The unique index stores row keys in its values except for the NULLs.
    s.Execute("""
        CREATE TABLE t (id INTEGER PRIMARY KEY, label TEXT);
        BEGIN;
        INSERT INTO t SELECT value, CASE WHEN value <= 2 THEN NULL
          ELSE 'long-index-key-' || (16386 - value) END FROM generate_series(1, 16385);
        CREATE UNIQUE INDEX labels ON t (label);
        CREATE INDEX few ON t (label DESC) WHERE id <= 67;
        CREATE INDEX empty_idx ON t (id) WHERE id < 0;
        COMMIT;
        """);
    Assert.That(Count(s, "SELECT id FROM t INDEXED BY labels WHERE label = 'long-index-key-1'"), Is.EqualTo(16385L));
    Assert.That(Count(s, "SELECT count(*) FROM t INDEXED BY labels WHERE label IS NULL"), Is.EqualTo(2L));
    Assert.That(Count(s, "SELECT count(*) FROM t INDEXED BY few WHERE id <= 67"), Is.EqualTo(67L));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void AnIndexLargerThanAWriteBatchIsBuiltAndChecked()
  {
    const int rows = 40_000;
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    // Shuffled values: sorting puts the entries in order across several write batches.
    Fill(s, rows, i => (long)i * 7919 % rows);
    s.Execute("CREATE UNIQUE INDEX t_v ON t (v)");
    s.Execute("CREATE INDEX t_g ON t (g, v DESC)");
    Assert.That(s.ExecuteScalar("SELECT id FROM t WHERE v = 12345"), Is.EqualTo(Enumerable.Range(1, rows).First(i => (long)i * 7919 % rows == 12345) * 1L));
    Assert.That(Count(s, "SELECT count(*) FROM t WHERE g = 3 AND v < 1000"), Is.EqualTo((long)Enumerable.Range(1, rows).Count(i => i % 10 == 3 && (long)i * 7919 % rows < 1000)));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
    s.Execute("DROP INDEX t_v");
    // Rows 1 and 40000 are in the first and the last write batch.
    s.Execute("UPDATE t SET v = (SELECT v FROM t WHERE id = 1) WHERE id = 40000");
    var e = Assert.Throws<ZoneTreeSqlException>(() => s.Execute("CREATE UNIQUE INDEX t_v2 ON t (v)"));
    Assert.That(e.Message, Is.EqualTo("UNIQUE constraint failed: t.v"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void PartialAndExpressionIndexesAreBuiltLikeTheirInserts(bool parallel)
  {
    using var db = Open(parallel);
    using var s = db.OpenSession();
    // v repeats among odd g, and is unique among even g.
    Fill(s, 2000, i => i % 2 == 0 ? i : i % 100);
    s.Execute("CREATE UNIQUE INDEX t_even ON t (v) WHERE g % 2 = 0");
    s.Execute("CREATE INDEX t_lower ON t (lower(s), id)");
    s.Execute("CREATE UNIQUE INDEX t_upper ON t (upper(s))");
    var e = Assert.Throws<ZoneTreeSqlException>(() => s.Execute("CREATE UNIQUE INDEX t_mod ON t (v % 1000)"));
    Assert.That(e.Message, Is.EqualTo("UNIQUE constraint failed: index 't_mod'"));
    e = Assert.Throws<ZoneTreeSqlException>(() => s.Execute("CREATE UNIQUE INDEX t_odd ON t (v) WHERE g % 2 = 1"));
    Assert.That(e.Message, Is.EqualTo("UNIQUE constraint failed: t.v"));
    Assert.That(s.ExecuteScalar("SELECT id FROM t WHERE g % 2 = 0 AND v = 1234"), Is.EqualTo(1234L));
    Assert.That(Count(s, "SELECT count(*) FROM t WHERE lower(s) = 'name77'"), Is.EqualTo(1L));
    Assert.That(Count(s, "SELECT count(*) FROM t WHERE upper(s) IS NULL"), Is.EqualTo(2000L / 97));
    // The unique checks of inserts agree with the built indexes.
    Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO t VALUES (5001, 1234, 'a', 4)"));
    s.Execute("INSERT INTO t VALUES (5002, 1235, 'b', 4)");
    Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO t VALUES (5003, 9999, 'NAME5', 4)"));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void ARolledBackIndexBuildLeavesNothing(bool parallel)
  {
    using var db = Open(parallel);
    using var s = db.OpenSession();
    Fill(s, 3000, i => i);
    s.Execute("BEGIN");
    s.Execute("CREATE UNIQUE INDEX t_v ON t (v)");
    Assert.That(s.ExecuteScalar("SELECT id FROM t WHERE v = 77"), Is.EqualTo(77L));
    s.Execute("ROLLBACK");
    Assert.That(Count(s, "SELECT count(*) FROM sqlite_master WHERE type = 'index'"), Is.Zero);
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));

    // Inside a transaction that wrote rows first: the build reads them, and a failed build
    // undoes only itself.
    s.Execute("BEGIN");
    s.Execute("INSERT INTO t VALUES (4000, 3000, 'x', 1)");
    Assert.Throws<ZoneTreeSqlException>(() => s.Execute("CREATE UNIQUE INDEX t_v ON t (v)"));
    s.Execute("INSERT INTO t VALUES (4001, 4001, 'y', 1)");
    s.Execute("CREATE INDEX t_g ON t (g)");
    s.Execute("COMMIT");
    Assert.That(Count(s, "SELECT count(*) FROM sqlite_master WHERE name = 't_v'"), Is.Zero);
    Assert.That(Count(s, "SELECT count(*) FROM t WHERE g = 1"), Is.EqualTo(302L));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [TestCase(false)]
  [TestCase(true)]
  public void ACommitIntoTheTableDuringAnIndexBuildFailsTheBuild(bool parallel)
  {
    using var db = Open(parallel);
    using var s = db.OpenSession();
    using var other = db.OpenSession();
    Fill(s, 3000, i => i);
    s.Execute("BEGIN");
    s.Execute("CREATE INDEX t_v ON t (v)");
    other.Execute("INSERT INTO t VALUES (9000, 9000, 'z', 1)");
    Assert.Throws<ZoneTreeSqlException>(() => s.Execute("COMMIT"));
    Assert.That(Count(s, "SELECT count(*) FROM sqlite_master WHERE name = 't_v'"), Is.Zero);
    s.Execute("CREATE INDEX t_v ON t (v)");
    Assert.That(s.ExecuteScalar("SELECT id FROM t WHERE v = 9000"), Is.EqualTo(9000L));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [TestCase(1_000)]
  [TestCase(6_000)]
  public void ConflictClausesKeepTheirMeaningWithTwoUniqueIndexes(int rows)
  {
    // 6000 rows write more than a transaction writes directly: the later checks meet the background writes.
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE u (id INTEGER PRIMARY KEY, a TEXT UNIQUE, b INTEGER UNIQUE, c INTEGER)");
    s.Execute("BEGIN");
    using (var insert = s.Prepare("INSERT INTO u VALUES (?1, ?2, ?3, 0)"))
    {
      for (var i = 1; i <= rows; ++i)
      {
        insert.Bind(1, (long)i);
        insert.Bind(2, "a" + i);
        insert.Bind(3, (long)i);
        insert.Execute();
      }
    }
    // A new a with a taken b: IGNORE skips the row and leaves no entry of a.
    Assert.That(s.Execute("INSERT OR IGNORE INTO u VALUES (?1, 'fresh', 5, 1)", rows + 1L), Is.Zero);
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM u WHERE a = 'fresh'"), Is.Zero);
    s.Execute("INSERT INTO u VALUES (?1, 'fresh', ?2, 1)", rows + 2L, rows + 2L);
    // A taken a and a taken b of two rows: REPLACE removes both.
    s.Execute("INSERT OR REPLACE INTO u VALUES (?1, 'a3', 4, 2)", rows + 3L);
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM u WHERE id IN (3, 4)"), Is.Zero);
    Assert.That(s.ExecuteScalar("SELECT id FROM u WHERE b = 4"), Is.EqualTo(rows + 3L));
    // A failed statement leaves the transaction and none of its own writes.
    var e = Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO u VALUES (?1, 'other', 6, 3)", rows + 4L));
    Assert.That(e.Message, Is.EqualTo("UNIQUE constraint failed: u.b"));
    e = Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO u VALUES (7, 'seven', ?1, 3)", rows + 5L));
    Assert.That(e.Message, Is.EqualTo("UNIQUE constraint failed: u.id"));
    // An explicit key that is new: the last check of the row adds it.
    s.Execute("INSERT INTO u (id, c) VALUES (?1, 4)", rows + 10L);
    Assert.That(s.Execute("INSERT OR IGNORE INTO u (id, c) VALUES (?1, 5)", rows + 10L), Is.Zero);
    // An explicit key below the counter is checked: absent, the check adds the row.
    s.Execute("INSERT INTO u (id, c) VALUES (?1, 8)", rows + 8L);
    Assert.Throws<ZoneTreeSqlException>(() => s.Execute("INSERT INTO u (id, c) VALUES (?1, 9)", rows + 8L));
    s.Execute("INSERT INTO u VALUES (?1, 'up', 1, 6) ON CONFLICT (b) DO UPDATE SET c = 60", rows + 11L);
    Assert.That(s.ExecuteScalar("SELECT c FROM u WHERE id = 1"), Is.EqualTo(60L));
    s.Execute("COMMIT");
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM u WHERE a = 'other' OR a = 'seven' OR a = 'up'"), Is.Zero);
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM u"), Is.EqualTo((long)rows - 2 + 4));
    Assert.That(s.ExecuteScalar("SELECT c FROM u WHERE id = ?1", rows + 10L), Is.EqualTo(4L));
    Assert.That(s.ExecuteScalar("SELECT c FROM u WHERE id = ?1", rows + 8L), Is.EqualTo(8L));
    Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void OneOfTwoConcurrentInsertsOfAUniqueValueCommits()
  {
    using var db = ZoneTreeSqlDatabase.OpenInMemory();
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    a.Execute("CREATE TABLE u (id INTEGER PRIMARY KEY, k TEXT UNIQUE)");
    a.Execute("BEGIN");
    b.Execute("BEGIN");
    a.Execute("INSERT INTO u VALUES (1, 'same')");
    b.Execute("INSERT INTO u VALUES (2, 'same')");
    a.Execute("COMMIT");
    Assert.Throws<ZoneTreeSqlException>(() => b.Execute("COMMIT"));
    Assert.That(a.ExecuteScalar("SELECT id FROM u WHERE k = 'same'"), Is.EqualTo(1L));
    Assert.That(a.ExecuteScalar("SELECT count(*) FROM u"), Is.EqualTo(1L));
    Assert.That(a.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }
}
