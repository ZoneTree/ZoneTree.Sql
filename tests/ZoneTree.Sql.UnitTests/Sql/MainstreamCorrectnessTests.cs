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
}
