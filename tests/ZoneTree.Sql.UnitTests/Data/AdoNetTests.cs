using System.Data;
using Dapper;

namespace ZoneTree.Sql.UnitTests.Data;

public sealed class AdoNetTests
{
  sealed class User
  {
    public long Id { get; set; }
    public string Name { get; set; }
    public double Score { get; set; }
    public bool Active { get; set; }
  }

  static ZoneTreeSqlConnection Memory()
  {
    var c = new ZoneTreeSqlConnection("Data Source=:memory:");
    c.Open();
    return c;
  }

  [TestCase("pragma_foreign_key_check")]
  [TestCase("pragma_foreign_key_check()")]
  [TestCase("pragma_foreign_key_check('child')")]
  public void ForeignKeyCheckHasStableMetadataAndScalarCounts(string source)
  {
    using var c = Memory();
    c.NativeSession.Execute("CREATE TABLE parent(id INTEGER PRIMARY KEY); CREATE TABLE child(pid INTEGER REFERENCES parent(id))");
    using var cmd = c.CreateCommand();
    cmd.CommandText = $"SELECT * FROM {source}";
    using (var reader = cmd.ExecuteReader())
    {
      Assert.That(Enumerable.Range(0, reader.FieldCount).Select(reader.GetName),
          Is.EqualTo(new[] { "table", "rowid", "parent", "fkid" }));
      Assert.That(Enumerable.Range(0, reader.FieldCount).Select(reader.GetFieldType),
          Is.EqualTo(new[] { typeof(string), typeof(long), typeof(string), typeof(long) }));
      Assert.That(reader.Read(), Is.False);
    }
    cmd.CommandText = $"SELECT count(*) FROM {source}";
    Assert.That(cmd.ExecuteScalar(), Is.EqualTo(0L));
    c.NativeSession.Execute("PRAGMA foreign_keys=OFF; INSERT INTO child VALUES(42)");
    Assert.That(cmd.ExecuteScalar(), Is.EqualTo(1L));
  }

