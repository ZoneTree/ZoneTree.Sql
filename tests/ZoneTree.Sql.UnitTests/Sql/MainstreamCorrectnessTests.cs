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
}
