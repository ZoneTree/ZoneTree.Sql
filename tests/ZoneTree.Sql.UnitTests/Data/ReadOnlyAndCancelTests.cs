using System.Diagnostics;

namespace ZoneTree.Sql.UnitTests.Data;

/// <summary>ADO.NET: Mode=ReadOnly connections, Cancel and cancellation tokens.</summary>
public sealed class ReadOnlyAndCancelTests
{
  string root;

  [SetUp]
  public void SetUp() => root = Path.Combine(Path.GetTempPath(), "ztsql-adoro-" + Guid.NewGuid().ToString("N"));

  [TearDown]
  public void TearDown()
  {
    ZoneTreeSqlConnection.ClearAllPools();
    if (Directory.Exists(root))
      Directory.Delete(root, true);
  }

  ZoneTreeSqlConnection Open(string mode)
  {
    var c = new ZoneTreeSqlConnection($"Data Source={root};Mode={mode}");
    c.Open();
    return c;
  }

  static object Scalar(ZoneTreeSqlConnection c, string sql)
  {
    using var command = c.CreateCommand();
    command.CommandText = sql;
    return command.ExecuteScalar();
  }

  static ZoneTreeSqlException Fails(ZoneTreeSqlConnection c, string sql) =>
      Assert.Throws<ZoneTreeSqlException>(() => Scalar(c, sql));

  [TestCase(false, TestName = "Read-only connection opened after a writing one")]
  [TestCase(true, TestName = "Read-only connection opened before a writing one")]
  public void ReadOnlyConnectionSharesTheDatabaseWithAWritingOne(bool readOnlyFirst)
  {
    using (var create = Open("ReadWriteCreate"))
      Scalar(create, "CREATE TABLE t (x INTEGER)");
    ZoneTreeSqlConnection.ClearAllPools();
    var first = Open(readOnlyFirst ? "ReadOnly" : "ReadWrite");
    var second = Open(readOnlyFirst ? "ReadWrite" : "ReadOnly");
    var (reader, writer) = readOnlyFirst ? (first, second) : (second, first);
    try
    {
      Assert.That(Fails(reader, "INSERT INTO t VALUES (1)").Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
      Assert.That(Fails(reader, "CREATE TABLE u (x INTEGER)").Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
      Scalar(writer, "INSERT INTO t VALUES (1)");
      Assert.That(Scalar(reader, "SELECT count(*) FROM t"), Is.EqualTo(1L));
    }
    finally
    {
      first.Dispose();
      second.Dispose();
    }
  }

  [Test]
  public void ReadOnlyConnectionCreatesNothing()
  {
    var e = Assert.Throws<ZoneTreeSqlException>(() => Open("ReadOnly"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.CantOpen));
    Assert.That(Directory.Exists(root), Is.False);
    Directory.CreateDirectory(root);
    Assert.Throws<ZoneTreeSqlException>(() => Open("ReadOnly"));
    Assert.That(Directory.GetFileSystemEntries(root), Is.Empty);
  }

  const string Endless = "SELECT count(*) FROM generate_series(1, 9223372036854775807)";

  [Test]
  public void CancelInterruptsTheRunningCommand()
  {
    using var c = new ZoneTreeSqlConnection("Data Source=:memory:");
    c.Open();
    using var command = c.CreateCommand();
    command.CommandText = Endless;
    var task = Task.Run(command.ExecuteScalar);
    var watch = Stopwatch.StartNew();
    while (!task.IsCompleted)
    {
      Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)));
      command.Cancel();
      ((IAsyncResult)task).AsyncWaitHandle.WaitOne(20);
    }
    var e = Assert.Throws<AggregateException>(task.Wait).InnerException as ZoneTreeSqlException;
    Assert.That(e?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    command.CommandText = "SELECT 1";
    Assert.That(command.ExecuteScalar(), Is.EqualTo(1L));
  }

  [Test]
  public void CancellationTokensInterruptAsyncCommandsAndBatches()
  {
    using var c = new ZoneTreeSqlConnection("Data Source=:memory:");
    c.Open();
    using var command = c.CreateCommand();
    command.CommandText = Endless;
    using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
    {
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(() => command.ExecuteScalarAsync(cancel.Token));
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    }
    using var batch = new ZoneTreeSqlBatch(c);
    batch.BatchCommands.Add(new ZoneTreeSqlBatchCommand { CommandText = Endless });
    using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
    {
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(() => batch.ExecuteScalarAsync(cancel.Token));
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    }
    // A token cancelled beforehand runs nothing.
    using (var cancelled = new CancellationTokenSource())
    {
      cancelled.Cancel();
      Assert.That(() => batch.ExecuteNonQueryAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
    }
  }

  [Test]
  public void CommandTimeoutStopsWorkThatRunsLonger()
  {
    using var c = new ZoneTreeSqlConnection("Data Source=:memory:");
    c.Open();
    using var command = c.CreateCommand();
    Assert.That(command.CommandTimeout, Is.EqualTo(30));
    Assert.Throws<ArgumentOutOfRangeException>(() => command.CommandTimeout = -1);
    command.CommandText = Endless;
    command.CommandTimeout = 1;
    var watch = Stopwatch.StartNew();
    var e = Assert.Throws<ZoneTreeSqlException>(() => command.ExecuteScalar());
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(e.Message, Does.StartWith("timed out"));
    Assert.That(watch.Elapsed, Is.InRange(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(20)));

    using var batch = new ZoneTreeSqlBatch(c) { Timeout = 1 };
    batch.BatchCommands.Add(new ZoneTreeSqlBatchCommand { CommandText = Endless });
    e = Assert.Throws<ZoneTreeSqlException>(() => batch.ExecuteScalar());
    Assert.That(e.Message, Does.StartWith("timed out"));
  }

  [Test]
  public void CommandTimeoutStaysWithTheCommand()
  {
    using var c = new ZoneTreeSqlConnection("Data Source=:memory:");
    c.Open();
    const string Sql = "SELECT 1";
    using (var command = c.CreateCommand())
    {
      command.CommandText = Sql;
      command.CommandTimeout = 1;
      Assert.That(command.ExecuteScalar(), Is.EqualTo(1L));
    }
    // The statement went back to the session's cache; whoever takes it next has no timeout.
    var session = c.NativeSession;
    var statement = session.RentStatement(Sql, session.Database.Parse(Sql)[0]);
    Assert.That(statement.Timeout, Is.EqualTo(TimeSpan.Zero));
    session.ReturnStatement(statement);
  }
}