  // After a rollback the reader may stop or go on, but it never returns a row that only the
  // rolled-back work wrote, as with Microsoft.Data.Sqlite.
  [Test]
  public void ReaderReturnsNoRowOfARolledBackTransaction()
  {
    using var c = Memory();
    c.NativeSession.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY); INSERT INTO t VALUES(1),(2),(3)");
    var tx = c.BeginTransaction();
    using var insert = c.CreateCommand();
    insert.Transaction = tx;
    insert.CommandText = "INSERT INTO t VALUES(4)";
    insert.ExecuteNonQuery();
    using var cmd = c.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = "SELECT id FROM t ORDER BY id";
    using var reader = cmd.ExecuteReader();
    Assert.That(reader.Read(), Is.True);
    tx.Dispose();
    var rest = new List<long>();
    try
    {
      while (reader.Read())
        rest.Add(reader.GetInt64(0));
    }
    catch (ZoneTreeSqlException)
    {
    }
    Assert.That(rest, Has.No.Member(4L));
  }

  // Before the first Read there is no current row, as in Microsoft.Data.Sqlite.
  [Test]
  public void GetValueBeforeTheFirstReadThrows()
  {
    using var c = Memory();
    using var cmd = c.CreateCommand();
    cmd.CommandText = "SELECT 1 AS a UNION ALL SELECT 2";
    using var reader = cmd.ExecuteReader();
    Assert.Throws<InvalidOperationException>(() => reader.GetValue(0));
    Assert.That(reader.Read(), Is.True);
    Assert.That(reader.GetValue(0), Is.EqualTo(1L));
  }

  // One directory is one database, however its path is spelled.
  [Test]
  public void ConnectionsShareADirectorySpelledWithATrailingSeparator()
  {
    var path = Path.Combine(Path.GetTempPath(), "ztsql-ado-" + Guid.NewGuid().ToString("N"));
    try
    {
      using var a = new ZoneTreeSqlConnection($"Data Source={path}");
      using var b = new ZoneTreeSqlConnection($"Data Source={path}{Path.DirectorySeparatorChar}");
      a.Open();
      a.NativeSession.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY); INSERT INTO t VALUES(1)");
      Assert.That(() => b.Open(), Throws.Nothing);
      Assert.That(b.NativeSession.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(1L));
    }
    finally
    {
      ZoneTreeSqlConnection.ClearAllPools();
      if (Directory.Exists(path))
        Directory.Delete(path, true);
    }
  }

  [Test]
  public async Task SchemaOnlyNeverRunsTheScript([Values] bool useAsync)
  {
    using var c = Memory();
    c.NativeSession.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY); INSERT INTO t VALUES(1)");
    using var cmd = c.CreateCommand();
    cmd.CommandText = "UPDATE t SET id=2; SELECT @name AS label FROM t; DELETE FROM t RETURNING id; INSERT INTO t VALUES(3)";
    cmd.Parameters.AddWithValue("@name", "a");
    using var reader = useAsync
        ? await cmd.ExecuteReaderAsync(CommandBehavior.SchemaOnly)
        : cmd.ExecuteReader(CommandBehavior.SchemaOnly);
    Assert.That(c.NativeSession.ExecuteScalar("SELECT id FROM t"), Is.EqualTo(1));
    Assert.That(reader.GetName(0), Is.EqualTo("label"));
    Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(string)));
    Assert.That(reader.GetSchemaTable().Rows[0]["ColumnName"], Is.EqualTo("label"));
    Assert.That(reader.HasRows, Is.False);
    Assert.That(reader.Read(), Is.False);
    Assert.That(useAsync ? await reader.NextResultAsync() : reader.NextResult(), Is.True);
    Assert.That(reader.GetName(0), Is.EqualTo("id"));
    Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(long)));
    Assert.That(reader.Read(), Is.False);
    Assert.That(reader.RecordsAffected, Is.EqualTo(-1));
    if (useAsync)
      await reader.CloseAsync();
    else
      reader.Close();
    Assert.That(c.NativeSession.ExecuteScalar("SELECT group_concat(id) FROM t"), Is.EqualTo("1"));
    Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(3));
    Assert.That(c.NativeSession.ExecuteScalar("SELECT id FROM t"), Is.EqualTo(3));
  }

  [Test]
  public void SchemaOnlyRejectsDynamicResultsWithoutExecutingThem()
  {
    using var c = Memory();
    using var cmd = c.CreateCommand();
    cmd.CommandText = "SELECT 1; PRAGMA foreign_keys=OFF; BEGIN";
    using (var reader = cmd.ExecuteReader(CommandBehavior.SchemaOnly | CommandBehavior.KeyInfo))
    {
      Assert.Throws<NotSupportedException>(() => reader.NextResult());
      Assert.That(reader.NextResult(), Is.False);
    }
    Assert.That(c.NativeSession.ForeignKeys, Is.True);
    Assert.That(c.NativeSession.InTransaction, Is.False);
  }

  [Test]
  public void SchemaOnlyBatchDoesNotExecuteOnClose()
  {
    using var c = Memory();
    using var batch = c.CreateBatch();
    batch.BatchCommands.Add(new ZoneTreeSqlBatchCommand { CommandText = "SELECT 1 AS n" });
    batch.BatchCommands.Add(new ZoneTreeSqlBatchCommand { CommandText = "BEGIN" });
    using (var reader = batch.ExecuteReader(CommandBehavior.SchemaOnly))
    {
      Assert.That(reader.GetName(0), Is.EqualTo("n"));
      Assert.That(reader.Read(), Is.False);
    }
    Assert.That(c.NativeSession.InTransaction, Is.False);
  }

  [Test]
  public void OverlappingCommandsWithTheSameSqlHaveIndependentBindings()
  {
    using var c = Memory();
    const string sql = "SELECT @value";
    using (var first = c.CreateCommand())
    using (var second = c.CreateCommand())
    {
      first.CommandText = second.CommandText = sql;
      first.Parameters.AddWithValue("@value", 1L);
      second.Parameters.AddWithValue("@value", 2L);
      using var reader = first.ExecuteReader();
      Assert.That(second.ExecuteScalar(), Is.EqualTo(2L));
      Assert.That(reader.Read(), Is.True);
      Assert.That(reader.GetInt64(0), Is.EqualTo(1L));
    }
    Assert.That(c.NativeSession.ExecuteScalar(sql), Is.Null);
    Assert.That(c.NativeSession.ExecuteScalar(sql, 3L), Is.EqualTo(3L));
  }

  [Test]
  public void ASyntaxErrorIsADbExceptionWithItsPosition()
  {
    using var c = Memory();
    using var command = c.CreateCommand();
    command.CommandText = "SELECT 1;\nSELEC 2";
    var e = Assert.Throws<ZoneTree.Sql.Parsing.SqlSyntaxException>(() => command.ExecuteNonQuery());
    Assert.That(e, Is.InstanceOf<System.Data.Common.DbException>());
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Error));
    Assert.That(e.IsTransient, Is.False);
    Assert.That((e.Line, e.Column), Is.EqualTo((2, 1)));
    Assert.That(() => c.Query<long>("SELECT FROM"), Throws.InstanceOf<ZoneTreeSqlException>());
  }

  [Test]
  public void ACommitThatADeferredKeyFailsLeavesTheTransactionToFixOrRollBack()
  {
    using var c = Memory();
    c.Execute("CREATE TABLE parent (id INTEGER PRIMARY KEY)");
    c.Execute("CREATE TABLE child (id INTEGER PRIMARY KEY, p INTEGER REFERENCES parent (id) DEFERRABLE INITIALLY DEFERRED)");

    // Fixed and committed again.
    var tx = c.BeginTransaction();
    c.Execute("INSERT INTO child VALUES (1, 7)", transaction: tx);
    var e = Assert.Throws<ZoneTreeSqlException>(tx.Commit);
    Assert.That(e.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Assert.That(tx.Connection, Is.SameAs(c));
    c.Execute("INSERT INTO parent VALUES (7)", transaction: tx);
    tx.Commit();
    Assert.That(tx.Connection, Is.Null);
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM child"), Is.EqualTo(1));

    // Disposed after the failed commit: rolled back, and the connection takes a new transaction.
    using (var failed = c.BeginTransaction())
    {
      c.Execute("INSERT INTO child VALUES (2, 8)", transaction: failed);
      Assert.Throws<ZoneTreeSqlException>(failed.Commit);
    }
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM child"), Is.EqualTo(1));
    using var next = c.BeginTransaction();
    next.Commit();
  }

  [Test]
  public async Task AFailedStatementEndsTheCommand([Values] bool inTransaction)
  {
    using var c = Memory();
    c.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    var tx = inTransaction ? c.BeginTransaction() : null;
    string Ids() => string.Join(",", c.Query<long>("SELECT id FROM t ORDER BY id", transaction: tx));
    using var command = c.CreateCommand();

    // On the way to the first result set: ExecuteReader fails, and the reader it closes runs nothing more.
    command.CommandText = "INSERT INTO t VALUES (1); INSERT INTO t VALUES (1); INSERT INTO t VALUES (2); SELECT 1";
    Assert.Throws<ZoneTreeSqlException>(() => command.ExecuteReader());
    Assert.That(Ids(), Is.EqualTo("1"));
    Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await command.ExecuteReaderAsync());
    Assert.That(Ids(), Is.EqualTo("1"));

    // On the way to the next result set, then on close.
    command.CommandText = "SELECT 1; INSERT INTO t VALUES (1); INSERT INTO t VALUES (3); SELECT 2";
    using (var reader = command.ExecuteReader())
    {
      Assert.Throws<ZoneTreeSqlException>(() => reader.NextResult());
      Assert.That(reader.NextResult(), Is.False);
    }
    Assert.That(Ids(), Is.EqualTo("1"));
    await using (var reader = await command.ExecuteReaderAsync())
      Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await reader.NextResultAsync());
    Assert.That(Ids(), Is.EqualTo("1"));

    // While reading rows: the statements after it do not run when the reader closes.
    command.CommandText = "SELECT json(CASE WHEN value < 5000 THEN '1' ELSE 'x' END) FROM generate_series(1, 10000); INSERT INTO t VALUES (4)";
    using (var reader = command.ExecuteReader())
    {
      Assert.That(reader.Read(), Is.True);
      Assert.Throws<ZoneTreeSqlException>(() =>
      {
        while (reader.Read())
        {
        }
      });
    }
    Assert.That(Ids(), Is.EqualTo("1"));

    // A statement that the reader runs when it closes fails the close: the statements after it do not run.
    command.CommandText = "SELECT 1; INSERT INTO t VALUES (1); INSERT INTO t VALUES (5)";
    Assert.Throws<ZoneTreeSqlException>(command.ExecuteReader().Dispose);
    Assert.That(Ids(), Is.EqualTo("1"));
    var closing = await command.ExecuteReaderAsync();
    Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await closing.DisposeAsync());
    Assert.That(Ids(), Is.EqualTo("1"));

    // The statements before the failed one stand.
    command.CommandText = "INSERT INTO t VALUES (6); INSERT INTO t VALUES (6); INSERT INTO t VALUES (7); SELECT 1";
    Assert.Throws<ZoneTreeSqlException>(() => command.ExecuteReader());
    Assert.That(Ids(), Is.EqualTo("1,6"));
    if (tx != null)
    {
      Assert.That(c.Query<long>("SELECT count(*) FROM t"), Is.EqualTo(new[] { 2L }));
      tx.Commit();
      tx = null; // Read the committed rows outside the completed transaction.
    }
    Assert.That(Ids(), Is.EqualTo("1,6"));
  }

  [Test]
  public async Task AReaderWhoseCloseFailsIsClosed([Values] bool async)
  {
    using var c = Memory();
    c.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    c.Execute("INSERT INTO t VALUES (1)");
    using var command = c.CreateCommand();
    // The INSERT that the reader runs when it closes fails: the close reports it, and is done.
    command.CommandText = "SELECT 1; INSERT INTO t VALUES (1)";
    var reader = async
        ? await command.ExecuteReaderAsync(CommandBehavior.CloseConnection)
        : command.ExecuteReader(CommandBehavior.CloseConnection);
    Assert.That(reader.Read(), Is.True);
    if (async)
      Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await reader.CloseAsync());
    else
      Assert.Throws<ZoneTreeSqlException>(reader.Close);
    Assert.That(reader.IsClosed, Is.True);
    Assert.That(command.ActiveReader, Is.Null);
    Assert.That(c.State, Is.EqualTo(ConnectionState.Closed));
    reader.Dispose();
  }

  [Test]
  public async Task AReadAfterAFailedNextResultReadsNothing([Values] bool async)
  {
    using var c = Memory();
    c.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    c.Execute("INSERT INTO t VALUES (1)");
    using var command = c.CreateCommand();
    command.CommandText = "SELECT 7; INSERT INTO t VALUES (1) RETURNING id; SELECT 8";
    using var reader = command.ExecuteReader();
    // The first result set is left unread: the next fails on its way.
    if (async)
      Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await reader.NextResultAsync());
    else
      Assert.Throws<ZoneTreeSqlException>(() => reader.NextResult());
    Assert.That(reader.Read(), Is.False);
    Assert.That(await reader.ReadAsync(), Is.False);
    Assert.That((reader.HasRows, reader.FieldCount), Is.EqualTo((false, 0)));
    Assert.That(reader.NextResult(), Is.False);
  }

  [Test]
  public void CommandsAndParameters()
  {
    using var c = Memory();
    using var create = c.CreateCommand();
    create.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT, v REAL)";
    Assert.That(create.ExecuteNonQuery(), Is.EqualTo(-1));

    using var insert = c.CreateCommand();
    insert.CommandText = "INSERT INTO t (name, v) VALUES (@name, $v)";
    insert.Parameters.AddWithValue("@name", "ada");
    insert.Parameters.AddWithValue("v", 1.5);
    Assert.That(insert.ExecuteNonQuery(), Is.EqualTo(1));
    insert.Parameters["@name"].Value = "grace";
    insert.Parameters["v"].Value = 2.5;
    Assert.That(insert.ExecuteNonQuery(), Is.EqualTo(1));

    using var positional = c.CreateCommand();
    positional.CommandText = "SELECT name FROM t WHERE id = ?";
    positional.Parameters.Add(new ZoneTreeSqlParameter { Value = 2L });
    Assert.That(positional.ExecuteScalar(), Is.EqualTo("grace"));

    using var count = new ZoneTreeSqlCommand("SELECT count(*) FROM t", c);
    Assert.That(count.ExecuteScalar(), Is.EqualTo(2L));
  }

  [Test]
  public void ReaderConvertsTimestampTextToUtcWithoutWrappingOutOfRangeValues()
  {
    using var c = Memory();
    using var cmd = c.CreateCommand();
    cmd.CommandText = """
        SELECT '0001-01-01 00:01:00+02:00', '0001-01-01T02:00:00.0000001+02:00',
               '12/31/2024 23:30:00 -02:00'
        """;
    using var reader = cmd.ExecuteReader();
    Assert.That(reader.Read(), Is.True);
    Assert.Throws<FormatException>(() => reader.GetDateTime(0));
    Assert.That(reader.GetFieldValue<DateTimeOffset>(1), Is.EqualTo(DateTimeOffset.MinValue.AddTicks(1)));
    Assert.That(reader.GetDateTime(2), Is.EqualTo(new DateTime(2025, 1, 1, 1, 30, 0)));
  }

  [Test]
  public void ReaderWithTypesAndResultSets()
  {
    using var c = Memory();
    using var cmd = c.CreateCommand();
    cmd.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL, v REAL, d DATE, g UUID, b BLOB, f BOOLEAN);" +
        "INSERT INTO t VALUES (1, 'a', 0.5, '2026-11-30', '0f8fad5b-d9cb-469f-a165-70867728950e', X'0102', TRUE);" +
        "SELECT id, name, v, d, g, b, f FROM t; SELECT 42 AS answer";
    using var r = cmd.ExecuteReader();
    Assert.That(r.HasRows, Is.True);
    Assert.That(r.FieldCount, Is.EqualTo(7));
    Assert.That(r.Read(), Is.True);
    Assert.That(r.GetInt64(0), Is.EqualTo(1));
    Assert.That(r.GetString(1), Is.EqualTo("a"));
    Assert.That(r.GetDouble(2), Is.EqualTo(0.5));
    Assert.That(r.GetFieldValue<DateOnly>(3), Is.EqualTo(new DateOnly(2026, 11, 30)));
    Assert.That(r.GetGuid(4), Is.EqualTo(Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e")));
    Assert.That(r.GetFieldValue<byte[]>(5), Is.EqualTo(new byte[] { 1, 2 }));
    Assert.That(r.GetBoolean(6), Is.True);
    Assert.That(r.GetFieldType(0), Is.EqualTo(typeof(long)));
    Assert.That(r.GetName(1), Is.EqualTo("name"));
    Assert.That(r.GetOrdinal("NAME"), Is.EqualTo(1));
    Assert.That(r.Read(), Is.False);
    Assert.That(r.NextResult(), Is.True);
    Assert.That(r.Read(), Is.True);
    Assert.That(r["answer"], Is.EqualTo(42L));
    Assert.That(r.NextResult(), Is.False);
  }

  [Test]
  public void Transactions()
  {
    using var c = Memory();
    c.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    using (var tx = c.BeginTransaction())
    {
      c.Execute("INSERT INTO t VALUES (1, 'a')", transaction: tx);
      tx.Rollback();
    }
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(0));
    using (var tx = c.BeginTransaction())
    {
      c.Execute("INSERT INTO t VALUES (1, 'a')", transaction: tx);
      c.Execute("INSERT INTO t VALUES (2, 'b')", transaction: tx);
      tx.Commit();
    }
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(2));
    using (var tx = c.BeginTransaction())
    {
      c.Execute("INSERT INTO t VALUES (3, 'c')", transaction: tx);
    }
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(2), "disposing rolls back");
  }

  [Test]
  public void Dapper()
  {
    using var c = Memory();
    c.Execute("CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT NOT NULL, score REAL NOT NULL, active BOOLEAN NOT NULL)");
    c.Execute("INSERT INTO users (name, score, active) VALUES (@Name, @Score, @Active)",
        new[] { new User { Name = "ada", Score = 9.5, Active = true }, new User { Name = "linus", Score = 7, Active = false } });
    var users = c.Query<User>("SELECT id, name, score, active FROM users ORDER BY id").ToList();
    Assert.That(users, Has.Count.EqualTo(2));
    Assert.That(users[0].Name, Is.EqualTo("ada"));
    Assert.That(users[1].Score, Is.EqualTo(7));
    Assert.That(users[1].Active, Is.False);
    var one = c.QuerySingle<User>("SELECT * FROM users WHERE id = @id", new { id = 2L });
    Assert.That(one.Name, Is.EqualTo("linus"));
    var names = c.Query<string>("SELECT name FROM users WHERE score > @min", new { min = 8 }).ToList();
    Assert.That(names, Is.EqualTo(new[] { "ada" }));
    Assert.That(c.Execute("UPDATE users SET score = score + 1"), Is.EqualTo(2));
  }

  [Test]
  public void FileDatabaseIsSharedAndPersistent()
  {
    var directory = Path.Combine(TestContext.CurrentContext.WorkDirectory, "ado-" + Guid.NewGuid().ToString("N"));
    try
    {
      var cs = $"Data Source={directory}";
      using (var a = new ZoneTreeSqlConnection(cs))
      using (var b = new ZoneTreeSqlConnection(cs))
      {
        a.Open();
        b.Open();
        a.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
        a.Execute("INSERT INTO t VALUES (1, 'x')");
        Assert.That(b.ExecuteScalar<string>("SELECT v FROM t WHERE id = 1"), Is.EqualTo("x"));
      }
      ZoneTreeSqlConnection.ClearAllPools();
      using (var c = new ZoneTreeSqlConnection(cs))
      {
        c.Open();
        Assert.That(c.ExecuteScalar<string>("SELECT v FROM t"), Is.EqualTo("x"));
        c.Execute("ALTER TABLE t ADD COLUMN w INTEGER DEFAULT 5");
        c.Execute("CREATE INDEX t_w ON t (w)");
      }
      ZoneTreeSqlConnection.ClearAllPools();
      using (var c = new ZoneTreeSqlConnection(cs))
      {
        c.Open();
        Assert.That(c.ExecuteScalar<long>("SELECT w FROM t WHERE w = 5"), Is.EqualTo(5));
        Assert.That(c.ExecuteScalar<string>("PRAGMA integrity_check"), Is.EqualTo("ok"));
      }
      ZoneTreeSqlConnection.ClearAllPools();
    }
    finally
    {
      if (Directory.Exists(directory))
        Directory.Delete(directory, true);
    }
  }
}

