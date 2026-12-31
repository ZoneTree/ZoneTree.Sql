using System.Data;
using System.Diagnostics;

namespace ZoneTree.Sql.UnitTests.Data;

/// <summary>
/// Passing a database from one owner to the next: a connection waits for the owner to close it, and a pooled
/// database is released by itself. A database opened natively stands for another process: it takes the same lock.
/// </summary>
[TestFixture("directory")]
[TestFixture("single-file")]
public sealed class DatabaseHandoffTests(string storage)
{
  readonly bool singleFile = storage == "single-file";

  string root;

  [SetUp]
  public void CreateRoot()
  {
    root = Path.Combine(Path.GetTempPath(), "ztsql-handoff-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
  }

  [TearDown]
  public void DeleteRoot()
  {
    ZoneTreeSqlConnection.ClearAllPools();
    Directory.Delete(root, true);
  }

  string PathOf(string name) => Path.Combine(root, name);

  ZoneTreeSqlDatabase Own(string name = "a") =>
      ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = PathOf(name), SingleFile = singleFile });

  ZoneTreeSqlConnection Connection(double busyTimeout = 60, string name = "a", bool pooling = true) =>
      new($"Data Source={PathOf(name)};Single File={singleFile};Busy Timeout={busyTimeout.ToString(System.Globalization.CultureInfo.InvariantCulture)};Pooling={pooling}");

  static Task Open(ZoneTreeSqlConnection c, bool useAsync) => useAsync ? c.OpenAsync() : Task.Run(c.Open);

  void AssertFree(string name = "a") => Assert.That(() => Own(name).Dispose(), Throws.Nothing);

  void AssertHeld(string name = "a") =>
      Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Own(name).Dispose()).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Busy));

  [Test]
  public async Task OpenWaitsUntilTheOwnerClosesTheDatabase([Values] bool useAsync)
  {
    var owner = Own();
    using (var s = owner.OpenSession())
      s.Execute("CREATE TABLE t(x INTEGER); INSERT INTO t VALUES(7)");
    using var c = Connection();
    var changes = new List<(ConnectionState, ConnectionState)>();
    c.StateChange += (_, e) => changes.Add((e.OriginalState, e.CurrentState));
    var open = Open(c, useAsync);
    await Task.Delay(150);
    Assert.That(open.IsCompleted, Is.False);
    Assert.That(c.State, Is.EqualTo(ConnectionState.Connecting));
    Assert.Throws<InvalidOperationException>(() => c.Open());
    owner.Dispose();
    await open.WaitAsync(TimeSpan.FromSeconds(30));
    Assert.That(c.NativeSession.ExecuteScalar("SELECT x FROM t"), Is.EqualTo(7L));
    Assert.That(changes, Is.EqualTo(new[] { (ConnectionState.Closed, ConnectionState.Open) }));
  }

  [Test]
  public void OpenFailsAsBusyWhenTheWaitEnds([Values] bool useAsync, [Values(0, 0.2)] double busyTimeout)
  {
    using var c = Connection(busyTimeout);
    using (Own())
    {
      var clock = Stopwatch.StartNew();
      var error = Assert.ThrowsAsync<ZoneTreeSqlException>(() => Open(c, useAsync));
      // The tick count the wait runs by is coarser than the stopwatch.
      Assert.That(clock.Elapsed.TotalSeconds, Is.GreaterThan(busyTimeout - 0.05));
      Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Busy));
      Assert.That(error.IsTransient, Is.True);
      Assert.That(error.Message, Does.StartWith("database is locked"));
      Assert.That(c.State, Is.EqualTo(ConnectionState.Closed));
    }
    c.Open();
    Assert.That(c.State, Is.EqualTo(ConnectionState.Open));
  }

  [Test]
  public async Task AnAbandonedOpenNeverTakesTheDatabase([Values] bool cancel)
  {
    using var c = Connection();
    using var cancellation = new CancellationTokenSource();
    using (Own())
    {
      var open = c.OpenAsync(cancellation.Token);
      await Task.Delay(50);
      Assert.That(open.IsCompleted, Is.False);
      if (cancel)
        cancellation.Cancel();
      else
        c.Close();
      Assert.That(async () => await open.WaitAsync(TimeSpan.FromSeconds(30)),
          cancel ? Throws.InstanceOf<OperationCanceledException>() : Throws.InvalidOperationException);
      Assert.That(c.State, Is.EqualTo(ConnectionState.Closed));
    }
    AssertFree();
    Assert.That(c.OpenAsync(new CancellationToken(true)).IsCanceled, Is.True);
  }

  [Test]
  public void OnlyAHeldDatabaseIsWaitedFor()
  {
    var clock = Stopwatch.StartNew();
    using var missing = new ZoneTreeSqlConnection($"Data Source={PathOf("missing")};Mode=ReadWrite;Busy Timeout=60");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(missing.Open).Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
    using var directory = new ZoneTreeSqlConnection($"Data Source={root};Single File=True;Busy Timeout=60");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(directory.Open).Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
    using var free = Connection();
    Assert.That(free.OpenAsync().IsCompletedSuccessfully, Is.True);
    Assert.That(clock.Elapsed.TotalSeconds, Is.LessThan(30));
  }

  [Test]
  public async Task WaitingForOneDatabaseLeavesTheOthersUsable()
  {
    var owner = Own();
    using var waiting = Connection();
    var open = Open(waiting, useAsync: false);
    using (var other = Connection(name: "b"))
    {
      other.Open();
      Assert.That(other.NativeSession.ExecuteScalar("SELECT 1"), Is.EqualTo(1L));
    }
    Assert.That(open.IsCompleted, Is.False);
    owner.Dispose();
    await open.WaitAsync(TimeSpan.FromSeconds(30));
  }

  [Test]
  public void ClearPoolReleasesOneIdleDatabase()
  {
    using var a = Connection();
    using (var b = Connection(name: "b"))
    {
      a.Open();
      b.Open();
      a.Close();
    }
    AssertHeld();
    Assert.That(ZoneTreeSqlConnection.ClearPool(a), Is.True);
    AssertFree();
    AssertHeld("b");
    Assert.That(ZoneTreeSqlConnection.ClearPool(a), Is.True);
    // A later open pools the database again.
    a.Open();
    a.Close();
    AssertHeld();
  }

  [Test]
  public void ADatabaseClearedInUseClosesWithItsLastConnection([Values] bool all)
  {
    using var a = Connection();
    using var b = Connection();
    a.Open();
    b.Open();
    if (all)
      ZoneTreeSqlConnection.ClearAllPools();
    else
      Assert.That(ZoneTreeSqlConnection.ClearPool(a), Is.False);
    a.NativeSession.Execute("CREATE TABLE t(x INTEGER)");
    a.Close();
    AssertHeld();
    // A connection that opens before the last one closes shares the database without pooling it again.
    a.Open();
    b.Close();
    Assert.That(a.NativeSession.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(0L));
    a.Close();
    AssertFree();
  }

  [Test]
  public void ConcurrentOpensAndClearsShareOneDatabase()
  {
    using (var c = Connection())
    {
      c.Open();
      c.NativeSession.Execute("CREATE TABLE t(x INTEGER)");
    }
    Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, worker =>
    {
      for (var i = 0; i < 25; ++i)
      {
        // With no wait, an open that raced a close of the same path would fail as Busy.
        using var c = Connection(busyTimeout: 0, pooling: worker % 2 == 0);
        c.Open();
        c.NativeSession.ExecuteScalar("SELECT count(*) FROM t");
        if (i % 3 == 0)
          ZoneTreeSqlConnection.ClearPool(c);
      }
    });
    ZoneTreeSqlConnection.ClearAllPools();
    AssertFree();
  }

  [Test]
  public async Task AnotherProcessHandsItsDatabaseOver()
  {
    if (!singleFile)
      Assert.Ignore("The child process holds single-file databases.");
    Own().Dispose();
    using var child = TestProcess.Start("hold", PathOf("a"));
    Assert.That(child.StandardOutput.ReadLine(), Is.EqualTo("ready"), () => child.StandardError.ReadToEnd());
    using var c = Connection();
    var open = c.OpenAsync();
    await Task.Delay(50);
    Assert.That(open.IsCompleted, Is.False);
    child.StandardInput.WriteLine("done");
    child.StandardInput.Flush();
    await open.WaitAsync(TimeSpan.FromSeconds(60));
    Assert.That(c.State, Is.EqualTo(ConnectionState.Open));
  }

  [Test]
  public void ClearPoolOfAnInMemoryDatabaseOnlyReportsItsUse()
  {
    using var c = new ZoneTreeSqlConnection("Data Source=:memory:");
    Assert.That(ZoneTreeSqlConnection.ClearPool(c), Is.True);
    c.Open();
    Assert.That(ZoneTreeSqlConnection.ClearPool(c), Is.False);
    Assert.That(c.NativeSession.ExecuteScalar("SELECT 1"), Is.EqualTo(1L));
    Assert.Throws<ArgumentNullException>(() => ZoneTreeSqlConnection.ClearPool(null));
    Assert.Throws<InvalidOperationException>(() => ZoneTreeSqlConnection.ClearPool(new ZoneTreeSqlConnection()));
  }
}
