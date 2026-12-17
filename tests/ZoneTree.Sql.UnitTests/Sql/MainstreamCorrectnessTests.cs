namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class MainstreamCorrectnessTests
{
  static ZoneTreeSqlConnection Open()
  {
    var db = new ZoneTreeSqlConnection("Data Source=:memory:");
    db.Open();
    db.NativeSession.Execute("CREATE TABLE jobs(id INTEGER PRIMARY KEY, attempts INTEGER NOT NULL); INSERT INTO jobs VALUES(1,0)");
    return db;
  }

  static long Attempts(ZoneTreeSqlConnection db) =>
      (long)db.NativeSession.ExecuteScalar("SELECT attempts FROM jobs WHERE id=1");

  [Test]
  public async Task ClearedParameterCannotSelectThePreviousRow([Values] bool useAsync)
  {
    using var db = Open();
    using var cmd = db.CreateCommand();
    cmd.CommandText = "UPDATE jobs SET attempts=@n WHERE id=@id";
    cmd.Parameters.AddWithValue("@n", 1L);
    cmd.Parameters.AddWithValue("@id", 1L);
    Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1));

    cmd.Parameters.Clear();
    cmd.Parameters.AddWithValue("@n", 2L);
    var changed = useAsync ? await cmd.ExecuteNonQueryAsync() : cmd.ExecuteNonQuery();
    Assert.That(Attempts(db), Is.EqualTo(1));
    Assert.That(changed, Is.Zero);
  }

  [Test]
  public void UnnamedParametersCannotOverwriteANamedKey([Values] bool namedFirst)
  {
    using var db = Open();
    db.NativeSession.Execute("INSERT INTO jobs VALUES(2,0)");
    using var cmd = db.CreateCommand();
    cmd.CommandText = "UPDATE jobs SET attempts=1 WHERE id=@id AND (? IS NULL OR attempts < ?)";
    if (namedFirst)
      cmd.Parameters.AddWithValue("@id", 1L);
    cmd.Parameters.AddWithValue("", 2L);
    cmd.Parameters.AddWithValue("", 3L);
    if (!namedFirst)
      cmd.Parameters.AddWithValue("@id", 1L);
    Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1));
    Assert.That(Attempts(db), Is.EqualTo(1));
    Assert.That(db.NativeSession.ExecuteScalar("SELECT attempts FROM jobs WHERE id=2"), Is.Zero);
  }

  [Test]
  public void MixingParametersReservesOnlySlotsClaimedByName()
  {
    using var db = Open();
    using var cmd = new ZoneTreeSqlCommand("UPDATE jobs SET attempts=@n WHERE id=@id", db);
    cmd.Parameters.AddWithValue("", 4L);
    cmd.Parameters.AddWithValue("@id", 1L);
    Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1));
    Assert.That(Attempts(db), Is.EqualTo(4));
    cmd.Parameters[0].Value = 1L;
    cmd.Parameters[1].ParameterName = "@n";
    cmd.Parameters[1].Value = 7L;
    Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1));
    Assert.That(Attempts(db), Is.EqualTo(7));
  }

  [Test]
  public void MixedBindingsFollowScriptSlotsAcrossCommandReuse()
  {
    using var db = Open();
    using var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT @id; UPDATE jobs SET attempts=? WHERE id=@id";
    cmd.Parameters.AddWithValue("@id", 1L);
    cmd.Parameters.AddWithValue("", 4L);
    using (var reader = cmd.ExecuteReader())
      Assert.That(reader.Read() && reader.GetInt64(0) == 1, Is.True);
    Assert.That(Attempts(db), Is.EqualTo(4));

    cmd.CommandText = "UPDATE jobs SET attempts=? WHERE id=@id";
    cmd.Parameters[1].Value = 5L;
    Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1));
    Assert.That(Attempts(db), Is.EqualTo(5));

    // A fully positional collection still numbers every slot.
    cmd.Parameters.Clear();
    cmd.Parameters.AddWithValue("", 6L);
    cmd.Parameters.AddWithValue("", 1L);
    Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1));
    Assert.That(Attempts(db), Is.EqualTo(6));
  }

  [TestCase("4", false)]
  [TestCase("?", true)]
  [TestCase("COALESCE(?257,?2)", true)]
  public void NumberedReferencesKeepValuesNamedInEarlierStatements(string value, bool mixed)
  {
    using var db = Open();
    db.NativeSession.Execute("INSERT INTO jobs VALUES(2,0)");
    using var cmd = db.CreateCommand();
    cmd.CommandText = $"SELECT @id; UPDATE jobs SET attempts={value} WHERE id=?1 OR ?1 IS NULL";
    cmd.Parameters.AddWithValue("@id", 1L);
    if (mixed)
      cmd.Parameters.AddWithValue("", 4L);
    Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1));
    Assert.That(Attempts(db), Is.EqualTo(4));
    Assert.That(db.NativeSession.ExecuteScalar("SELECT attempts FROM jobs WHERE id=2"), Is.Zero);
  }

  [TestCase(true)]
  [TestCase(false)]
  public void ExplicitPrefixesIdentifySeparateSlotsThroughoutAScript(bool idFirst)
  {
    using var db = Open();
    db.NativeSession.Execute("INSERT INTO jobs VALUES(2,0)");
    using var cmd = new ZoneTreeSqlCommand(
        "SELECT @id; UPDATE jobs SET attempts=4 WHERE id=:id; SELECT ?1,?2", db);
    if (idFirst)
      cmd.Parameters.AddWithValue("@id", 2L);
    cmd.Parameters.AddWithValue(":id", 1L);
    if (!idFirst)
      cmd.Parameters.AddWithValue("@id", 2L);
    using var reader = cmd.ExecuteReader();
    Assert.That(reader.Read() && reader.GetInt64(0) == 2, Is.True);
    Assert.That(reader.NextResult() && reader.Read(), Is.True);
    Assert.That(Attempts(db), Is.EqualTo(4));
    Assert.That(db.NativeSession.ExecuteScalar("SELECT attempts FROM jobs WHERE id=2"), Is.Zero);
    Assert.That((reader.GetInt64(0), reader.GetInt64(1)), Is.EqualTo((2L, 1L)));
  }

  [Test]
  public void UnmatchedParameterPrefixStillFallsBackToTheBareName()
  {
    using var db = Open();
    using var cmd = new ZoneTreeSqlCommand("SELECT @id; UPDATE jobs SET attempts=?1", db);
    cmd.Parameters.AddWithValue(":id", 4L);
    Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1));
    Assert.That(Attempts(db), Is.EqualTo(4));
  }

  [Test]
  public void RepeatedNamesWithDifferentCaseBindEveryOccurrence()
  {
    using var db = Open();
    db.NativeSession.Execute("INSERT INTO jobs VALUES(2,0)");
    using var cmd = db.CreateCommand();
    cmd.CommandText = "UPDATE jobs SET attempts=1 WHERE id=@id OR @ID IS NULL";
    cmd.Parameters.AddWithValue("@id", 1L);
    Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1));
    Assert.That(Attempts(db), Is.EqualTo(1));
  }

  [Test]
  public void NativeNameBindingRespectsPrefixesAndPreservesPositionalSlots()
  {
    using var db = Open();
    using var s = db.NativeSession.Prepare("SELECT @id, @ID, :id, $id");
    s.Bind("id", 1L);
    s.Bind("@id", 2L);
    s.Bind(":id", 3L);
    Assert.That(s.Step(), Is.True);
    Assert.That((s.GetInt64(0), s.GetInt64(1), s.GetInt64(2), s.GetInt64(3)), Is.EqualTo((2L, 2L, 3L, 1L)));
    s.Bind(2, 4L);
    Assert.That(s.Step(), Is.True);
    Assert.That((s.GetInt64(0), s.GetInt64(1)), Is.EqualTo((2L, 4L)));
  }

  [Test]
  public void CollectionNamesBindEveryCaseVariant()
  {
    using var db = Open();
    using var s = db.NativeSession.Prepare("SELECT 1 IN @ids, 2 IN @IDS");
    s.BindList("@Ids", new[] { 1, 2 });
    Assert.That(s.Step() && s.GetBoolean(0) && s.GetBoolean(1), Is.True);
  }

  [Test]
  public void RebindingTheSameNumberOfParametersCanStillLeaveASlotUnbound()
  {
    using var db = Open();
    using var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT @id; SELECT @other";
    cmd.Parameters.AddWithValue("@id", 7);
    cmd.Parameters.AddWithValue("@other", 8);
    cmd.Prepare();
    Assert.That(cmd.ExecuteScalar(), Is.EqualTo(7));
    cmd.Parameters[0].ParameterName = "@unused";
    using var reader = cmd.ExecuteReader();
    Assert.That(reader.Read() && reader.IsDBNull(0), Is.True);
    Assert.That(reader.NextResult() && reader.Read(), Is.True);
    Assert.That(reader.GetInt64(0), Is.EqualTo(8));
  }

  [Test]
  public void CommitCannotReportSuccessAfterEngineRollback([Values] bool useAsync)
  {
    using var db = Open();
    using var tx = db.BeginTransaction();
    using var cmd = db.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = "UPDATE jobs SET attempts=1 WHERE id=1";
    Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(1));
    cmd.CommandText = "INSERT OR ROLLBACK INTO jobs VALUES(1,0)";
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => cmd.ExecuteNonQuery()).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.Constraint));
    Assert.That(db.NativeSession.InTransaction, Is.False);
    Assert.That(Attempts(db), Is.Zero);
    if (useAsync)
      Assert.ThrowsAsync<InvalidOperationException>(() => tx.CommitAsync());
    else
      Assert.Throws<InvalidOperationException>(tx.Commit);
    Assert.That(tx.Connection, Is.Null);
    Assert.Throws<InvalidOperationException>(() => cmd.ExecuteNonQuery());
    using var next = db.BeginTransaction();
    next.Commit();
  }

  [Test]
  public void OldTransactionCannotControlANewNativeTransaction()
  {
    using var db = Open();
    using var old = db.BeginTransaction();
    db.NativeSession.Execute("ROLLBACK; BEGIN; UPDATE jobs SET attempts=5; SAVEPOINT keep");
    Assert.Throws<InvalidOperationException>(old.Commit);
    Assert.Throws<InvalidOperationException>(old.Rollback);
    Assert.Throws<InvalidOperationException>(() => old.Save("new"));
    Assert.Throws<InvalidOperationException>(() => old.Rollback("keep"));
    Assert.Throws<InvalidOperationException>(() => old.Release("keep"));
    old.Dispose();
    Assert.That(db.NativeSession.InTransaction, Is.True);
    db.NativeSession.Execute("RELEASE keep; COMMIT");
    Assert.That(Attempts(db), Is.EqualTo(5));
  }

  [Test]
  public void EndedTransactionCannotFollowACommandIntoAnotherTransaction()
  {
    using var db = Open();
    using var old = db.BeginTransaction();
    using var cmd = db.CreateCommand();
    cmd.CommandText = "UPDATE jobs SET attempts=1";
    db.NativeSession.Rollback();
    using var next = db.BeginTransaction();
    Assert.That(old.Connection, Is.Null);
    Assert.Throws<InvalidOperationException>(() => cmd.ExecuteNonQuery());
    old.Dispose();
    Assert.That(next.Connection, Is.SameAs(db));
    next.Commit();
    Assert.That(Attempts(db), Is.Zero);
  }

  const string PendingWrite = "SELECT attempts FROM jobs WHERE id=1; UPDATE jobs SET attempts=1 WHERE id=1";

  [Test]
  public async Task ClosingAReaderCannotWriteAfterRollback([Values] bool useAsync)
  {
    using var db = Open();
    using var tx = db.BeginTransaction();
    using var cmd = db.CreateCommand();
    cmd.CommandText = PendingWrite;
    using var reader = cmd.ExecuteReader();
    Assert.That(reader.Read(), Is.True);
    tx.Rollback();
    if (useAsync)
      await reader.CloseAsync();
    else
      reader.Close();
    Assert.That(db.NativeSession.InTransaction, Is.False);
    Assert.That(Attempts(db), Is.Zero);
  }

  [Test]
  public async Task SavepointRollbackDiscardsTheRestOfTheUndoneCommand([Values] bool useAsync)
  {
    using var db = Open();
    using var tx = db.BeginTransaction();
    tx.Save("outer");
    tx.Save("nested");
    using var cmd = db.CreateCommand();
    cmd.CommandText = "UPDATE jobs SET attempts=1 RETURNING id; UPDATE jobs SET attempts=2; SELECT 2";
    using var reader = cmd.ExecuteReader();
    Assert.That(reader.Read(), Is.True);
    tx.Release("nested");
    tx.Rollback("outer");
    if (useAsync)
      Assert.That(await reader.NextResultAsync(), Is.False);
    else
      reader.Close();
    tx.Release("outer");
    tx.Commit();
    Assert.That(Attempts(db), Is.Zero);
  }

  [Test]
  public void SavepointRollbackKeepsEarlierReadersAndAllowsNewCommands()
  {
    using var db = Open();
    using var tx = db.BeginTransaction();
    tx.Save("outer");
    using var first = new ZoneTreeSqlCommand(PendingWrite, db);
    using var before = first.ExecuteReader();
    tx.Save("nested");
    using var second = new ZoneTreeSqlCommand("SELECT 1; UPDATE jobs SET attempts=9", db);
    using var undone = second.ExecuteReader();
    db.NativeSession.Execute("ROLLBACK TO nested");
    before.Dispose();
    undone.Dispose();
    Assert.That(Attempts(db), Is.EqualTo(1));
    using var after = second.ExecuteReader();
    after.Dispose();
    tx.Commit();
    Assert.That(Attempts(db), Is.EqualTo(9));
  }

  [Test]
  public async Task NextResultCannotRunTheRestOfABatchInANewTransaction([Values] bool useAsync)
  {
    using var db = Open();
    using var batch = db.CreateBatch();
    batch.BatchCommands.Add(new ZoneTreeSqlBatchCommand { CommandText = "SELECT 1" });
    batch.BatchCommands.Add(new ZoneTreeSqlBatchCommand { CommandText = "UPDATE jobs SET attempts=1; SELECT 2" });
    db.NativeSession.Execute("BEGIN");
    using var reader = batch.ExecuteReader();
    db.NativeSession.Execute("COMMIT; BEGIN");
    var more = useAsync ? await reader.NextResultAsync() : reader.NextResult();
    Assert.That(more, Is.False);
    reader.Dispose();
    db.NativeSession.Commit();
    Assert.That(Attempts(db), Is.Zero);
  }

  [Test]
  public void ReaderCannotMoveAPendingWriteFromAutocommitIntoATransaction()
  {
    using var db = Open();
    using var cmd = new ZoneTreeSqlCommand(PendingWrite, db);
    using var reader = cmd.ExecuteReader();
    using var tx = db.BeginTransaction();
    reader.Dispose();
    tx.Commit();
    Assert.That(Attempts(db), Is.Zero);
  }

  [Test]
  public void TransactionControlWithinTheCommandStillRunsInOrder()
  {
    using var db = Open();
    using var cmd = new ZoneTreeSqlCommand(
        "BEGIN; SELECT 1; UPDATE jobs SET attempts=2; COMMIT; SELECT 2; UPDATE jobs SET attempts=3", db);
    using var reader = cmd.ExecuteReader();
    Assert.That(reader.NextResult(), Is.True);
    Assert.That(db.NativeSession.InTransaction, Is.False);
    Assert.That(Attempts(db), Is.EqualTo(2));
    reader.Dispose();
    Assert.That(Attempts(db), Is.EqualTo(3));
  }

  [TestCase(PendingWrite)]
  [TestCase("-- no statements")]
  public void ClosingAnOldReaderCannotCloseAReopenedConnection(string sql)
  {
    using var db = Open();
    using var cmd = new ZoneTreeSqlCommand(sql, db);
    using var reader = cmd.ExecuteReader(System.Data.CommandBehavior.CloseConnection);
    db.Close();
    db.Open();
    using var tx = db.BeginTransaction();
    db.NativeSession.Execute("CREATE TABLE t(k INTEGER); INSERT INTO t VALUES(1)");
    reader.Dispose();
    Assert.That(db.State, Is.EqualTo(System.Data.ConnectionState.Open));
    tx.Commit();
    Assert.That(db.NativeSession.ExecuteScalar("SELECT k FROM t"), Is.EqualTo(1));
  }

  [Test]
  public void ReaderCannotReplayReturningAfterSessionReset()
  {
    using var db = Open();
    using var cmd = new ZoneTreeSqlCommand(
        "UPDATE jobs SET attempts=attempts+1 RETURNING attempts; UPDATE jobs SET attempts=10", db);
    using var reader = cmd.ExecuteReader();
    Assert.That(reader.Read(), Is.True);
    db.NativeSession.Reset();
    var more = reader.Read();
    Assert.That(Attempts(db), Is.EqualTo(1));
    Assert.That(more, Is.False);
    reader.Dispose();
    Assert.That(Attempts(db), Is.EqualTo(1));
  }

  [Test]
  public void ReexecutingTheCommandCannotRestartAnOldReturningReader()
  {
    using var db = Open();
    using var cmd = new ZoneTreeSqlCommand("UPDATE jobs SET attempts=attempts+1 RETURNING attempts", db);
    using var reader = cmd.ExecuteReader();
    Assert.That(reader.Read(), Is.True);
    Assert.That(cmd.ExecuteScalar(), Is.EqualTo(2));
    var more = reader.Read();
    Assert.That(Attempts(db), Is.EqualTo(2));
    Assert.That(more, Is.False);
  }

  [Test]
  public void SessionResetDiscardsEvenAnExhaustedReadersPendingStatements()
  {
    using var db = Open();
    using var cmd = new ZoneTreeSqlCommand(PendingWrite, db);
    using var reader = cmd.ExecuteReader();
    Assert.That(reader.Read(), Is.True);
    Assert.That(reader.Read(), Is.False);
    db.NativeSession.Reset();
    reader.Dispose();
    Assert.That(Attempts(db), Is.Zero);
  }

  [TestCase("close")]
  [TestCase("next")]
  [TestCase("reuse")]
  [TestCase("reuse-async")]
  public async Task PendingWriteKeepsTheParametersOfItsOwnExecution(string finish)
  {
    using var db = Open();
    db.NativeSession.Execute("INSERT INTO jobs VALUES(2,0)");
    using var cmd = new ZoneTreeSqlCommand(
        "SELECT @id; UPDATE jobs SET attempts=attempts+1 WHERE id=@id", db);
    var id = cmd.Parameters.AddWithValue("@id", 1L);
    using var reader = cmd.ExecuteReader();
    Assert.That(reader.Read() && reader.GetInt64(0) == 1, Is.True);
    id.Value = 2L;
    if (finish == "next")
      Assert.That(await reader.NextResultAsync(), Is.False);
    else if (finish == "reuse")
      cmd.ExecuteNonQuery();
    else if (finish == "reuse-async")
      await cmd.ExecuteScalarAsync();
    reader.Dispose();
    Assert.That(Attempts(db), Is.EqualTo(1));
    Assert.That(db.NativeSession.ExecuteScalar("SELECT attempts FROM jobs WHERE id=2"),
        Is.EqualTo(finish.StartsWith("reuse", StringComparison.Ordinal) ? 1 : 0));
  }

  [Test]
  public void ReaderBindingFailureCannotRunPendingStatements([Values] bool useAsync)
  {
    using var db = Open();
    using var cmd = new ZoneTreeSqlCommand(
        "SELECT 1; SELECT @bad; UPDATE jobs SET attempts=1", db);
    cmd.Parameters.AddWithValue("@bad", "invalid").DbType = System.Data.DbType.Guid;
    if (useAsync)
      Assert.ThrowsAsync<FormatException>(() => cmd.ExecuteReaderAsync());
    else
      Assert.Throws<FormatException>(() => cmd.ExecuteReader());
    Assert.That(Attempts(db), Is.Zero);
  }
}
