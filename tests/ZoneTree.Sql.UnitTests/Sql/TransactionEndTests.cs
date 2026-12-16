using ZoneTree.Sql.Storage;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// COMMIT and ROLLBACK while queries that read in the transaction are still in their rows, as a server's client that
/// leaves a cursor open may end its transaction: a query of a read-only transaction keeps the transaction's snapshot
/// and reads on to its end, as in SQLite, out-of-row values included; a query of a read-write one keeps the rows it
/// has, and fails with Misuse when it needs the ended transaction again.
/// </summary>
public sealed class TransactionEndTests : SqlTestBase
{
  [TestCase("ANALYZE t")]
  [TestCase("CREATE INDEX ix ON t(id)")]
  public void ReadOnlyTransactionRejectsPersistentChangesBeforeTakingLocks(string sql)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY); BEGIN READ ONLY");
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => Exec(sql)).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    Assert.That(Session.InTransaction, Is.True);
    using var other = Database.OpenSession();
    other.BusyTimeout = TimeSpan.Zero;
    other.Execute("CREATE TABLE unrelated(n INTEGER)");
    Exec("ROLLBACK");
  }

  [Test]
  public async Task ReadOnlyTransactionCanUseSavepointsWhileAWriterIsActive([Values] bool readFirst)
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
    {
      InMemory = true, WriteConcurrency = WriteConcurrency.Serialized
    });
    using var writer = db.OpenSession();
    using var reader = db.OpenSession();
    writer.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY); BEGIN IMMEDIATE; INSERT INTO t VALUES(1)");
    reader.BusyTimeout = TimeSpan.Zero;
    reader.Execute("BEGIN READ ONLY");
    if (readFirst)
      Assert.That(reader.ExecuteScalar("SELECT count(*) FROM t"), Is.Zero);
    reader.Execute("SAVEPOINT first_read");
    await reader.ExecuteAsync("SAVEPOINT second_read");
    writer.Commit();
    Assert.That(reader.ExecuteScalar("SELECT count(*) FROM t"), Is.Zero);
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => reader.Execute("DELETE FROM t")).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    reader.Execute("ROLLBACK TO first_read; RELEASE first_read; COMMIT");
    Assert.That(reader.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(1));
  }

  [TestCase("SAVEPOINT initial")]
  [TestCase("BEGIN IMMEDIATE")]
  [TestCase("BEGIN EXCLUSIVE")]
  public void BusyTransactionStartLeavesTheSessionInAutocommit(string sql)
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
    {
      InMemory = true, WriteConcurrency = WriteConcurrency.Serialized
    });
    using var writer = db.OpenSession();
    using var contender = db.OpenSession();
    writer.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY); BEGIN IMMEDIATE");
    contender.BusyTimeout = TimeSpan.Zero;
    contender.DeferForeignKeys = true;
    var before = contender.TransactionVersion;
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => contender.Execute(sql)).Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.Busy));
    Assert.That(contender.InTransaction, Is.False);
    Assert.That(db.OpenTransactions, Is.EqualTo(1));
    Assert.That(contender.DeferForeignKeys, Is.True);
    Assert.That(contender.TransactionVersion, Is.EqualTo(before));

    writer.Rollback();
    contender.Execute("INSERT INTO t VALUES(1)");
    Assert.That(writer.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(1));
  }

  /// <summary>More rows than a query fetches at once, so reading them all reads the table again.</summary>
  const int Rows = 5000;

  static readonly byte[] Value = Bytes(3 * Overflow.ChunkSize + 5);

  static byte[] Bytes(int length)
  {
    var b = new byte[length];
    new Random(1).NextBytes(b);
    return b;
  }

  /// <summary>A table whose first row holds a value stored out of row.</summary>
  void CreateTable()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
    Exec("INSERT INTO t SELECT value, NULL FROM generate_series(1, ?1)", Rows);
    Exec("UPDATE t SET b = ?1 WHERE id = 1", Value);
  }

  static byte[] ReadAll(ZoneTreeSqlStatement s, int column)
  {
    var result = new MemoryStream();
    var buffer = new byte[1000];
    long offset = 0;
    int n;
    while ((n = s.ReadBytes(column, offset, buffer)) > 0)
    {
      result.Write(buffer, 0, n);
      offset += n;
    }
    return result.ToArray();
  }

  static int StepToTheEnd(ZoneTreeSqlStatement s)
  {
    var rows = 0;
    while (s.Step())
      ++rows;
    return rows;
  }

  [TestCase("COMMIT", "BEGIN READ ONLY", false)]
  [TestCase("ROLLBACK", "BEGIN READ ONLY", false)]
  [TestCase("COMMIT", "BEGIN", true)]
  [TestCase("ROLLBACK", "BEGIN", true)]
  [TestCase("RELEASE sp", "SAVEPOINT sp", true)]
  public void AQueryOfAReadOnlyTransactionReadsOnAfterItEnds(string end, string begin, bool readOnlySession)
  {
    CreateTable();
    Session.ReadOnly = readOnlySession;
    Exec(begin);
    using var s = Session.Prepare("SELECT id, b FROM t");
    Assert.That(s.Step(), Is.True);
    var buffer = new byte[100];
    Assert.That(s.ReadBytes(1, 0, buffer), Is.EqualTo(100));
    Exec(end);
    Assert.That(Session.InTransaction, Is.False);
    // The value's other chunks, and the rows past those the query fetched, are read in the transaction's snapshot.
    Assert.That(ReadAll(s, 1), Is.EqualTo(Value));
    Assert.That(StepToTheEnd(s), Is.EqualTo(Rows - 1));
  }

  [Test]
  public void TheSnapshotEndsWithTheLastQueryThatReadsInIt()
  {
    CreateTable();
    Session.ReadOnly = true;
    Exec("BEGIN");
    using var first = Session.Prepare("SELECT id, b FROM t");
    using var second = Session.Prepare("SELECT id, b FROM t");
    Assert.That(first.Step(), Is.True);
    Assert.That(second.Step(), Is.True);
    Exec("COMMIT");
    first.Reset();
    Assert.That(ReadAll(second, 1), Is.EqualTo(Value));
    Assert.That(StepToTheEnd(second), Is.EqualTo(Rows - 1));
    Assert.That(Session.PinsSnapshot, Is.True, "the cached read snapshot");
    Session.ReleaseCachedSnapshot();
    Assert.That(Session.PinsSnapshot, Is.False);
  }

  [TestCase("COMMIT")]
  [TestCase("ROLLBACK")]
  public void AQueryOfAReadWriteTransactionFailsWithMisuseWhenItNeedsItAgain(string end)
  {
    CreateTable();
    Exec("BEGIN");
    Exec("DELETE FROM t WHERE id = 2");
    using var s = Session.Prepare("SELECT id, b FROM t");
    Assert.That(s.Step(), Is.True);
    Exec(end);
    // A read-write transaction's scan read the row's value whole.
    Assert.That(ReadAll(s, 1), Is.EqualTo(Value));
    var e = Assert.Throws<ZoneTreeSqlException>(() => StepToTheEnd(s));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Misuse));
    // It runs again outside the transaction.
    s.Reset();
    Assert.That(StepToTheEnd(s), Is.EqualTo(end == "COMMIT" ? Rows - 1 : Rows));
  }
}
