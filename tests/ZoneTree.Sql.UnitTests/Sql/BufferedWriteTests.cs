namespace ZoneTree.Sql.UnitTests.Sql;

[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class BufferedWriteTests(string storage) : SqlTestBase(storage)
{
  const string Seed = "CREATE TABLE t(id INTEGER PRIMARY KEY, k INTEGER UNIQUE); INSERT INTO t VALUES(1,10),(2,20);";

  [Test]
  public void ReusedPointDeleteMaintainsNullableAndCompositeIndexesAndOverflow()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, k TEXT UNIQUE, n INTEGER, data TEXT);
        CREATE INDEX ix ON t(n DESC,k);
        INSERT INTO t VALUES (1,NULL,4,repeat('a',8192)),(2,NULL,4,'b'),(3,'key',5,'c');
        ALTER TABLE t ADD COLUMN extra INTEGER DEFAULT 6;
        """);
    using var delete = Session.Prepare("DELETE FROM t WHERE id=?");
    long Remove(long id)
    {
      delete.Bind(1, id);
      return delete.Execute();
    }

    Assert.That(Remove(9), Is.Zero);
    Exec("BEGIN; SAVEPOINT keep");
    Assert.That(Remove(1), Is.EqualTo(1));
    Assert.That(Query("SELECT id FROM t INDEXED BY ix WHERE n=4"), Is.EqualTo("2"));
    Exec("ROLLBACK TO keep; RELEASE keep; COMMIT");
    Assert.That(Query("SELECT length(data) FROM t WHERE id=1"), Is.EqualTo("8192"));
    Assert.That(Remove(1), Is.EqualTo(1));
    Assert.That(Remove(1), Is.Zero);
    Assert.That(Remove(3), Is.EqualTo(1));
    Assert.That(Query("SELECT id FROM t WHERE k='key'"), Is.Empty);
    Assert.That(Query("SELECT id FROM t INDEXED BY ix WHERE n=4"), Is.EqualTo("2"));
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void PointDeleteUsesTheStoredCompositeKeySuffix()
  {
    Exec("""
        CREATE TABLE t(k TEXT COLLATE NOCASE, n INTEGER, v TEXT UNIQUE,
          PRIMARY KEY(k,n)) WITHOUT ROWID;
        CREATE INDEX ix ON t(n DESC);
        INSERT INTO t VALUES('A long composite key',-99,'mail'),('B',-99,'other');
        """);
    Assert.That(Exec("DELETE FROM t WHERE k=? AND n=?", "A LONG COMPOSITE KEY", -99), Is.EqualTo(1));
    Assert.That(Query("SELECT k FROM t INDEXED BY ix WHERE n=-99"), Is.EqualTo("B"));
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void IntegerPointUpdatesPreserveOverflowAndMaintainBothIndexOrders()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, k TEXT NOT NULL UNIQUE, v INTEGER, data TEXT);
        CREATE INDEX ix ON t(v);
        CREATE INDEX rev ON t(v DESC);
        INSERT INTO t VALUES (1,'a',5,'first');
        ALTER TABLE t ADD COLUMN extra INTEGER DEFAULT 6;
        INSERT INTO t VALUES (2,'b',10,repeat('z',8192),8),(3,'c',NULL,NULL,9);
        """);
    using var update = Session.Prepare("UPDATE t SET v=?2 WHERE id=?1");
    long Set(long id, long? v)
    {
      update.Bind(1, id);
      if (v == null)
        update.BindNull(2);
      else
        update.Bind(2, v.Value);
      return update.Execute();
    }

    Assert.That(Set(9, 0), Is.Zero);
    Assert.That(Set(1, 7), Is.EqualTo(1));
    Assert.That(Set(3, 0), Is.EqualTo(1));
    Exec("BEGIN; SAVEPOINT keep");
    Assert.That(Set(2, long.MinValue), Is.EqualTo(1));
    Assert.That(Set(2, long.MinValue), Is.EqualTo(1));
    Assert.That(Query("SELECT k FROM t INDEXED BY rev WHERE v=?", long.MinValue), Is.EqualTo("b"));
    Assert.That(Query("SELECT id FROM t INDEXED BY ix WHERE v=10"), Is.Empty);
    Exec("ROLLBACK TO keep; RELEASE keep; COMMIT");
    Assert.That(Query("SELECT k FROM t INDEXED BY ix WHERE v=10"), Is.EqualTo("b"));
    Assert.That(Set(2, long.MaxValue), Is.EqualTo(1));
    Assert.That(Set(3, null), Is.EqualTo(1));
    Assert.That(Query("SELECT k,v,length(data),extra FROM t ORDER BY id"),
        Is.EqualTo($"a|7|5|6\nb|{long.MaxValue}|8192|8\nc|NULL|NULL|9"));
    Assert.That(Query("PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [TestCase("id", 1, 2)]
  [TestCase("k", 10, 20)]
  public void ReusedPointUpdateReadsTheOriginalRowAndMaintainsIndexes(string key, int first, int second)
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, k INTEGER NOT NULL UNIQUE, v INTEGER, note TEXT);
        CREATE INDEX ix ON t(v);
        INSERT INTO t VALUES (1,10,11,repeat('a',8192)),(2,20,21,NULL);
        """);
    using var update = Session.Prepare($"UPDATE t SET k=v, v=k WHERE {key}=? RETURNING id,k,v,length(note)");
    update.Bind(1, first);
    Assert.That(update.Step(), Is.True);
    Assert.That(update.GetInt64(3), Is.EqualTo(8192));
    update.Reset();
    update.Bind(1, 99);
    Assert.That(update.Execute(), Is.Zero);
    update.Bind(1, second);
    Assert.That(update.Step(), Is.True);
    Assert.That(update.GetValue(3).IsNull, Is.True);
    update.Reset();
    Assert.That(Query("SELECT id,k,v,length(note) FROM t WHERE v IN (10,20) ORDER BY v"),
        Is.EqualTo("1|11|10|8192\n2|21|20|NULL"));
  }

  [Test]
  public void MultiKeyUpdateStillBuffersEveryIndexedTarget()
  {
    Exec(Seed);
    Assert.That(Exec("UPDATE t SET k=k+1 WHERE id IN (1,2)"), Is.EqualTo(2));
    Assert.That(Query("SELECT id,k FROM t ORDER BY k"), Is.EqualTo("1|11\n2|21"));
  }

  [Test]
  public void SecondaryIndexesFollowKeysMovingBetweenInlineAndLongStorage()
  {
    Exec("""
        CREATE TABLE t(k TEXT PRIMARY KEY, code INTEGER NOT NULL UNIQUE, v INTEGER);
        CREATE INDEX ix ON t(v);
        INSERT INTO t VALUES ('a',1,10),('b',2,20);
        UPDATE t SET k=repeat('x',100),code=3,v=30 WHERE code=1;
        """);
    Assert.That(Query("SELECT length(k) FROM t WHERE code=3"), Is.EqualTo("100"));
    Assert.That(Query("SELECT code FROM t INDEXED BY ix WHERE v=30"), Is.EqualTo("3"));
    Exec("UPDATE t SET k='c' WHERE code=3");
    Assert.That(Query("SELECT k FROM t WHERE code=3"), Is.EqualTo("c"));
    Assert.That(Query("SELECT code FROM t INDEXED BY ix WHERE v=30"), Is.EqualTo("3"));
  }

  [TestCase(0)]
  [TestCase(8192)]
  public void VolatileSetRunsOnceForEachCurrentTarget(int bytes)
  {
    var seen = new List<long>();
    Database.CreateFunction("observe", 1, Types.SqlType.Integer, args =>
    {
      seen.Add(args[0].Int64);
      return Types.SqlValue.Integer(seen.Count);
    }, deterministic: false);
    Exec($"""
        CREATE TABLE t(id INTEGER PRIMARY KEY, x INTEGER, stamp INTEGER, payload BLOB);
        INSERT INTO t VALUES(1,10,0,zeroblob({bytes})),(2,20,0,zeroblob({bytes})),(3,30,0,zeroblob({bytes}));
        CREATE TRIGGER u AFTER UPDATE OF stamp ON t WHEN NEW.id=1 BEGIN
          UPDATE t SET x=25 WHERE id=2;
          DELETE FROM t WHERE id=3;
        END;
        """);
    Assert.That(Exec("UPDATE t SET stamp=observe(x), x=x+1"), Is.EqualTo(2));
    Assert.That(Query("SELECT id,x,stamp FROM t ORDER BY id"), Is.EqualTo("1|11|1\n2|26|2"));
    Assert.That(seen, Is.EqualTo(new long[] { 10, 25 }));
  }

  [Test]
  public void BufferedUpdateReservesComputedAssignmentBytesBeforeWriting()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, s TEXT); INSERT INTO t VALUES(1,'x'),(2,'y')");
    Session.QueryMemoryLimit = 4096;
    var error = Assert.Throws<ZoneTreeSqlException>(() => Exec("UPDATE t SET id=id+10,s=repeat(s,3000)"));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Assert.That(Query("SELECT id,s FROM t ORDER BY id"), Is.EqualTo("1|x\n2|y"));
    Assert.That(Exec("UPDATE t SET id=id+10,s=repeat(s,3000) WHERE id=1"), Is.EqualTo(1));
  }

  [Test]
  public void BufferedUpdateDoesNotChargeDiscardedJoinColumns()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, n INTEGER);
        CREATE TABLE src(k INTEGER PRIMARY KEY, payload TEXT);
        INSERT INTO t VALUES(1,0);
        INSERT INTO src VALUES(1,repeat('a',8192));
        INSERT INTO src SELECT value,NULL FROM generate_series(2,100);
        ANALYZE;
        """);
    Session.QueryMemoryLimit = 4096;
    Assert.That(Exec("UPDATE t SET n=length(payload) FROM src WHERE id=k"), Is.EqualTo(1));
    Assert.That(Query("SELECT n FROM t"), Is.EqualTo("8192"));
  }

  [Test]
  public void UpdateFromReleasesDistinctKeysBeforeReturning()
  {
    Exec("CREATE TABLE t(k TEXT PRIMARY KEY, n INTEGER); INSERT INTO t VALUES(repeat('k',1500),0)");
    const string update = "UPDATE t SET n=n+v FROM (SELECT 1 AS v UNION ALL SELECT 1)";
    // Deduplication and the buffered target must fit together while reading.
    Session.QueryMemoryLimit = 4096;
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(update)).Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Assert.That(Query("SELECT n FROM t"), Is.EqualTo("0"));
    // Only the buffered target is still needed when producing the result.
    Session.QueryMemoryLimit = 8192;
    Assert.That(Query(update + " RETURNING n,repeat('x',5000)"), Is.EqualTo("1|" + new string('x', 5000)));
  }

  [Test]
  public void RepeatedTriggerStepsReuseTheMemoryBudgetForBufferedRows()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY);
        CREATE TABLE log(n INTEGER PRIMARY KEY);
        INSERT INTO t SELECT value FROM generate_series(1,60);
        CREATE TRIGGER d AFTER DELETE ON t BEGIN
          INSERT INTO log SELECT OLD.id;
          UPDATE log SET n=n+100 WHERE n=OLD.id;
        END;
        """);
    // The parent targets and one trigger step fit. Earlier steps have finished.
    Session.QueryMemoryLimit = 8192;
    Assert.That(Exec("DELETE FROM t WHERE id>0"), Is.EqualTo(60));
    Assert.That(Query("SELECT count(*),min(n),max(n) FROM log"), Is.EqualTo("60|101|160"));
  }

  [Test]
  public void CascadesReleaseOnlyTheirOwnTargetBuffers()
  {
    Exec("""
        CREATE TABLE p(id INTEGER PRIMARY KEY);
        CREATE TABLE c(pid INTEGER PRIMARY KEY REFERENCES p ON DELETE CASCADE, s TEXT);
        INSERT INTO p SELECT value FROM generate_series(1,60);
        INSERT INTO c SELECT id,NULL FROM p;
        UPDATE c SET s=repeat('a',3000) WHERE pid=60;
        """);
    Session.QueryMemoryLimit = 8192;
    // The last child alone fits, but the parent's buffered rows are still live.
    var error = Assert.Throws<ZoneTreeSqlException>(() => Exec("DELETE FROM p WHERE id>0"));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    Assert.That(Query("SELECT count(*) FROM c"), Is.EqualTo("60"));
    Exec("UPDATE c SET s=NULL WHERE pid=60");
    Assert.That(Exec("DELETE FROM p WHERE id>0"), Is.EqualTo(60));
    Assert.That(Query("SELECT count(*) FROM c"), Is.EqualTo("0"));
  }

  [Test]
  public void StreamingReplaceEvaluatesEachAssignmentOnceWithOutOfRowValues()
  {
    var calls = 0;
    Database.CreateFunction("stamp", 0, Types.SqlType.Integer, _ => Types.SqlValue.Integer(++calls), deterministic: false);
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, x INTEGER, payload BLOB);
        INSERT INTO t VALUES(1,10,zeroblob(8192)),(2,20,zeroblob(8192));
        """);
    Assert.That(Query("UPDATE OR REPLACE t SET x=stamp() RETURNING id,x,length(payload)"), Is.EqualTo("1|1|8192\n2|2|8192"));
    Assert.That(calls, Is.EqualTo(2));
  }

  [Test]
  public void TriggerRemovesInvalidInputBeforeItsAssignment()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, x INTEGER);
        INSERT INTO t VALUES(1,-10),(2,-9223372036854775808);
        CREATE TRIGGER u AFTER UPDATE ON t WHEN NEW.id=1 BEGIN DELETE FROM t WHERE id=2; END;
        """);
    Assert.That(Exec("UPDATE t SET x=abs(x)"), Is.EqualTo(1));
    Assert.That(Query("SELECT id,x FROM t"), Is.EqualTo("1|10"));
  }

  [Test]
  public void ReplaceDoesNotResurrectAQueuedRow()
  {
    Exec(Seed);
    Assert.That(Exec("UPDATE OR REPLACE t SET k=k+10"), Is.EqualTo(1));
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo("1|20"));
    Assert.That(Query("SELECT id FROM t WHERE k=20"), Is.EqualTo("1"));
    Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES(3,20)"));
  }

  [Test]
  public void PartialIndexReplacementCannotUpdateRowsInsertedByACascade()
  {
    Exec("""
        CREATE TABLE p(id INTEGER PRIMARY KEY, k INTEGER, active INTEGER);
        CREATE UNIQUE INDEX uk ON p(k) WHERE active=1;
        CREATE TABLE c(pid INTEGER REFERENCES p(id) ON DELETE CASCADE);
        INSERT INTO p SELECT value,value,0 FROM generate_series(1,6000);
        INSERT INTO p VALUES(6001,1,1);
        INSERT INTO c VALUES(6001);
        CREATE TRIGGER refill AFTER DELETE ON c BEGIN INSERT INTO p VALUES(7000,7000,0); END;
        """);
    // Only the partial index predicate changes. Row 1 displaces 6001 and
    // the cascade inserts a new row beyond the first batch of targets.
    Assert.That(Exec("UPDATE OR REPLACE p SET active=1 WHERE active=0"), Is.EqualTo(6_000));
    Assert.That(Query("SELECT id,active FROM p WHERE id>6000"), Is.EqualTo("7000|0"));
    Assert.That(Query("SELECT pid FROM c"), Is.Empty);
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void ReplacingALaterVirtualKeyCannotExtendTheUpdateLimit()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, x INTEGER, k INTEGER AS(abs(x)));
        CREATE UNIQUE INDEX uk ON t(k) WHERE id>0;
        INSERT INTO t SELECT value,value FROM generate_series(1,6001);
        """);
    // Row 1 displaces the last target before the scan reaches it. Row 6001
    // was outside the original LIMIT and must not take its place.
    Assert.That(Exec("UPDATE OR REPLACE t SET x=CASE WHEN id=1 THEN -6000 ELSE -x END ORDER BY id LIMIT 6000"),
        Is.EqualTo(5_999));
    Assert.That(Query("SELECT id,x FROM t WHERE id=1 OR id>=6000 ORDER BY id"), Is.EqualTo("1|-6000\n6001|6001"));
  }

  [TestCase("remap(id)")]
  [TestCase("CASE WHEN id=1 THEN v ELSE id END")]
  public void RecomputedStoredKeyCannotExtendTheUpdateLimit(string key)
  {
    Database.CreateFunction("remap", 1, Types.SqlType.Integer, a => a[0]);
    Exec($"""
        CREATE TABLE t(id INTEGER PRIMARY KEY, x INTEGER, v INTEGER AS(remap(1)),
                       k INTEGER AS({key}) STORED UNIQUE ON CONFLICT REPLACE);
        INSERT INTO t SELECT value,0 FROM generate_series(1,6001);
        """);
    // The stored key is recomputed even though SET leaves its input alone.
    Database.CreateFunction("remap", 1, Types.SqlType.Integer, a => a[0].Int64 == 1 ? Types.SqlValue.Integer(6000) : a[0]);
    Assert.That(Exec("UPDATE t SET x=1 ORDER BY id LIMIT 6000"), Is.EqualTo(5_999));
    Assert.That(Query("SELECT id,x,k FROM t WHERE id=1 OR id>=6000 ORDER BY id"), Is.EqualTo("1|1|6000\n6001|0|6001"));
  }

  [TestCase("DELETE FROM t WHERE id=2", "1|11")]
  [TestCase("UPDATE t SET k=30 WHERE id=2", "1|11\n2|31")]
  public void UpdateRefreshesTargetsChangedByATrigger(string change, string expected)
  {
    Exec(Seed + $"CREATE TRIGGER u AFTER UPDATE ON t WHEN NEW.id=1 BEGIN {change}; END;");
    Exec("UPDATE t SET k=k+1");
    Assert.That(Query("SELECT * FROM t ORDER BY id"), Is.EqualTo(expected));
    Assert.That(Query("SELECT id FROM t WHERE k=30"), Is.Empty);
  }

  [Test]
  public void DeleteRemovesTheCurrentIndexEntry()
  {
    Exec(Seed + "CREATE TRIGGER d AFTER DELETE ON t WHEN OLD.id=1 BEGIN UPDATE t SET k=30 WHERE id=2; END;");
    Exec("DELETE FROM t");
    Assert.That(Query("SELECT id FROM t WHERE k=30"), Is.Empty);
  }

  [Test]
  public void CascadeDeletesEachRowOnce()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY,pid INTEGER REFERENCES t(id) ON DELETE CASCADE);
        INSERT INTO t VALUES(1,NULL),(2,1);
        CREATE TABLE log(x INTEGER);
        CREATE TRIGGER d AFTER DELETE ON t BEGIN INSERT INTO log VALUES(OLD.id); END;
        """);
    Exec("DELETE FROM t");
    Assert.That(Query("SELECT x FROM log ORDER BY rowid"), Is.EqualTo("2\n1"));
  }

  [Test]
  public void BeforeDeleteChangeCannotBypassReferences()
  {
    Exec(Seed + """
        CREATE TABLE c(pid INTEGER REFERENCES t(id) ON DELETE RESTRICT);
        INSERT INTO c VALUES(1);
        CREATE TRIGGER d BEFORE DELETE ON t BEGIN UPDATE t SET k=k+1 WHERE id=OLD.id; END;
        """);
    Assert.Throws<ZoneTreeSqlException>(() => Exec("DELETE FROM t WHERE id=1"));
    Assert.That(Query("PRAGMA foreign_key_check"), Is.Empty);
  }

  [Test]
  public void RefreshingAnUnindexedValuePreservesLaterNullsInTheBatch()
  {
    Exec("""
        CREATE TABLE t(id INTEGER PRIMARY KEY, k INTEGER);
        INSERT INTO t VALUES(1,10),(2,20),(3,NULL),(4,40);
        CREATE TRIGGER u AFTER UPDATE ON t WHEN NEW.id=1
        BEGIN UPDATE t SET k=30 WHERE id=2; END;
        """);
    Exec("UPDATE t SET k=k+1");
    Assert.That(Query("SELECT id,k FROM t ORDER BY id"), Is.EqualTo("1|11\n2|31\n3|NULL\n4|41"));
  }
}