public sealed class AdoNetBatchTests
{
  [Test]
  public void BatchAndDataSource()
  {
    var source = ZoneTreeSqlFactory.Instance.CreateDataSource("Data Source=batch-test;Mode=Memory;Cache=Shared");
    using var c = (ZoneTreeSqlConnection)source.OpenConnection();
    using var batch = c.CreateBatch();
    batch.BatchCommands.Add(new ZoneTreeSqlBatchCommand { CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)" });
    var insert = new ZoneTreeSqlBatchCommand { CommandText = "INSERT INTO t (v) VALUES (?), (?)" };
    insert.Parameters.Add(new ZoneTreeSqlParameter { Value = "a" });
    insert.Parameters.Add(new ZoneTreeSqlParameter { Value = "b" });
    batch.BatchCommands.Add(insert);
    var named = new ZoneTreeSqlBatchCommand { CommandText = "INSERT INTO t (v) VALUES (@v)" };
    named.Parameters.AddWithValue("@v", "c");
    batch.BatchCommands.Add(named);
    Assert.That(batch.ExecuteNonQuery(), Is.EqualTo(3));
    Assert.That(insert.RecordsAffected, Is.EqualTo(2));

    using var reads = c.CreateBatch();
    var one = new ZoneTreeSqlBatchCommand { CommandText = "SELECT v FROM t WHERE id = ?" };
    one.Parameters.Add(new ZoneTreeSqlParameter { Value = 1L });
    var two = new ZoneTreeSqlBatchCommand { CommandText = "SELECT v FROM t WHERE id = ?" };
    two.Parameters.Add(new ZoneTreeSqlParameter { Value = 3L });
    reads.BatchCommands.Add(one);
    reads.BatchCommands.Add(two);
    using var reader = reads.ExecuteReader();
    Assert.That(reader.Read(), Is.True);
    Assert.That(reader.GetString(0), Is.EqualTo("a"));
    Assert.That(reader.NextResult(), Is.True);
    Assert.That(reader.Read(), Is.True);
    Assert.That(reader.GetString(0), Is.EqualTo("c"));
    Assert.That(reader.NextResult(), Is.False);
  }
}
