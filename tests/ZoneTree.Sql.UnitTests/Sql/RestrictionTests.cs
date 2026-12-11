namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// The restrictions a host sets on a session (ZoneTreeSqlSession.Restrictions): no file access, no
/// database-wide settings, read-only, and caps on the memory limit and the degree of parallelism. A refused
/// statement fails with Auth when it is prepared and when it runs.
/// </summary>
public sealed class RestrictionTests : SqlTestBase
{
  static readonly ZoneTreeSqlRestrictions All = new()
  {
    NoFileAccess = true,
    NoDatabaseSettings = true,
    MaxQueryMemoryLimit = 1 << 20,
    MaxDegreeOfParallelism = 2,
  };

  static void AssertRefused(Action action, string message)
  {
    var e = Assert.Throws<ZoneTreeSqlException>(action);
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Auth), e.Message);
    Assert.That(e.Message, Does.StartWith("not authorized: "));
    Assert.That(e.Message, Does.Contain(message));
    Assert.That(e.IsTransient, Is.False);
  }

  [Test]
  public void NoFileAccessRefusesVacuumInto()
  {
    var target = Path.Combine(Path.GetTempPath(), "ztsql-restricted-" + Guid.NewGuid().ToString("N"));
    Exec("CREATE TABLE t (x INTEGER)");
    using var prepared = Session.Prepare("VACUUM INTO ?1");
    prepared.Bind(1, target);
    Session.Restrictions = new ZoneTreeSqlRestrictions { NoFileAccess = true };
    // At prepare, and at the run of a statement prepared before.
    AssertRefused(() => Session.Prepare($"VACUUM INTO '{target}'"), "VACUUM INTO");
    AssertRefused(() => Exec("VACUUM INTO ?1", target), "VACUUM INTO");
    AssertRefused(() => prepared.Execute(), "VACUUM INTO");
    Assert.That(Directory.Exists(target) || File.Exists(target), Is.False, "no file written");
    // VACUUM changes no file outside the database.
    Exec("VACUUM");
    // Lifted, the prepared statement runs.
    Session.Restrictions = null;
    try
    {
      prepared.Execute();
      Assert.That(Directory.Exists(target), Is.True);
    }
    finally
    {
      if (Directory.Exists(target))
        Directory.Delete(target, true);
    }
  }

  [Test]
  public void NoDatabaseSettingsRefusesSettingWriteConcurrency()
  {
    Session.Restrictions = new ZoneTreeSqlRestrictions { NoDatabaseSettings = true };
    AssertRefused(() => Exec("PRAGMA write_concurrency = serialized"), "write_concurrency");
    AssertRefused(() => Session.Prepare("PRAGMA write_concurrency('serialized')"), "write_concurrency");
    Assert.That(Database.Options.WriteConcurrency, Is.EqualTo(WriteConcurrency.Optimistic));
    // Reading it runs.
    Assert.That(Query("PRAGMA write_concurrency"), Is.EqualTo("optimistic"));
    // A statement the session cached before the restriction is refused when it runs.
    Session.Restrictions = null;
    Exec("PRAGMA write_concurrency = optimistic");
    Session.Restrictions = new ZoneTreeSqlRestrictions { NoDatabaseSettings = true };
    AssertRefused(() => Exec("PRAGMA write_concurrency = optimistic"), "write_concurrency");
    using var other = Database.OpenSession();
    other.Execute("PRAGMA write_concurrency = serialized");
    Assert.That(Database.Options.WriteConcurrency, Is.EqualTo(WriteConcurrency.Serialized), "an unrestricted session sets it");
    other.Execute("PRAGMA write_concurrency = optimistic");
  }

  [Test]
  public void TheSessionsOwnSettingsAndOtherPragmasStayAllowed()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    Exec("CREATE INDEX t_v ON t (v)");
    Session.Restrictions = All;
    foreach (var sql in new[]
    {
      "PRAGMA synchronous = FULL", "PRAGMA synchronous = NORMAL", "PRAGMA foreign_keys = 0", "PRAGMA foreign_keys = 1",
      "PRAGMA defer_foreign_keys = 1", "PRAGMA defer_foreign_keys = 0", "PRAGMA case_sensitive_like = 1", "PRAGMA case_sensitive_like = 0",
      "PRAGMA busy_timeout = 2000", "PRAGMA query_only = 1", "PRAGMA query_only = 0", "PRAGMA query_memory_limit = 4096", "PRAGMA threads = 1",
      "PRAGMA table_info(t)", "PRAGMA table_xinfo(t)", "PRAGMA index_list(t)", "PRAGMA index_info(t_v)", "PRAGMA foreign_key_list(t)",
      "PRAGMA foreign_key_check", "PRAGMA table_list", "PRAGMA integrity_check", "PRAGMA quick_check", "PRAGMA journal_mode",
      "PRAGMA encoding", "PRAGMA user_version", "PRAGMA user_version = 3", "PRAGMA cache_size = 100", "PRAGMA temp_store = MEMORY",
      "PRAGMA write_concurrency", "PRAGMA query_memory_limit", "PRAGMA threads", "PRAGMA synchronous",
    })
    {
      Assert.DoesNotThrow(() => Query(sql), sql);
    }
    Assert.That(Session.QueryMemoryLimit, Is.EqualTo(4096));
    Assert.That(Session.MaxDegreeOfParallelism, Is.EqualTo(2));
  }

  [Test]
  public void ReadOnlyKeepsTheSessionReadOnly()
  {
    Exec("CREATE TABLE t (x INTEGER)");
    Session.Restrictions = new ZoneTreeSqlRestrictions { ReadOnly = true };
    Assert.That(Session.ReadOnly, Is.True);
    Assert.That(Query("PRAGMA query_only"), Is.EqualTo("1"));
    var e = Assert.Throws<ZoneTreeSqlException>(() => Exec("INSERT INTO t VALUES (1)"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.ReadOnly));
    AssertRefused(() => Exec("PRAGMA query_only = 0"), "read-only");
    AssertRefused(() => Session.Prepare("PRAGMA query_only = off"), "read-only");
    AssertRefused(() => Session.ReadOnly = false, "read-only");
    // Asking for what it is already runs.
    Exec("PRAGMA query_only = 1");
    Session.ReadOnly = true;
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("0"));
    // Lifted, the session's own setting decides.
    Session.Restrictions = null;
    Assert.That(Session.ReadOnly, Is.True, "query_only = 1 was set");
    Exec("PRAGMA query_only = 0");
    Exec("INSERT INTO t VALUES (1)");
  }

  [Test]
  public void MaxQueryMemoryLimitCapsTheLimit()
  {
    const long Cap = 1 << 20;
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    Exec("INSERT INTO t SELECT value, printf('%08d', 100000 - value) FROM generate_series(1, 20000)");
    Assert.That(Session.QueryMemoryLimit, Is.Zero);
    Session.Restrictions = new ZoneTreeSqlRestrictions { MaxQueryMemoryLimit = Cap };
    // No limit reads as the cap: 0 does not bypass it.
    Assert.That(Session.QueryMemoryLimit, Is.EqualTo(Cap));
    Assert.That(Query("PRAGMA query_memory_limit"), Is.EqualTo(Cap.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    AssertRefused(() => Exec("PRAGMA query_memory_limit = 0"), "0 (no limit)");
    AssertRefused(() => Exec($"PRAGMA query_memory_limit = {Cap + 1}"), "past the session's maximum of 1048576 bytes");
    AssertRefused(() => Session.Prepare("PRAGMA query_memory_limit = 2097152"), "2097152");
    AssertRefused(() => Session.QueryMemoryLimit = 0, "0 (no limit)");
    AssertRefused(() => Session.QueryMemoryLimit = Cap + 1, "1048577");
    Assert.That(Session.QueryMemoryLimit, Is.EqualTo(Cap));
    Exec("PRAGMA query_memory_limit = 65536");
    Assert.That(Session.QueryMemoryLimit, Is.EqualTo(65536));
    Session.QueryMemoryLimit = Cap;
    Assert.That(Query("PRAGMA query_memory_limit"), Is.EqualTo("1048576"));
    // A lower cap set later lowers the limit.
    Session.Restrictions = new ZoneTreeSqlRestrictions { MaxQueryMemoryLimit = 4096 };
    Assert.That(Session.QueryMemoryLimit, Is.EqualTo(4096));
    // The cap is a limit statements run under: a sort past it spills.
    var spills = Database.SpillFiles;
    using (var sorted = Session.Prepare("SELECT v FROM t ORDER BY v"))
    {
      Assert.That(sorted.Step(), Is.True);
      Assert.That(sorted.GetString(0), Is.EqualTo("00080000"));
    }
    Assert.That(Database.SpillFiles, Is.GreaterThan(spills));
  }

  [Test]
  public void MaxDegreeOfParallelismCapsTheDegree()
  {
    Database.Options.MaxDegreeOfParallelism = 8;
    Session.Restrictions = new ZoneTreeSqlRestrictions { MaxDegreeOfParallelism = 3 };
    Assert.That(Session.MaxDegreeOfParallelism, Is.EqualTo(3), "the database's 8, capped");
    Assert.That(Query("PRAGMA threads"), Is.EqualTo("2"));
    // PRAGMA threads counts the threads besides the statement's own.
    AssertRefused(() => Exec("PRAGMA threads = 3"), "threads 3 is past the session's maximum of 2");
    AssertRefused(() => Session.Prepare("PRAGMA threads = 100"), "threads 100");
    AssertRefused(() => Session.MaxDegreeOfParallelism = 4, "a degree of parallelism of 4 is past the session's maximum of 3");
    Assert.That(Query("PRAGMA threads = 1"), Is.EqualTo("1"));
    Assert.That(Session.MaxDegreeOfParallelism, Is.EqualTo(2));
    Session.MaxDegreeOfParallelism = 3;
    Assert.That(Query("PRAGMA threads"), Is.EqualTo("2"));
  }

  [Test]
  public void CapsAreNotNegative()
  {
    Assert.That(() => new ZoneTreeSqlRestrictions { MaxQueryMemoryLimit = -1 }, Throws.TypeOf<ArgumentOutOfRangeException>());
    Assert.That(() => new ZoneTreeSqlRestrictions { MaxDegreeOfParallelism = -1 }, Throws.TypeOf<ArgumentOutOfRangeException>());
  }

  [Test]
  public void AnUnrestrictedSessionRunsEverything()
  {
    Assert.That(Session.Restrictions, Is.Null);
    Exec("PRAGMA write_concurrency = serialized");
    Assert.That(Database.Options.WriteConcurrency, Is.EqualTo(WriteConcurrency.Serialized));
    Exec("PRAGMA write_concurrency = optimistic");
    Exec("PRAGMA query_memory_limit = 0");
    Exec("PRAGMA threads = 40");
    Assert.That(Session.MaxDegreeOfParallelism, Is.EqualTo(41));
    Exec("PRAGMA query_only = 1");
    Exec("PRAGMA query_only = 0");
  }

  [Test]
  public void RestrictionsApplyThroughAdoNet()
  {
    using var connection = new ZoneTreeSqlConnection("Data Source=:memory:");
    connection.Open();
    connection.Session.Restrictions = All;
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA write_concurrency = serialized";
    var e = Assert.Throws<ZoneTreeSqlException>(() => command.ExecuteNonQuery());
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Auth));
  }
}
