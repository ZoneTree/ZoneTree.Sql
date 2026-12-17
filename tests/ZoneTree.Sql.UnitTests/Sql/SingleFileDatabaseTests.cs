namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>A database in one file: creating, loading, reopening, crashes, sharing, and copies.</summary>
public sealed class SingleFileDatabaseTests
{
  string root;

  [SetUp]
  public void CreateRoot()
  {
    root = Path.Combine(Path.GetTempPath(), "ztsql-single-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
  }

  [TearDown]
  public void DeleteRoot()
  {
    if (Directory.Exists(root))
      Directory.Delete(root, true);
  }

  static ZoneTreeSqlDatabase Open(string path, Action<ZoneTreeSqlOptions> configure = null)
  {
    var options = new ZoneTreeSqlOptions { DataDirectory = path, SingleFile = true };
    configure?.Invoke(options);
    return ZoneTreeSqlDatabase.Open(options);
  }

  static object Scalar(ZoneTreeSqlSession session, string sql) => session.ExecuteScalar(sql);

  [Test]
  public void ADatabaseIsOneFileThatReopens()
  {
    var path = Path.Combine(root, "app.ztdb");
    using (var db = Open(path))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT, n INTEGER)");
      s.Execute("CREATE INDEX t_n ON t (n)");
      s.Execute("INSERT INTO t SELECT value, 'v' || value, value % 100 FROM generate_series(1, 20000)");
      s.Execute("CREATE TABLE u (k TEXT PRIMARY KEY)");
      s.Execute("INSERT INTO u VALUES ('a'), ('b')");
    }
    Assert.That(Directory.GetFileSystemEntries(root), Is.EquivalentTo(new[] { path }), "no LOCK file, no directories");
    for (var round = 0; round < 2; ++round)
    {
      // An existing database file opens as one without the option.
      using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = path });
      using var s = db.OpenSession();
      Assert.That(Scalar(s, "SELECT count(*) FROM t"), Is.EqualTo(20000L));
      Assert.That(Scalar(s, "SELECT count(*) FROM t WHERE n = 7"), Is.EqualTo(200L));
      Assert.That(Scalar(s, "SELECT v FROM t WHERE id = 777"), Is.EqualTo("v777"));
      Assert.That(Scalar(s, "SELECT count(*) FROM u"), Is.EqualTo(2L + round));
      Assert.That(Scalar(s, "PRAGMA integrity_check"), Is.EqualTo("ok"));
      s.Execute("INSERT INTO u VALUES (?)", "r" + round);
    }
  }

  [Test]
  public void ReopenResolvesDuplicateConstraintIndexNamesFromEarlierRenames()
  {
    var path = Path.Combine(root, "legacy.ztdb");
    using (var db = Open(path))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE archive(k INTEGER UNIQUE); CREATE TABLE t(v TEXT UNIQUE)");
      // Earlier renames updated the owning table but left its generated index name unchanged.
      var index = db.Catalog.Tables["archive"].Indexes[0].CopyMembers();
      index.Name = db.Catalog.Tables["t"].Indexes[0].Name;
      using var tx = new Transactions.Transaction(db.Store, readOnly: false, snapshotIsolation: false, recordUndo: false);
      Catalog.CatalogStore.WriteIndex(tx, index);
      Assert.That(tx.TryCommit(false), Is.True);
    }
    using var reopened = Open(path);
    using var session = reopened.OpenSession();
    Assert.That(Scalar(session, "SELECT count(DISTINCT name) FROM sqlite_schema WHERE type='index'"), Is.EqualTo(2L));
    session.Execute("REINDEX; DROP TABLE t; REINDEX sqlite_autoindex_archive_1");
    Assert.That(Scalar(session, "PRAGMA integrity_check"), Is.EqualTo("ok"));
  }

  [Test]
  public void ALargeLoadWithMergesReopensIntact()
  {
    var path = Path.Combine(root, "load.ztdb");
    using (var db = Open(path, o => o.MutableSegmentMaxItemCount = 5_000))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT, n INTEGER)");
      s.Execute("CREATE INDEX t_v ON t (v)");
      // One large transaction ingests into the disk segment; the small ones go through the WAL and merges.
      s.Execute("INSERT INTO t SELECT value, 'v' || value, value % 7 FROM generate_series(1, 120000)");
      for (var i = 0; i < 300; ++i)
        s.Execute("UPDATE t SET n = n + 1 WHERE id = ?", i * 400 + 1);
      s.Execute("DELETE FROM t WHERE id % 10 = 0");
      db.Store.Checkpoint();
    }
    using (var db = Open(path))
    using (var s = db.OpenSession())
    {
      Assert.That(Scalar(s, "SELECT count(*) FROM t"), Is.EqualTo(108000L));
      Assert.That(Scalar(s, "SELECT count(*) FROM t WHERE v = 'v12345'"), Is.EqualTo(1L));
      Assert.That(Scalar(s, "PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
  }

  [Test]
  public void AConnectionStringOpensASingleFileDatabase()
  {
    var path = Path.Combine(root, "conn.ztdb");
    using (var missing = new ZoneTreeSqlConnection($"Data Source={path};Mode=ReadWrite"))
      Assert.That(() => missing.Open(), Throws.TypeOf<ZoneTreeSqlException>());
    // Without pooling, the database closes when its last connection does.
    using (var first = new ZoneTreeSqlConnection($"Data Source={path};Single File=True;Pooling=False"))
    using (var second = new ZoneTreeSqlConnection($"Data Source={path};Single File=True;Pooling=False"))
    {
      first.Open();
      second.Open();
      using (var command = first.CreateCommand())
      {
        command.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT); INSERT INTO t VALUES (1, 'one')";
        command.ExecuteNonQuery();
      }
      // Two connections share the open database: each sees the other's commits.
      using (var command = second.CreateCommand())
      {
        command.CommandText = "INSERT INTO t VALUES (2, 'two')";
        command.ExecuteNonQuery();
      }
      using (var command = first.CreateCommand())
      {
        command.CommandText = "SELECT count(*) FROM t";
        Assert.That(command.ExecuteScalar(), Is.EqualTo(2L));
      }
    }
    Assert.That(File.Exists(path), Is.True);
    using var reopened = new ZoneTreeSqlConnection($"Data Source={path};Mode=ReadWrite;Pooling=False");
    reopened.Open();
    using var query = reopened.CreateCommand();
    query.CommandText = "SELECT group_concat(v) FROM t";
    Assert.That(query.ExecuteScalar(), Is.EqualTo("one,two"));
  }

  [Test]
  public void AnotherProcessCannotOpenIt()
  {
    var path = Path.Combine(root, "held.ztdb");
    using (var db = Open(path))
    using (var s = db.OpenSession())
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    using (var child = TestProcess.Start("hold", path))
    {
      // The message reads the child's errors only when the assertion fails: it would wait for the child to exit.
      Assert.That(child.StandardOutput.ReadLine(), Is.EqualTo("ready"), () => child.StandardError.ReadToEnd());
      var error = Assert.Throws<ZoneTreeSqlException>(() => Open(path).Dispose());
      Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
      child.StandardInput.WriteLine("done");
      child.StandardInput.Flush();
      Assert.That(child.WaitForExit(60_000), Is.True);
      Assert.That(child.ExitCode, Is.Zero);
    }
    using (var db = Open(path))
    using (var s = db.OpenSession())
      Assert.That(Scalar(s, "SELECT count(*) FROM t"), Is.EqualTo(0L));
  }

  [TestCase(SynchronousMode.Normal)]
  [TestCase(SynchronousMode.Full)]
  public void AProcessThatDiesKeepsEveryReturnedCommit(SynchronousMode synchronous)
  {
    var path = Path.Combine(root, "crash.ztdb");
    long returned = 0;
    using (var child = TestProcess.Start("write", path, synchronous.ToString(), "1500"))
    {
      string line;
      while ((line = child.StandardOutput.ReadLine()) != null)
        returned = long.Parse(line, System.Globalization.CultureInfo.InvariantCulture);
      Assert.That(child.WaitForExit(60_000), Is.True);
      Assert.That(child.ExitCode, Is.EqualTo(3), () => child.StandardError.ReadToEnd());
    }
    Assert.That(returned, Is.GreaterThan(0));
    for (var round = 0; round < 2; ++round)
    {
      using var db = Open(path);
      using var s = db.OpenSession();
      // A crash of the process keeps every commit that returned, and maybe the one in flight.
      Assert.That((long)Scalar(s, "SELECT count(*) FROM t WHERE id <= " + returned), Is.EqualTo(returned));
      Assert.That((long)Scalar(s, "SELECT max(id) FROM t"), Is.InRange(returned, returned + 1));
      Assert.That(Scalar(s, "PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
  }

  sealed record FileState(byte[] Bytes, DateTime Written);

  static FileState Snapshot(string path) => new(File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path));

  static void AssertUnchanged(string path, FileState before)
  {
    var now = Snapshot(path);
    Assert.That(now.Bytes, Is.EqualTo(before.Bytes), path);
    Assert.That(now.Written, Is.EqualTo(before.Written), path);
  }

  static ZoneTreeSqlDatabase OpenReadOnly(string path) => Open(path, options => options.ReadOnly = true);

  [Test]
  public void AReadOnlyOpenRefusesEveryWriteAndChangesNothing()
  {
    var path = Path.Combine(root, "readonly.ztdb");
    using (var db = Open(path))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
      s.Execute("CREATE INDEX t_v ON t(v)");
      s.Execute("CREATE VIEW odd AS SELECT id FROM t WHERE id % 2 = 1");
      s.Execute("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 2000)");
    }
    var before = Snapshot(path);
    for (var round = 0; round < 2; ++round)
    {
      // An existing file opens as a single-file database without the option, read-only too.
      using (var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = path, ReadOnly = true }))
      using (var s = db.OpenSession())
      {
        Assert.That(db.IsReadOnly, Is.True);
        foreach (var sql in ReadOnlyTests.Writes)
          ReadOnlyTests.AssertReadOnly(s, sql);
        Assert.That(Assert.Throws<ZoneTreeSqlException>(db.Checkpoint).Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
        Assert.That(Scalar(s, "SELECT count(*) FROM t"), Is.EqualTo(2000L));
        Assert.That(Scalar(s, "SELECT count(*) FROM odd"), Is.EqualTo(1000L));
        Assert.That(Scalar(s, "SELECT v FROM t WHERE v = 'v7'"), Is.EqualTo("v7"));
        Assert.That(Scalar(s, "PRAGMA integrity_check"), Is.EqualTo("ok"));
        // VACUUM INTO writes another database, in the source's layout.
        s.Execute("VACUUM INTO ?", Path.Combine(root, "copy" + round + ".ztdb"));
      }
      AssertUnchanged(path, before);
      using (var copy = Open(Path.Combine(root, "copy" + round + ".ztdb")))
      using (var s = copy.OpenSession())
        Assert.That(Scalar(s, "SELECT count(*) FROM t"), Is.EqualTo(2000L));
    }
    using (var db = Open(path))
    using (var s = db.OpenSession())
    {
      s.Execute("INSERT INTO t (v) VALUES ('x')");
      Assert.That(Scalar(s, "SELECT count(*) FROM t"), Is.EqualTo(2001L));
    }
  }

  [Test]
  public void AReadOnlyOpenOfAMissingFileCreatesNothing()
  {
    var path = Path.Combine(root, "missing", "none.ztdb");
    var e = Assert.Throws<ZoneTreeSqlException>(() => OpenReadOnly(path).Dispose());
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
    Assert.That(Directory.GetFileSystemEntries(root), Is.Empty);
    // A container that holds no database is not one either.
    path = Path.Combine(root, "empty.ztdb");
    ZoneTree.AbstractFileStream.SingleFile.SingleFileStreamProvider.Open(path).Dispose();
    var before = Snapshot(path);
    e = Assert.Throws<ZoneTreeSqlException>(() => OpenReadOnly(path).Dispose());
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
    AssertUnchanged(path, before);
  }

  [Test]
  public void ReadOnlyProcessesShareTheFileAndExcludeAWriter()
  {
    var path = Path.Combine(root, "shared.ztdb");
    using (var db = Open(path))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY)");
      s.Execute("INSERT INTO t VALUES (1), (2)");
    }
    foreach (var mode in new[] { "readonly", "write" })
    {
      using var child = TestProcess.Start("hold", path, mode);
      // The message reads the child's errors only when the assertion fails: it would wait for the child to exit.
      Assert.That(child.StandardOutput.ReadLine(), Is.EqualTo("ready"), () => child.StandardError.ReadToEnd());
      if (mode == "readonly")
      {
        using (var db = OpenReadOnly(path))
        using (var s = db.OpenSession())
          Assert.That(Scalar(s, "SELECT count(*) FROM t"), Is.EqualTo(2L));
      }
      else
      {
        Assert.That(Assert.Throws<ZoneTreeSqlException>(() => OpenReadOnly(path).Dispose()).Code,
            Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
      }
      Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Open(path).Dispose()).Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
      child.StandardInput.WriteLine("done");
      child.StandardInput.Flush();
      Assert.That(child.WaitForExit(60_000), Is.True);
      Assert.That(child.ExitCode, Is.Zero);
    }
  }

  [Test]
  public void AReadOnlyOpenAfterACrashRecoversWithoutWriting()
  {
    var path = Path.Combine(root, "crash.ztdb");
    long returned = 0;
    using (var child = TestProcess.Start("write", path, nameof(SynchronousMode.Normal), "1500"))
    {
      string line;
      while ((line = child.StandardOutput.ReadLine()) != null)
        returned = long.Parse(line, System.Globalization.CultureInfo.InvariantCulture);
      Assert.That(child.WaitForExit(60_000), Is.True);
      Assert.That(child.ExitCode, Is.EqualTo(3), () => child.StandardError.ReadToEnd());
    }
    Assert.That(returned, Is.GreaterThan(0));
    var before = Snapshot(path);
    for (var round = 0; round < 2; ++round)
    {
      using (var db = OpenReadOnly(path))
      using (var s = db.OpenSession())
      {
        Assert.That((long)Scalar(s, "SELECT count(*) FROM t WHERE id <= " + returned), Is.EqualTo(returned));
        Assert.That((long)Scalar(s, "SELECT max(id) FROM t"), Is.InRange(returned, returned + 1));
        Assert.That(Scalar(s, "PRAGMA integrity_check"), Is.EqualTo("ok"));
      }
      AssertUnchanged(path, before);
    }
    using (var db = Open(path))
    using (var s = db.OpenSession())
    {
      Assert.That((long)Scalar(s, "SELECT count(*) FROM t WHERE id <= " + returned), Is.EqualTo(returned));
      Assert.That(Scalar(s, "PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
  }

  [Test]
  public void VacuumIntoKeepsTheLayoutOrTheOneItNames()
  {
    var source = Path.Combine(root, "source.ztdb");
    using (var db = Open(source))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
      s.Execute("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 1000)");
      s.Execute("VACUUM INTO ?", Path.Combine(root, "copy.ztdb"));
      s.Execute("VACUUM INTO ?", "file:" + Path.Combine(root, "copydir") + "?single_file=0");
      Assert.That(() => s.Execute("VACUUM INTO ?", "file:" + Path.Combine(root, "x") + "?bogus=1"), Throws.TypeOf<ZoneTreeSqlException>());
    }
    Assert.That(File.Exists(Path.Combine(root, "copy.ztdb")), Is.True);
    Assert.That(Directory.Exists(Path.Combine(root, "copydir", "data")), Is.True);
    var directorySource = Path.Combine(root, "dirsource");
    using (var db = ZoneTreeSqlDatabase.Open(directorySource))
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
      s.Execute("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 1000)");
      s.Execute("VACUUM INTO ?", "file:" + Path.Combine(root, "fromdir.ztdb") + "?single_file=1");
    }
    Assert.That(File.Exists(Path.Combine(root, "fromdir.ztdb")), Is.True);
    foreach (var copy in new[] { "copy.ztdb", "copydir", "fromdir.ztdb" })
    {
      using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = Path.Combine(root, copy) });
      using var s = db.OpenSession();
      Assert.That(Scalar(s, "SELECT count(*) FROM t"), Is.EqualTo(1000L), copy);
      Assert.That(Scalar(s, "PRAGMA integrity_check"), Is.EqualTo("ok"), copy);
    }
  }
}
