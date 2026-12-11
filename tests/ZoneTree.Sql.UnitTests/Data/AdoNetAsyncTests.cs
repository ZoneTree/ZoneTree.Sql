using System.Data;
using System.Data.Common;
using Dapper;

namespace ZoneTree.Sql.UnitTests.Data;

/// <summary>
/// ADO.NET's async methods: they await durable commits and the writer gate through the native async
/// methods, give the synchronous methods' results, and return completed tasks when nothing waits.
/// </summary>
public sealed class AdoNetAsyncTests
{
  string directory;

  [SetUp]
  public void CreateDirectory() =>
      directory = Path.Combine(Path.GetTempPath(), "ztsql-adoasync-" + Guid.NewGuid().ToString("N"));

  [TearDown]
  public void DeleteDirectory()
  {
    ZoneTreeSqlConnection.ClearAllPools();
    if (Directory.Exists(directory))
      Directory.Delete(directory, true);
  }

  ZoneTreeSqlConnection OpenDurable()
  {
    var c = new ZoneTreeSqlConnection($"Data Source={directory};Synchronous=Full;Pooling=False");
    c.Open();
    return c;
  }

  static long Count(ZoneTreeSqlConnection c) => c.ExecuteScalar<long>("SELECT count(*) FROM t");

  [Test]
  public async Task AwaitDurableCommitsAndGiveTheSynchronousResults()
  {
    long expected;
    var pending = 0;
    using (var c = OpenDurable())
    using (var other = OpenDurable())
    {
      using var create = c.CreateCommand();
      create.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT NOT NULL UNIQUE)";
      Assert.That(await create.ExecuteNonQueryAsync(), Is.EqualTo(-1));

      // ExecuteNonQueryAsync: each commit is visible to another connection when the task completes.
      using var insert = c.CreateCommand();
      insert.CommandText = "INSERT INTO t (v) VALUES (@v)";
      var v = insert.Parameters.AddWithValue("@v", "");
      for (var i = 1; i <= 20; ++i)
      {
        v.Value = "n" + i;
        var run = insert.ExecuteNonQueryAsync();
        if (!run.IsCompleted)
          ++pending;
        Assert.That(await run, Is.EqualTo(1));
        Assert.That(Count(other), Is.EqualTo(i));
      }
      Assert.That(pending, Is.GreaterThan(0), "a durable commit awaits its sync");

      // ExecuteScalarAsync: a script that writes, then reads its write.
      using var scalar = c.CreateCommand();
      scalar.CommandText = "INSERT INTO t (v) VALUES ('s'); SELECT count(*) FROM t";
      Assert.That(await scalar.ExecuteScalarAsync(), Is.EqualTo(21L));

      // ExecuteReaderAsync, ReadAsync and NextResultAsync: each statement sees the commits before it.
      using var script = c.CreateCommand();
      script.CommandText = """
          INSERT INTO t (v) VALUES ('r1');
          SELECT count(*) FROM t;
          INSERT INTO t (v) VALUES ('r2') RETURNING v;
          SELECT count(*) FROM t;
          INSERT INTO t (v) VALUES ('r3')
          """;
      await using (var reader = await script.ExecuteReaderAsync())
      {
        Assert.That(await reader.ReadAsync(), Is.True);
        Assert.That(reader.GetInt64(0), Is.EqualTo(22));
        Assert.That(await reader.ReadAsync(), Is.False);
        Assert.That(await reader.NextResultAsync(), Is.True);
        Assert.That(await reader.ReadAsync(), Is.True);
        Assert.That(reader.GetString(0), Is.EqualTo("r2"));
        Assert.That(await reader.NextResultAsync(), Is.True);
        Assert.That(await reader.ReadAsync(), Is.True);
        Assert.That(reader.GetInt64(0), Is.EqualTo(23));
        Assert.That(await reader.NextResultAsync(), Is.False);
        Assert.That(reader.RecordsAffected, Is.EqualTo(3));
      }
      Assert.That(Count(other), Is.EqualTo(24));

      // Closing runs the statements the reader did not reach.
      script.CommandText = "SELECT v FROM t WHERE v = 'r1'; INSERT INTO t (v) VALUES ('c1'); INSERT INTO t (v) VALUES ('c2')";
      var closing = await script.ExecuteReaderAsync();
      Assert.That(await closing.ReadAsync(), Is.True);
      await closing.CloseAsync();
      Assert.That(closing.IsClosed, Is.True);
      Assert.That(Count(other), Is.EqualTo(26));

      // CommitAsync.
      await using (var tx = await c.BeginTransactionAsync())
      {
        c.Execute("INSERT INTO t (v) VALUES ('tx')", transaction: tx);
        Assert.That(Count(other), Is.EqualTo(26));
        await tx.CommitAsync();
      }
      Assert.That(Count(other), Is.EqualTo(27));

      // Dapper's async methods.
      Assert.That(await c.ExecuteAsync("INSERT INTO t (v) VALUES (@v)", new { v = "dapper" }), Is.EqualTo(1));
      Assert.That(await c.QuerySingleAsync<long>("SELECT count(*) FROM t"), Is.EqualTo(28));
      Assert.That((await c.QueryAsync<string>("SELECT v FROM t WHERE v LIKE 'r%' ORDER BY v")).ToList(), Is.EqualTo(new[] { "r1", "r2", "r3" }));

      // A batch.
      using var batch = c.CreateBatch();
      batch.BatchCommands.Add(new ZoneTreeSqlBatchCommand { CommandText = "INSERT INTO t (v) VALUES ('b1')" });
      batch.BatchCommands.Add(new ZoneTreeSqlBatchCommand { CommandText = "INSERT INTO t (v) VALUES ('b2'), ('b3')" });
      Assert.That(await batch.ExecuteNonQueryAsync(), Is.EqualTo(3));
      Assert.That(batch.BatchCommands[1].RecordsAffected, Is.EqualTo(2));
      Assert.That(Count(other), Is.EqualTo(31));
      batch.BatchCommands.Clear();
      batch.BatchCommands.Add(new ZoneTreeSqlBatchCommand { CommandText = "SELECT count(*) FROM t" });
      batch.BatchCommands.Add(new ZoneTreeSqlBatchCommand { CommandText = "INSERT INTO t (v) VALUES ('b4')" });
      Assert.That(await batch.ExecuteScalarAsync(), Is.EqualTo(31L));
      batch.BatchCommands.Clear();
      batch.BatchCommands.Add(new ZoneTreeSqlBatchCommand { CommandText = "INSERT INTO t (v) VALUES ('b5')" });
      batch.BatchCommands.Add(new ZoneTreeSqlBatchCommand { CommandText = "SELECT count(*) FROM t" });
      await using (var reader = await batch.ExecuteReaderAsync())
      {
        Assert.That(await reader.ReadAsync(), Is.True);
        Assert.That(reader.GetInt64(0), Is.EqualTo(33));
      }

      // Errors are the synchronous methods' errors.
      v.Value = "n1";
      var sync = Assert.Throws<ZoneTreeSqlException>(() => insert.ExecuteNonQuery());
      var async = Assert.ThrowsAsync<ZoneTreeSqlException>(() => insert.ExecuteNonQueryAsync());
      Assert.That((async.Code, async.Constraint, async.Message), Is.EqualTo((sync.Code, sync.Constraint, sync.Message)));
      expected = Count(other);
    }
    ZoneTreeSqlConnection.ClearAllPools();
    using (var c = OpenDurable())
      Assert.That(Count(c), Is.EqualTo(expected), "every commit is durable");
  }

  [Test]
  public async Task ReturnCompletedTasksWhenNothingWaits()
  {
    using var c = new ZoneTreeSqlConnection("Data Source=:memory:");
    c.Open();
    using var command = c.CreateCommand();
    command.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)";
    Assert.That(command.ExecuteNonQueryAsync().IsCompletedSuccessfully, Is.True);
    command.CommandText = "INSERT INTO t (v) VALUES ('a'), ('b')";
    var nonQuery = command.ExecuteNonQueryAsync();
    Assert.That(nonQuery.IsCompletedSuccessfully, Is.True);
    Assert.That(nonQuery.Result, Is.EqualTo(2));
    command.CommandText = "SELECT count(*) FROM t";
    var scalar = command.ExecuteScalarAsync();
    Assert.That(scalar.IsCompletedSuccessfully, Is.True);
    Assert.That(scalar.Result, Is.EqualTo(2L));

    command.CommandText = "SELECT v FROM t ORDER BY id; INSERT INTO t (v) VALUES ('c'); SELECT count(*) FROM t";
    var open = command.ExecuteReaderAsync();
    Assert.That(open.IsCompletedSuccessfully, Is.True);
    using (var reader = open.Result)
    {
      var read = reader.ReadAsync();
      Assert.That(read.IsCompletedSuccessfully && read.Result, Is.True);
      var next = reader.NextResultAsync();
      Assert.That(next.IsCompletedSuccessfully && next.Result, Is.True);
      Assert.That(await reader.ReadAsync(), Is.True);
      Assert.That(reader.GetInt64(0), Is.EqualTo(3));
      Assert.That(reader.CloseAsync().IsCompletedSuccessfully, Is.True);
    }

    var tx = c.BeginTransaction();
    c.Execute("INSERT INTO t (v) VALUES ('d')", transaction: tx);
    Assert.That(tx.CommitAsync().IsCompletedSuccessfully, Is.True);
    Assert.That(tx.Connection, Is.Null);

    using var batch = c.CreateBatch();
    batch.BatchCommands.Add(new ZoneTreeSqlBatchCommand { CommandText = "INSERT INTO t (v) VALUES ('e')" });
    Assert.That(batch.ExecuteNonQueryAsync().IsCompletedSuccessfully, Is.True);
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(5));
  }

  [Test]
  public void ATokenCancelledBeforeTheCallCancelsTheTask()
  {
    using var c = new ZoneTreeSqlConnection("Data Source=:memory:");
    c.Open();
    c.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    using var command = c.CreateCommand();
    command.CommandText = "INSERT INTO t VALUES (1)";
    Assert.That(() => command.ExecuteNonQueryAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
    Assert.That(() => command.ExecuteScalarAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
    Assert.That(() => command.ExecuteReaderAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(0), "nothing ran");

    command.CommandText = "SELECT 1; SELECT 2";
    using (var reader = command.ExecuteReader())
    {
      Assert.That(() => reader.ReadAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
      Assert.That(() => reader.NextResultAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
    }

    using var tx = c.BeginTransaction();
    c.Execute("INSERT INTO t VALUES (2)", transaction: tx);
    Assert.That(() => tx.CommitAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
    Assert.That(tx.Connection, Is.SameAs(c), "the transaction stays open");
    tx.Commit();
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(1));
  }

  [Test]
  public async Task TheWriterGateIsAwaited()
  {
    var cs = $"Data Source={directory};Synchronous=Full;Write Concurrency=Serialized;Pooling=False";
    using var a = new ZoneTreeSqlConnection(cs);
    using var b = new ZoneTreeSqlConnection(cs + ";Busy Timeout=30");
    a.Open();
    b.Open();
    a.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    var holder = a.BeginTransaction();
    a.Execute("INSERT INTO t VALUES (1)", transaction: holder);
    using var command = b.CreateCommand();
    command.CommandText = "INSERT INTO t VALUES (2)";
    var waiting = command.ExecuteNonQueryAsync();
    Assert.That(waiting.IsCompleted, Is.False, "it waits for the writer gate without blocking");
    await holder.CommitAsync();
    Assert.That(await waiting, Is.EqualTo(1));
    Assert.That(a.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(2));
  }
}
