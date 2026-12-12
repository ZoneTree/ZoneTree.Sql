using System.Security.Cryptography;
using ZoneTree.Sql.Storage;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// ZoneTreeSqlDatabase.BackupAsync: a copy at one commit, made while sessions read and write, that opens as a
/// database; in a directory or a single file, from directory, single-file, in-memory and read-only databases.
/// </summary>
public sealed class OnlineBackupTests
{
  string root;

  [SetUp]
  public void CreateRoot()
  {
    root = Path.Combine(Path.GetTempPath(), "ztsql-backup-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
  }

  [TearDown]
  public void DeleteRoot()
  {
    if (Directory.Exists(root))
      Directory.Delete(root, true);
  }

  static string Query(ZoneTreeSqlSession s, string sql, params object[] args)
  {
    var rows = new List<string>();
    using var q = s.Prepare(sql);
    q.BindAll(args);
    while (q.Step())
      rows.Add(string.Join("|", Enumerable.Range(0, q.ColumnCount).Select(c => q.GetValue(c).IsNull ? "NULL" : q.GetValue(c).ToString())));
    return string.Join("\n", rows);
  }

  static long Scalar(ZoneTreeSqlSession s, string sql, params object[] args) => (long)s.ExecuteScalar(sql, args);

  /// <summary>The keys from a storage id up to, but not including, another, at the latest commit.</summary>
  static long Keys(ZoneTreeSqlDatabase db, int from, int to)
  {
    var b = new KeyBuilder();
    b.WriteInt64(from);
    var lower = b.ToKey();
    b = new KeyBuilder();
    b.WriteInt64(to);
    var upper = b.ToKey();
    using var tx = new global::ZoneTree.Sql.Transactions.Transaction(db.Store, readOnly: true, snapshotIsolation: false, recordUndo: false);
    using var it = tx.CreateIterator(false, 0, false);
    it.Seek(in lower);
    long n = 0;
    while (it.Next() && StoreKey.Compare(it.CurrentKey, in upper) < 0)
      ++n;
    return n;
  }

  /// <summary>Only the destination is left beside it: no work directory.</summary>
  void AssertOnlyEntries(params string[] names) =>
      Assert.That(Directory.GetFileSystemEntries(root).Select(Path.GetFileName), Is.EquivalentTo(names));

  [Test]
  public async Task CopiesADatabaseThatOpensAsAny()
  {
    var source = Path.Combine(root, "source");
    var copy = Path.Combine(root, "copy");
    using (var db = ZoneTreeSqlDatabase.Open(source))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY AUTOINCREMENT, v TEXT UNIQUE, n INTEGER)");
      s.Execute("CREATE INDEX t_n ON t (n)");
      s.Execute("CREATE VIEW big AS SELECT v FROM t WHERE n > 5");
      s.Execute("CREATE TABLE log (msg TEXT)");
      s.Execute("CREATE TRIGGER t_log AFTER DELETE ON t BEGIN INSERT INTO log VALUES (old.v); END");
      s.Execute("INSERT INTO t (v, n) SELECT 'v' || value, value % 10 FROM generate_series(1, 30000)");
      db.Checkpoint();
      s.Execute("DELETE FROM t WHERE id > 29990");
      s.Execute("UPDATE t SET n = n + 100 WHERE id <= 10");
      s.Execute("ANALYZE");
      var backup = db.BackupAsync(copy);
      // The copy is the database at the call: a commit after it returns stays out. This pins ZoneTree capturing
      // a generation within CreateGenerationAsync's call (docs/plan.md, ask E11).
      s.Execute("INSERT INTO t (v, n) VALUES ('after', 1)");
      await backup;
      Assert.That(Scalar(s, "SELECT count(*) FROM t"), Is.EqualTo(29991L));
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await db.BackupAsync(copy));
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Error));
      Assert.That(() => db.Backup(source), Throws.TypeOf<ZoneTreeSqlException>(), "its own directory");
    }
    AssertOnlyEntries("source", "copy");
    Assert.That(File.Exists(Path.Combine(copy, "LOCK")), Is.False, "never opened");
    using (var db = ZoneTreeSqlDatabase.Open(copy))
    using (var s = db.OpenSession())
    {
      Assert.That(Query(s, "SELECT count(*), max(id), sum(n) FROM t"), Is.EqualTo("29990|29990|135955"));
      Assert.That(Query(s, "SELECT count(*) FROM big"), Is.EqualTo("12002"));
      Assert.That(Query(s, "SELECT id, n FROM t WHERE v = 'v7'"), Is.EqualTo("7|107"));
      Assert.That(Query(s, "SELECT count(*) FROM log"), Is.EqualTo("10"));
      Assert.That(Query(s, "PRAGMA integrity_check"), Is.EqualTo("ok"));
      Assert.That(db.Statistics(db.Catalog.Tables["t"])?.Rows, Is.EqualTo(29990));
      // AUTOINCREMENT never hands out the deleted rowids again: the system tree's mark came along.
      s.Execute("INSERT INTO t (v, n) VALUES ('new', 1)");
      Assert.That(Scalar(s, "SELECT id FROM t WHERE v = 'new'"), Is.GreaterThan(30000L));
      s.Execute("DELETE FROM t WHERE id = 5");
      Assert.That(Query(s, "SELECT count(*) FROM log WHERE msg = 'v5'"), Is.EqualTo("1"));
    }
  }

  [Test]
  public async Task HoldsAPrefixOfConcurrentCommitsEachWhole()
  {
    var source = Path.Combine(root, "source");
    var copy = Path.Combine(root, "copy");
    long counted = 0;
    long churned = 0;
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = source, MutableSegmentMaxItemCount = 5_000 });
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE bulk (id INTEGER PRIMARY KEY, v TEXT, n INTEGER)");
      s.Execute("CREATE INDEX bulk_n ON bulk (n)");
      s.Execute("INSERT INTO bulk SELECT value, 'v' || value, value % 97 FROM generate_series(1, 60000)");
      s.Execute("CREATE TABLE counter (n INTEGER PRIMARY KEY, at TEXT)");
      s.Execute("CREATE TABLE pairs (k INTEGER, side TEXT, PRIMARY KEY (k, side))");
      s.Execute("CREATE TABLE totals (id INTEGER PRIMARY KEY, n INTEGER)");
      s.Execute("INSERT INTO totals VALUES (1, 0)");
    }
    using var stop = new CancellationTokenSource();
    // Autocommit inserts of a counter: the copy must hold 1..N with no gap.
    var counter = Task.Factory.StartNew(() =>
    {
      using var s = db.OpenSession();
      for (long n = 1; !stop.IsCancellationRequested; ++n)
      {
        s.Execute("INSERT INTO counter VALUES (?, ?)", n, new string('c', (int)(n % 50)));
        Volatile.Write(ref counted, n);
      }
    }, TaskCreationOptions.LongRunning);
    // Durable explicit transactions of three writes, committed by an async method that awaits the sync.
    var pairs = Task.Run(async () =>
    {
      using var s = db.OpenSession();
      s.Execute("PRAGMA synchronous = FULL");
      for (long k = 1; !stop.IsCancellationRequested; ++k)
      {
        s.Execute("BEGIN");
        s.Execute("INSERT INTO pairs VALUES (?, 'a')", k);
        s.Execute("INSERT INTO pairs VALUES (?, 'b')", k);
        s.Execute("UPDATE totals SET n = n + 2 WHERE id = 1");
        await s.CommitAsync();
      }
    });
    // DDL that the capture must not split from the system tree's AUTOINCREMENT marks: create, fill, delete the
    // upper half, drop the previous table, whose purge deletes its mark.
    var churn = Task.Factory.StartNew(() =>
    {
      using var s = db.OpenSession();
      for (var i = 1; !stop.IsCancellationRequested; ++i)
      {
        s.Execute($"CREATE TABLE churn{i} (id INTEGER PRIMARY KEY AUTOINCREMENT, v TEXT)");
        s.Execute($"INSERT INTO churn{i} (v) SELECT 'x' FROM generate_series(1, 100)");
        s.Execute($"DELETE FROM churn{i} WHERE id > 50");
        if (i > 1)
          s.Execute($"DROP TABLE churn{i - 1}");
        Volatile.Write(ref churned, i);
      }
    }, TaskCreationOptions.LongRunning);
    // Bulk updates that move memory segments to disk and merge while the copy runs.
    var updates = Task.Factory.StartNew(() =>
    {
      using var s = db.OpenSession();
      for (var round = 0; !stop.IsCancellationRequested; ++round)
        s.Execute("UPDATE bulk SET n = n + 1 WHERE id % 50 = ?", round % 50);
    }, TaskCreationOptions.LongRunning);
    long before, after;
    try
    {
      // The copy starts once the writers are under way: a slow runner's first churn table can come after 2,000
      // counters.
      while (Volatile.Read(ref counted) < 2_000 || Volatile.Read(ref churned) < 1)
        await Task.Delay(10);
      before = Volatile.Read(ref counted);
      var backup = db.BackupAsync(copy);
      after = Volatile.Read(ref counted);
      await backup;
      while (Volatile.Read(ref counted) < after + 1_000)
        await Task.Delay(10);
    }
    finally
    {
      stop.Cancel();
      await Task.WhenAll(counter, pairs, churn, updates);
    }
    using (var s = db.OpenSession())
      Assert.That(Query(s, "PRAGMA integrity_check"), Is.EqualTo("ok"));
    using (var backup = ZoneTreeSqlDatabase.Open(copy))
    using (var s = backup.OpenSession())
    {
      var (count, min, max) = (Scalar(s, "SELECT count(*) FROM counter"), Scalar(s, "SELECT min(n) FROM counter"), Scalar(s, "SELECT max(n) FROM counter"));
      Assert.That(min, Is.EqualTo(1), "a prefix");
      Assert.That(count, Is.EqualTo(max), "no gap");
      Assert.That(max, Is.GreaterThanOrEqualTo(before), "every commit that returned before the call");
      // One commit may be in flight while the call captures.
      Assert.That(max, Is.LessThanOrEqualTo(after + 1), "no commit that began after the call returned");
      var pairCount = Scalar(s, "SELECT count(*) FROM pairs");
      Assert.That(Scalar(s, "SELECT count(*) FROM (SELECT k FROM pairs GROUP BY k HAVING count(*) <> 2)"), Is.Zero, "whole transactions");
      Assert.That(Scalar(s, "SELECT n FROM totals"), Is.EqualTo(pairCount));
      Assert.That(Scalar(s, "SELECT coalesce(max(k), 0) * 2 FROM pairs"), Is.EqualTo(pairCount), "a prefix");
      Assert.That(Scalar(s, "SELECT count(*) FROM bulk"), Is.EqualTo(60000L));
      var churns = backup.Catalog.Tables.Keys.Where(name => name.StartsWith("churn", StringComparison.Ordinal)).ToList();
      Assert.That(churns, Has.Count.InRange(1, 2));
      foreach (var name in churns)
      {
        var rows = Scalar(s, $"SELECT count(*) FROM {name}");
        Assert.That(rows, Is.AnyOf(0L, 50L, 100L), name);
        if (rows == 0)
          continue;
        s.Execute($"INSERT INTO {name} (v) VALUES ('new')");
        Assert.That(Scalar(s, $"SELECT max(id) FROM {name}"), Is.GreaterThan(100L), name + ": AUTOINCREMENT's mark");
      }
      Assert.That(Query(s, "PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
  }

  [Test]
  public async Task TheSystemTreeIsCapturedWithTheCommit()
  {
    var copy = Path.Combine(root, "copy");
    using (var db = ZoneTreeSqlDatabase.Open(Path.Combine(root, "source")))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE a (id INTEGER PRIMARY KEY AUTOINCREMENT, v TEXT)");
      s.Execute("INSERT INTO a (v) SELECT 'v' || value FROM generate_series(1, 10)");
      s.Execute("DELETE FROM a WHERE id > 5");
      s.Execute("ANALYZE");
      var backup = db.BackupAsync(copy);
      // After the call the purge deletes the dropped table's AUTOINCREMENT mark and statistics from the system
      // tree, while the copy is still being written: the copy has the table, so it must keep both.
      s.Execute("DROP TABLE a");
      db.Purger.Wait();
      await backup;
    }
    using (var db = ZoneTreeSqlDatabase.Open(copy))
    using (var s = db.OpenSession())
    {
      Assert.That(db.Statistics(db.Catalog.Tables["a"])?.Rows, Is.EqualTo(5));
      s.Execute("INSERT INTO a (v) VALUES ('new')");
      Assert.That(Scalar(s, "SELECT max(id) FROM a"), Is.GreaterThan(10L), "the deleted ids stay used");
      Assert.That(Query(s, "PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
  }

  [Test]
  public async Task SingleFileAndDirectoryLayouts()
  {
    var file = Path.Combine(root, "app.ztdb");
    using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = file, SingleFile = true }))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT, n INTEGER)");
      s.Execute("CREATE INDEX t_n ON t (n)");
      s.Execute("INSERT INTO t SELECT value, 'v' || value, value % 7 FROM generate_series(1, 20000)");
      db.Checkpoint();
      s.Execute("UPDATE t SET v = 'changed' WHERE id % 1000 = 0");
      // The source's layout by default: one file.
      await db.BackupAsync(Path.Combine(root, "copy.ztdb"));
      // Or a directory.
      db.Backup(Path.Combine(root, "copy-dir"), singleFile: false);
    }
    Assert.That(File.Exists(Path.Combine(root, "copy.ztdb")), Is.True);
    Assert.That(Directory.Exists(Path.Combine(root, "copy-dir", "data")), Is.True);
    var dir = Path.Combine(root, "dir");
    using (var db = ZoneTreeSqlDatabase.Open(Path.Combine(root, "copy-dir")))
    {
      using var s = db.OpenSession();
      Assert.That(Query(s, "SELECT count(*), count(*) FILTER (WHERE v = 'changed') FROM t"), Is.EqualTo("20000|20"));
      // From a directory to one file.
      await db.BackupAsync(Path.Combine(root, "from-dir.ztdb"), singleFile: true);
    }
    AssertOnlyEntries("app.ztdb", "copy.ztdb", "copy-dir", "from-dir.ztdb");
    foreach (var name in new[] { "copy.ztdb", "from-dir.ztdb" })
    {
      // An existing database file opens as one without the option.
      using var db = ZoneTreeSqlDatabase.Open(Path.Combine(root, name));
      using var s = db.OpenSession();
      Assert.That(Query(s, "SELECT count(*), count(*) FILTER (WHERE v = 'changed') FROM t"), Is.EqualTo("20000|20"), name);
      Assert.That(Query(s, "SELECT count(*) FROM t WHERE n = 3"), Is.EqualTo("2857"), name);
      Assert.That(Query(s, "PRAGMA integrity_check"), Is.EqualTo("ok"), name);
      s.Execute("INSERT INTO t VALUES (20001, 'more', 0)");
    }
    using (var db = ZoneTreeSqlDatabase.Open(Path.Combine(root, "copy.ztdb")))
    using (var s = db.OpenSession())
      Assert.That(Query(s, "SELECT v FROM t WHERE id = 20001"), Is.EqualTo("more"));
    // A single-file copy cannot go into a directory, even an empty one; a directory copy can.
    Directory.CreateDirectory(dir);
    using (var db = ZoneTreeSqlDatabase.Open(Path.Combine(root, "copy.ztdb")))
    {
      Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await db.BackupAsync(dir));
      await db.BackupAsync(dir, singleFile: false);
    }
    using (var db = ZoneTreeSqlDatabase.Open(dir))
    using (var s = db.OpenSession())
      Assert.That(Query(s, "SELECT count(*) FROM t"), Is.EqualTo("20001"));
  }

  [Test]
  public async Task AnInMemoryDatabaseBacksUpToDisk()
  {
    var copy = Path.Combine(root, "copy");
    using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { InMemory = true, MutableSegmentMaxItemCount = 5_000 }))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY AUTOINCREMENT, v TEXT)");
      s.Execute("INSERT INTO t (v) SELECT 'v' || value FROM generate_series(1, 20000)");
      db.Checkpoint();
      s.Execute("DELETE FROM t WHERE id > 19000");
      await db.BackupAsync(copy);
      await db.BackupAsync(Path.Combine(root, "copy.ztdb"), singleFile: true);
    }
    foreach (var path in new[] { copy, Path.Combine(root, "copy.ztdb") })
    {
      using var db = ZoneTreeSqlDatabase.Open(path);
      using var s = db.OpenSession();
      Assert.That(Query(s, "SELECT count(*), max(id) FROM t"), Is.EqualTo("19000|19000"), path);
      Assert.That(Query(s, "PRAGMA integrity_check"), Is.EqualTo("ok"), path);
      s.Execute("INSERT INTO t (v) VALUES ('new')");
      Assert.That(Scalar(s, "SELECT max(id) FROM t"), Is.GreaterThan(20000L), path);
    }
  }

  [TestCase(false)]
  [TestCase(true)]
  public async Task AReadOnlyDatabaseBacksUpAndChangesNoFile(bool singleFile)
  {
    var source = Path.Combine(root, singleFile ? "source.ztdb" : "source");
    using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = source, SingleFile = singleFile }))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
      s.Execute("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 10000)");
      db.Checkpoint();
      s.Execute("INSERT INTO t VALUES (10001, 'in memory')");
    }
    Dictionary<string, (long, DateTime)> Files() =>
        (singleFile ? [source] : Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            .ToDictionary(path => path, path => (new FileInfo(path).Length, File.GetLastWriteTimeUtc(path)));
    using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = source, ReadOnly = true }))
    {
      var files = Files();
      await db.BackupAsync(Path.Combine(root, "copy"));
      Assert.That(Files(), Is.EquivalentTo(files));
    }
    using (var db = ZoneTreeSqlDatabase.Open(Path.Combine(root, "copy")))
    using (var s = db.OpenSession())
    {
      Assert.That(db.Store.SingleFile, Is.EqualTo(singleFile), "the source's layout");
      Assert.That(Query(s, "SELECT count(*), max(v) FROM t WHERE id > 9999"), Is.EqualTo("2|v10000"));
      Assert.That(Query(s, "SELECT v FROM t WHERE id = 10001"), Is.EqualTo("in memory"));
      Assert.That(Query(s, "PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
  }

  [Test]
  public async Task TemporaryObjectsStayOut()
  {
    var copy = Path.Combine(root, "copy");
    using (var db = ZoneTreeSqlDatabase.Open(Path.Combine(root, "source")))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
      s.Execute("INSERT INTO t VALUES (1, 'main')");
      s.Execute("CREATE TEMP TABLE scratch (id INTEGER PRIMARY KEY, v TEXT)");
      s.Execute("CREATE INDEX scratch_v ON scratch (v)");
      s.Execute("INSERT INTO scratch SELECT value, 'temp' || value FROM generate_series(1, 1000)");
      s.Execute("CREATE TEMP VIEW tv AS SELECT * FROM t");
      Assert.That(Keys(db, ZoneTreeSqlDatabase.TemporaryIdStart, int.MaxValue), Is.EqualTo(2000));
      await db.BackupAsync(copy);
    }
    using (var db = ZoneTreeSqlDatabase.Open(copy))
    using (var s = db.OpenSession())
    {
      // The catalog never holds them, and the rows the copied segments held go when the copy first opens.
      Assert.That(Keys(db, ZoneTreeSqlDatabase.TemporaryIdStart, int.MaxValue), Is.Zero);
      Assert.That(Query(s, "SELECT type, name FROM sqlite_schema"), Is.EqualTo("table|t"));
      Assert.That(Query(s, "SELECT count(*) FROM sqlite_temp_schema"), Is.EqualTo("0"));
      Assert.That(() => Query(s, "SELECT * FROM scratch"), Throws.TypeOf<ZoneTreeSqlException>());
      Assert.That(Query(s, "PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
  }

  [Test]
  public async Task ADroppedTableIsPurgedWhenTheCopyOpens()
  {
    var copy = Path.Combine(root, "copy");
    int table;
    using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = Path.Combine(root, "source"), PurgeDroppedStorage = false }))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
      s.Execute("CREATE INDEX t_v ON t (v)");
      s.Execute("CREATE TABLE keep (id INTEGER PRIMARY KEY)");
      s.Execute("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 30000)");
      s.Execute("INSERT INTO keep VALUES (1)");
      table = db.Catalog.Tables["t"].StorageId;
      s.Execute("DROP TABLE t");
      await db.BackupAsync(copy);
    }
    // The copy holds the dropped table's keys, as the files did: it rewrites nothing.
    using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = copy, PurgeDroppedStorage = false }))
      Assert.That(Keys(db, table, table + 1), Is.EqualTo(30000));
    using (var db = ZoneTreeSqlDatabase.Open(copy))
    using (var s = db.OpenSession())
    {
      db.Purger.Wait();
      Assert.That(Keys(db, table, table + 3), Is.Zero, "the table, its index and its out-of-row storage");
      Assert.That(Query(s, "SELECT name FROM sqlite_schema"), Is.EqualTo("keep"));
      Assert.That(Query(s, "SELECT count(*) FROM keep"), Is.EqualTo("1"));
      Assert.That(Query(s, "PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
  }

  [Test]
  public async Task OutOfRowValuesComeWhole()
  {
    var copy = Path.Combine(root, "copy");
    var values = Enumerable.Range(1, 20).Select(i => RandomNumberGenerator.GetBytes(i * 50_000)).ToArray();
    using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = Path.Combine(root, "source"), MutableSegmentMaxItemCount = 1_000 }))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE files (id INTEGER PRIMARY KEY, body BLOB, note TEXT)");
      for (var i = 0; i < values.Length; ++i)
        s.Execute("INSERT INTO files VALUES (?, ?, ?)", i + 1, values[i], new string('n', 10_000 + i));
      db.Checkpoint();
      // Shrunk, moved inline, and grown: their chunks change in the memory segments.
      s.Execute("UPDATE files SET body = substr(body, 1, 70000) WHERE id = 3");
      s.Execute("UPDATE files SET note = 'short' WHERE id = 4");
      values[2] = values[2][..70_000];
      values[4] = RandomNumberGenerator.GetBytes(400_000);
      s.Execute("UPDATE files SET body = ? WHERE id = 5", values[4]);
      await db.BackupAsync(copy);
    }
    using (var db = ZoneTreeSqlDatabase.Open(copy))
    using (var s = db.OpenSession())
    {
      using (var q = s.Prepare("SELECT id, body, length(note) FROM files ORDER BY id"))
      {
        var i = 0;
        while (q.Step())
        {
          Assert.That(q.GetInt64(0), Is.EqualTo(i + 1));
          Assert.That(q.GetBlob(1), Is.EqualTo(values[i]), $"row {i + 1}");
          Assert.That(q.GetInt64(2), Is.EqualTo(i == 3 ? 5 : 10_000 + i));
          ++i;
        }
        Assert.That(i, Is.EqualTo(values.Length));
      }
      Assert.That(Query(s, "PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
  }

  [Test]
  public async Task CancellationLeavesNothing()
  {
    var copy = Path.Combine(root, "copy");
    using var db = ZoneTreeSqlDatabase.Open(Path.Combine(root, "source"));
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
      s.Execute("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 50000)");
      db.Checkpoint();
    }
    // A cancelled backup fails with Interrupt, as the statements' async methods do.
    using (var cancelled = new CancellationTokenSource())
    {
      await cancelled.CancelAsync();
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await db.BackupAsync(copy, cancellationToken: cancelled.Token));
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    }
    AssertOnlyEntries("source");
    // Cancelled while the files are copied, which never finishes within the call: the disk segment is copied
    // on other threads.
    using (var cancel = new CancellationTokenSource())
    {
      var backup = db.BackupAsync(copy, cancellationToken: cancel.Token);
      Assert.That(backup.IsCompleted, Is.False);
      await cancel.CancelAsync();
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await backup);
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    }
    AssertOnlyEntries("source");
    // The database goes on, and the next backup completes.
    using (var s = db.OpenSession())
      s.Execute("INSERT INTO t VALUES (50001, 'after')");
    await db.BackupAsync(copy);
    using var backupDb = ZoneTreeSqlDatabase.Open(copy);
    using var c = backupDb.OpenSession();
    Assert.That(Query(c, "SELECT count(*) FROM t"), Is.EqualTo("50001"));
  }
}
