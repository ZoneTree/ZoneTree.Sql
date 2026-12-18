using System.Diagnostics;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// The async methods (StepAsync, ExecuteAsync, CommitAsync and the retrying ExecuteAsync) give the
/// results and errors of the synchronous ones, and complete synchronously when nothing waits.
/// </summary>
public sealed class AsyncExecutionTests : SqlTestBase
{
  static string Rows(ZoneTreeSqlStatement s, Func<bool> step)
  {
    var rows = new List<string>();
    while (step())
      rows.Add(s.GetString(0) + "|" + s.GetString(1));
    s.Reset();
    return string.Join(",", rows);
  }

  [Test]
  public async Task GiveTheResultsOfTheSynchronousMethods()
  {
    Assert.That(await Session.ExecuteAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE, score REAL)"), Is.EqualTo(0));
    Assert.That(await Session.ExecuteAsync("INSERT INTO t (name, score) VALUES (?1, ?2), (?3, ?4)", "a", 1.5, "b", 2.5), Is.EqualTo(2));
    Assert.That(Exec("INSERT INTO t (name, score) VALUES ('c', 3.5)"), Is.EqualTo(1));
    using var update = Session.Prepare("UPDATE t SET score = score + ?1 WHERE score > 2");
    Assert.That(update.Kind, Is.EqualTo(ZoneTreeSqlStatementKind.Update));
    update.Bind(1, 1.0);
    Assert.That(await update.ExecuteAsync(), Is.EqualTo(2));
    Assert.That(update.Execute(), Is.EqualTo(2));
    Assert.That(Session.Changes, Is.EqualTo(2));

    using var query = Session.Prepare("SELECT name, score FROM t ORDER BY id");
    var sync = Rows(query, query.Step);
    var async = Rows(query, () => query.StepAsync().AsTask().GetAwaiter().GetResult());
    Assert.That(async, Is.EqualTo(sync));
    Assert.That(sync, Is.EqualTo("a|1.5,b|4.5,c|5.5"));

    // RETURNING: its rows come after the commit.
    using var returning = Session.Prepare("INSERT INTO t (name, score) VALUES ('d', 9) RETURNING id, name");
    Assert.That(returning.Kind, Is.EqualTo(ZoneTreeSqlStatementKind.Insert));
    Assert.That(await returning.StepAsync(), Is.True);
    Assert.That((returning.GetInt64(0), returning.GetString(1)), Is.EqualTo((4L, "d")));
    Assert.That(await returning.StepAsync(), Is.False);

    // A transaction through SQL text: statement atomicity and savepoints as in the synchronous path.
    await Session.ExecuteAsync("BEGIN");
    await Session.ExecuteAsync("INSERT INTO t (name) VALUES ('e')");
    Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Session.ExecuteAsync("INSERT INTO t (name) VALUES ('f'), ('a')"));
    await Session.ExecuteAsync("SAVEPOINT s1");
    await Session.ExecuteAsync("DELETE FROM t WHERE name = 'a'");
    await Session.ExecuteAsync("ROLLBACK TO s1");
    await Session.ExecuteAsync("RELEASE s1");
    Assert.That(Session.InTransaction, Is.True);
    await Session.ExecuteAsync("COMMIT");
    Assert.That(Session.InTransaction, Is.False);
    Assert.That(Query("SELECT group_concat(name, '') FROM t"), Is.EqualTo("abcde"));
  }

  [Test]
  public void GiveTheErrorsOfTheSynchronousMethods()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE)");
    Exec("INSERT INTO t (name) VALUES ('a')");
    foreach (var sql in new[] { "INSERT INTO t (name) VALUES ('a')", "INSERT INTO t (name) VALUES (NULL)", "INSERT INTO missing VALUES (1)", "SELEC 1", "COMMIT" })
    {
      var sync = Assert.Throws(Is.InstanceOf<ZoneTreeSqlException>(), () => Session.Execute(sql)) as ZoneTreeSqlException;
      var async = Assert.ThrowsAsync(Is.InstanceOf<ZoneTreeSqlException>(), async () => await Session.ExecuteAsync(sql)) as ZoneTreeSqlException;
      Assert.That(async.GetType(), Is.EqualTo(sync.GetType()), sql);
      Assert.That((async.Code, async.Constraint, async.Message), Is.EqualTo((sync.Code, sync.Constraint, sync.Message)), sql);
    }

    // A failed step ends the execution, as Step's failure does; a reset runs it again.
    using var duplicate = Session.Prepare("INSERT INTO t (name) VALUES ('a')");
    Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await duplicate.StepAsync());
    Assert.That(duplicate.Step(), Is.False);
    duplicate.Reset();
    Assert.Throws<ZoneTreeSqlException>(() => duplicate.Step());
  }

  [Test]
  public void CompleteSynchronouslyWhenNothingWaits()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER NOT NULL)");
    var insert = Session.ExecuteAsync("INSERT INTO t VALUES (1, 1)");
    Assert.That(insert.IsCompletedSuccessfully, Is.True);
    Assert.That(insert.Result, Is.EqualTo(1));

    using var update = Session.Prepare("UPDATE t SET v = v + 1 WHERE id = 1");
    var execute = update.ExecuteAsync();
    Assert.That(execute.IsCompletedSuccessfully, Is.True);
    Assert.That(execute.Result, Is.EqualTo(1));

    using var select = Session.Prepare("SELECT v FROM t WHERE id = 1");
    var step = select.StepAsync();
    Assert.That(step.IsCompletedSuccessfully, Is.True);
    Assert.That(step.Result, Is.True);
    Assert.That(select.GetInt64(0), Is.EqualTo(2));
    select.Reset();

    Session.BeginTransaction();
    Exec("INSERT INTO t VALUES (2, 2)");
    var commit = Session.CommitAsync();
    Assert.That(commit.IsCompletedSuccessfully, Is.True);
    commit.GetAwaiter().GetResult();

    var run = Session.ExecuteAsync(tx => tx.Execute("UPDATE t SET v = 0"));
    Assert.That(run.IsCompletedSuccessfully, Is.True);
    Assert.That(run.Result, Is.EqualTo(2));
    var action = Session.ExecuteAsync(tx =>
    {
      tx.Execute("DELETE FROM t WHERE id = 2");
    });
    Assert.That(action.IsCompletedSuccessfully, Is.True);
    action.GetAwaiter().GetResult();
    Assert.That(Query("SELECT id, v FROM t"), Is.EqualTo("1|0"));
  }

  /// <summary>
  /// The least bytes one call of each allocated on this thread, over many calls taken in turns: spikes of
  /// amortized growth do not count, and both see the same data.
  /// </summary>
  static (long Sync, long Async) LeastAllocations(Action sync, Action async, int times = 300)
  {
    long leastSync = long.MaxValue, leastAsync = long.MaxValue;
    for (var i = 0; i < times; ++i)
    {
      var before = GC.GetAllocatedBytesForCurrentThread();
      sync();
      var between = GC.GetAllocatedBytesForCurrentThread();
      async();
      var after = GC.GetAllocatedBytesForCurrentThread();
      leastSync = Math.Min(leastSync, between - before);
      leastAsync = Math.Min(leastAsync, after - between);
    }
    return (leastSync, leastAsync);
  }

  [Test]
  public void AllocateNoMoreThanTheSynchronousMethodsWhenNothingWaits()
  {
    if (EngineBuild.Unoptimized)
      Assert.Ignore("Debug builds compile async state machines as classes, which allocate on every call.");
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT NOT NULL)");
    using var insert = Session.Prepare("INSERT INTO t (id, v) VALUES (?1, 'x')");
    using var select = Session.Prepare("SELECT v FROM t WHERE id = ?1");
    long id = 0;
    Action syncInsert = () =>
    {
      insert.Bind(1, ++id);
      insert.Execute();
    };
    Action asyncInsert = () =>
    {
      insert.Bind(1, ++id);
      var run = insert.ExecuteAsync();
      if (!run.IsCompletedSuccessfully || run.Result != 1)
        throw new InvalidOperationException("ExecuteAsync did not complete synchronously");
    };
    Action syncSelect = () =>
    {
      select.Bind(1, 1L);
      select.Step();
      select.Reset();
    };
    Action asyncSelect = () =>
    {
      select.Bind(1, 1L);
      var step = select.StepAsync();
      if (!step.IsCompletedSuccessfully || !step.Result)
        throw new InvalidOperationException("StepAsync did not complete synchronously");
      select.Reset();
    };
    // Warm up: plans, caches and tiered compilation.
    LeastAllocations(syncInsert, asyncInsert);
    LeastAllocations(syncSelect, asyncSelect);
    var inserts = LeastAllocations(syncInsert, asyncInsert);
    Assert.That(inserts.Async, Is.LessThanOrEqualTo(inserts.Sync));
    var selects = LeastAllocations(syncSelect, asyncSelect);
    Assert.That(selects.Async, Is.LessThanOrEqualTo(selects.Sync));
  }

  [Test]
  public void ACancellableTokenAllocatesNothing()
  {
    // A server passes each request's token, from a new CancellationTokenSource: the statement's checks read
    // it, and nothing is registered on it.
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT NOT NULL)");
    Exec("INSERT INTO t VALUES (1, 'x')");
    using var select = Session.Prepare("SELECT v FROM t WHERE id = ?1");
    using var insert = Session.Prepare("INSERT INTO t (id, v) VALUES (?1, 'y')");
    const int Times = 300;
    // Each call takes a source no call used before.
    var sources = new CancellationTokenSource[2 * Times + 40];
    for (var i = 0; i < sources.Length; ++i)
      sources[i] = new CancellationTokenSource();
    var next = 0;
    long id = 1;
    Action Select(bool cancellable) => () =>
    {
      select.Bind(1, 1L);
      var step = select.StepAsync(cancellable ? sources[next++].Token : default);
      if (!step.IsCompletedSuccessfully || !step.Result)
        throw new InvalidOperationException("StepAsync did not complete synchronously");
      select.Reset();
    };
    Action Insert(bool cancellable) => () =>
    {
      insert.Bind(1, ++id);
      var run = insert.ExecuteAsync(cancellable ? sources[next++].Token : default);
      if (!run.IsCompletedSuccessfully || run.Result != 1)
        throw new InvalidOperationException("ExecuteAsync did not complete synchronously");
    };
    LeastAllocations(Select(false), Select(true), 20);
    LeastAllocations(Insert(false), Insert(true), 20);
    var selects = LeastAllocations(Select(false), Select(true), Times);
    Assert.That(selects.Async, Is.LessThanOrEqualTo(selects.Sync), "a point select with a fresh token");
    var inserts = LeastAllocations(Insert(false), Insert(true), Times);
    Assert.That(inserts.Async, Is.LessThanOrEqualTo(inserts.Sync), "an autocommit insert with a fresh token");
    foreach (var source in sources)
      source.Dispose();
  }

  [Test]
  public async Task TheTokenOfTheCallThatFetchesRowsInterruptsIt()
  {
    // The first row comes at once, the next after a scan of nearly every value.
    using var query = Session.Prepare("SELECT value FROM generate_series(1, 9223372036854775807) WHERE value % 3000000000000 = 1");
    Assert.That(await query.StepAsync(), Is.True);
    Assert.That(query.GetInt64(0), Is.EqualTo(1));
    using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
    {
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await query.StepAsync(cancel.Token));
      Assert.That((e.Code, e.Message), Is.EqualTo((ZoneTreeSqlErrorCode.Interrupt, "interrupted")));
    }
    // A token cancelled after its call ended stops nothing.
    var done = new CancellationTokenSource();
    Assert.That(await Session.ExecuteAsync("CREATE TABLE t (x INTEGER)", done.Token), Is.Zero);
    done.Cancel();
    Assert.That(Exec("INSERT INTO t VALUES (1)"), Is.EqualTo(1));
    query.Reset();
    Assert.That(await query.StepAsync(), Is.True, "the statement runs again");
    query.Reset();
    done.Dispose();
  }

  [Test]
  public async Task ATokenCancelledBeforeTheStartInterruptsWithoutRunning()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY)");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    using var insert = Session.Prepare("INSERT INTO t VALUES (1)");
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await insert.ExecuteAsync(cancelled.Token));
    Assert.That((e.Code, e.Message), Is.EqualTo((ZoneTreeSqlErrorCode.Interrupt, "interrupted")));
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Session.ExecuteAsync("INSERT INTO t VALUES (2)", cancelled.Token));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("0"), "nothing ran");
    Assert.That(await insert.ExecuteAsync(), Is.EqualTo(1));

    // CommitAsync: the transaction stays open.
    Exec("BEGIN");
    Exec("INSERT INTO t VALUES (3)");
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await Session.CommitAsync(cancelled.Token));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(Session.InTransaction, Is.True);
    await Session.CommitAsync();
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("2"));
  }

  [Test]
  public async Task TheRetryingExecuteAsyncAwaitsAnAsyncBodyInTheTransaction()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
    string Ids() => Query("SELECT group_concat(id) FROM (SELECT id FROM t ORDER BY id)");

    // An async lambda binds to an overload that awaits it: its awaited writes are in the transaction, which
    // commits after them.
    var inTransaction = new List<bool>();
    await Session.ExecuteAsync(async tx =>
    {
      await Task.Yield();
      inTransaction.Add(tx.InTransaction);
      await tx.ExecuteAsync("INSERT INTO t VALUES (1, 1)");
    });
    var count = await Session.ExecuteAsync(async tx =>
    {
      await Task.Yield();
      inTransaction.Add(tx.InTransaction);
      await tx.ExecuteAsync("INSERT INTO t VALUES (2, 2)");
      return (long)tx.ExecuteScalar("SELECT count(*) FROM t");
    });
    Assert.That((inTransaction, count, Session.InTransaction), Is.EqualTo((new List<bool> { true, true }, 2L, false)));

    // A failure after an await rolls the awaited writes back.
    var e = Assert.ThrowsAsync<InvalidOperationException>(async () => await Session.ExecuteAsync(async tx =>
    {
      await tx.ExecuteAsync("INSERT INTO t VALUES (3, 3)");
      await Task.Yield();
      await tx.ExecuteAsync("INSERT INTO t VALUES (4, 4)");
      throw new InvalidOperationException("failed");
    }));
    Assert.That(e.Message, Is.EqualTo("failed"));
    Assert.ThrowsAsync<InvalidOperationException>(async () => await Session.ExecuteAsync<long>(async tx =>
    {
      await tx.ExecuteAsync("INSERT INTO t VALUES (3, 3)");
      await Task.Yield();
      throw new InvalidOperationException("failed");
    }));
    Assert.That((Ids(), Session.InTransaction), Is.EqualTo(("1,2", false)));

    // Bodies that return a ValueTask, and a lambda that returns the task of an async method.
    static async ValueTask Insert(ZoneTreeSqlSession tx, long id)
    {
      await Task.Yield();
      await tx.ExecuteAsync("INSERT INTO t VALUES (?1, ?1)", id);
    }
    static async ValueTask<long> Sum(ZoneTreeSqlSession tx)
    {
      await Task.Yield();
      return (long)tx.ExecuteScalar("SELECT sum(v) FROM t");
    }
    await Session.ExecuteAsync(tx => Insert(tx, 5));
    Assert.That(await Session.ExecuteAsync(Sum), Is.EqualTo(8));
    await Session.ExecuteAsync(tx => Insert(tx, 6).AsTask());
    Assert.That(await Session.ExecuteAsync(tx => Sum(tx).AsTask()), Is.EqualTo(14));

    // A conflict runs the whole body again.
    Exec("CREATE TABLE c (id INTEGER PRIMARY KEY, n INTEGER NOT NULL)");
    Exec("INSERT INTO c VALUES (1, 0)");
    using var other = Database.OpenSession();
    var attempts = 0;
    var result = await Session.ExecuteAsync(async tx =>
    {
      ++attempts;
      var n = (long)tx.ExecuteScalar("SELECT n FROM c WHERE id = 1");
      await Task.Yield();
      if (attempts == 1)
        other.Execute("UPDATE c SET n = n + 100 WHERE id = 1");
      await tx.ExecuteAsync("UPDATE c SET n = ?1 WHERE id = 1", n + 1);
      return n + 1;
    });
    Assert.That((attempts, result, Query("SELECT n FROM c")), Is.EqualTo((2, 101L, "101")));

    // Synchronous lambdas still bind to the overloads that run them without an await: nothing waits here.
    var sync = Session.ExecuteAsync(tx => tx.Execute("INSERT INTO t VALUES (7, 7)"));
    Assert.That((sync.IsCompletedSuccessfully, sync.Result), Is.EqualTo((true, 1L)));
    var action = Session.ExecuteAsync(tx =>
    {
      tx.Execute("INSERT INTO t VALUES (8, 8)");
    });
    Assert.That(action.IsCompletedSuccessfully, Is.True);
    Assert.That(Ids(), Is.EqualTo("1,2,5,6,7,8"));
    // A body typed to return a task, whose awaits would run after the commit, is refused before it runs.
    Assert.Throws<ArgumentException>(() => Session.ExecuteAsync<Task>(tx => tx.ExecuteAsync("INSERT INTO t VALUES (9, 9)").AsTask()));
    Assert.Throws<ArgumentException>(() => Session.ExecuteAsync<ValueTask<long>>(tx => tx.ExecuteAsync("INSERT INTO t VALUES (9, 9)")));
    Assert.That((Ids(), Session.InTransaction), Is.EqualTo(("1,2,5,6,7,8", false)));
  }

  [Test]
  public void TransactionCannotCommitWithAnUnawaitedTaskAsItsResult()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY)");
    var pending = new TaskCompletionSource();
    Task Write(ZoneTreeSqlSession tx)
    {
      tx.Execute("INSERT INTO t VALUES (1)");
      return pending.Task;
    }

    Assert.Throws<ArgumentException>(() => Session.Execute(Write));
    Assert.Throws<ArgumentException>(() => Session.Execute(tx => tx.ExecuteAsync("INSERT INTO t VALUES (2)")));
    Assert.Throws<ArgumentException>(() => Session.ExecuteAsync(tx => Task.FromResult(Write(tx))));
    Assert.Throws<ArgumentException>(() => Session.ExecuteAsync(tx => ValueTask.FromResult(Write(tx))));
    Assert.That(Session.InTransaction, Is.False);
    Assert.That(Query("SELECT count(*) FROM t"), Is.EqualTo("0"));
  }

  [Test]
  public async Task AnAutocommitStatementAwaitsTheWaitsBetweenItsRetries()
  {
    Exec("CREATE TABLE c (id INTEGER PRIMARY KEY, n INTEGER NOT NULL)");
    Exec("INSERT INTO c VALUES (1, 0)");
    using var other = Database.OpenSession();
    // Each attempt reads the row before another session commits a change to it, while conflicts last.
    var conflicts = 0;
    Database.CreateFunction("interfere", 1, Types.SqlType.Integer, args =>
    {
      if (conflicts > 0)
      {
        --conflicts;
        other.Execute("UPDATE c SET n = n + 100 WHERE id = 1");
      }
      return args[0];
    }, deterministic: false);
    using var update = Session.Prepare("UPDATE c SET n = interfere(n) + 1 WHERE id = 1 RETURNING n");

    // From the third attempt the retries wait between attempts: the call returns while it waits, where the
    // synchronous Execute blocks its thread.
    conflicts = 12;
    var run = update.ExecuteAsync();
    Assert.That(run.IsCompleted, Is.False, "the call returns while it waits");
    Assert.That(await run, Is.EqualTo(1));
    Assert.That((conflicts, Query("SELECT n FROM c")), Is.EqualTo((0, "1201")));
    conflicts = 12;
    var step = update.StepAsync();
    Assert.That(step.IsCompleted, Is.False);
    Assert.That(await step, Is.True);
    Assert.That((update.GetInt64(0), await update.StepAsync()), Is.EqualTo((2402L, false)));
    conflicts = 12;
    Assert.That(await Session.ExecuteAsync("UPDATE c SET n = interfere(n) + 1 WHERE id = 1"), Is.EqualTo(1));
    conflicts = 12;
    Assert.That(update.Execute(), Is.EqualTo(1));
    Assert.That((conflicts, Query("SELECT n FROM c")), Is.EqualTo((0, "4804")));

    // The retries keep their deadline across the waits: they give up when the busy timeout passes.
    Session.BusyTimeout = TimeSpan.FromMilliseconds(300);
    conflicts = int.MaxValue;
    var endless = update.ExecuteAsync().AsTask();
    Assert.That(await Task.WhenAny(endless, Task.Delay(TimeSpan.FromSeconds(30))), Is.SameAs(endless), "the retries end");
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await endless);
    Assert.That((e.Code, e.IsTransient), Is.EqualTo((ZoneTreeSqlErrorCode.Busy, true)));
    // A token cancelled while they wait interrupts the statement.
    Session.BusyTimeout = TimeSpan.FromSeconds(30);
    using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
    {
      e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await update.ExecuteAsync(cancel.Token));
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    }
    conflicts = 0;
    Assert.That(await update.ExecuteAsync(), Is.EqualTo(1), "the statement runs again");
  }

  [Test]
  public async Task ExplainAnalyzeOfAnAutocommitStatementRetriesUntilTheBusyTimeout()
  {
    using var other = Database.OpenSession();
    Exec("CREATE TABLE c (id INTEGER PRIMARY KEY, n INTEGER NOT NULL)");
    Exec("INSERT INTO c VALUES (1, 0)");
    var conflicts = 0;
    Database.CreateFunction("interfere", 1, Types.SqlType.Integer, args =>
    {
      if (conflicts > 0)
      {
        --conflicts;
        other.Execute("UPDATE c SET n = n + 100 WHERE id = 1");
      }
      return args[0];
    }, deterministic: false);
    Session.BusyTimeout = TimeSpan.FromSeconds(30);
    using var explain = Session.Prepare("EXPLAIN ANALYZE UPDATE c SET n = interfere(n) + 1 WHERE id = 1");
    // The statement goes on retrying past the third attempt, whose wait the async methods await.
    conflicts = 12;
    Assert.That(await explain.ExecuteAsync(), Is.Zero);
    Assert.That((conflicts, Query("SELECT n FROM c")), Is.EqualTo((0, "1201")));
    conflicts = 12;
    Assert.That(await explain.StepAsync(), Is.True);
    while (await explain.StepAsync())
    {
    }
    Assert.That((conflicts, Query("SELECT n FROM c")), Is.EqualTo((0, "2402")));
    conflicts = 12;
    await Session.ExecuteAsync("EXPLAIN ANALYZE UPDATE c SET n = interfere(n) + 1 WHERE id = 1");
    Assert.That((conflicts, Query("SELECT n FROM c")), Is.EqualTo((0, "3603")));
  }

  [Test]
  public async Task AnInterruptOrATimeoutEndsTheWaitsBetweenRetries()
  {
    using var other = Database.OpenSession();
    Exec("CREATE TABLE c (id INTEGER PRIMARY KEY, n INTEGER NOT NULL)");
    Exec("INSERT INTO c VALUES (1, 0)");
    var conflicts = 0;
    Database.CreateFunction("interfere", 1, Types.SqlType.Integer, args =>
    {
      if (conflicts > 0)
      {
        --conflicts;
        other.Execute("UPDATE c SET n = n + 100 WHERE id = 1");
      }
      return args[0];
    }, deterministic: false);
    Session.BusyTimeout = TimeSpan.FromSeconds(3);
    using var update = Session.Prepare("UPDATE c SET n = interfere(n) + 1 WHERE id = 1");

    // An interrupt that comes while the statement waits to retry stops it, as it stops the synchronous Execute.
    conflicts = 100;
    var run = update.ExecuteAsync();
    Assert.That(run.IsCompleted, Is.False, "the call returns while it waits");
    Session.Interrupt();
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await run);
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(conflicts, Is.GreaterThan(80), "no attempt after the interrupt");
    // The synchronous Execute's retries stop at it too.
    conflicts = int.MaxValue;
    var interrupter = Task.Run(async () =>
    {
      await Task.Delay(100);
      Session.Interrupt();
    });
    var watch = Stopwatch.StartNew();
    e = Assert.Throws<ZoneTreeSqlException>(() => update.Execute());
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
    await interrupter;

    // The timeout limits the start of the statement, its retries and their waits included, in both.
    update.Timeout = TimeSpan.FromMilliseconds(200);
    conflicts = int.MaxValue;
    watch.Restart();
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await update.ExecuteAsync());
    Assert.That((e.Code, e.Message.StartsWith("timed out", StringComparison.Ordinal)), Is.EqualTo((ZoneTreeSqlErrorCode.Interrupt, true)), e.Message);
    Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
    watch.Restart();
    e = Assert.Throws<ZoneTreeSqlException>(() => update.Execute());
    Assert.That((e.Code, e.Message.StartsWith("timed out", StringComparison.Ordinal)), Is.EqualTo((ZoneTreeSqlErrorCode.Interrupt, true)), e.Message);
    Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));

    // Then the statement runs again.
    conflicts = 0;
    update.Timeout = TimeSpan.Zero;
    Assert.That(await update.ExecuteAsync(), Is.EqualTo(1));
  }

  [Test]
  public async Task ATokenCancelledWhileTheStatementWorksInterruptsIt()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, k INTEGER)");
    Exec("INSERT INTO t SELECT value, 1 FROM generate_series(1, 2000)");
    Exec("CREATE TABLE copy (x INTEGER)");
    using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
    {
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () =>
          await Session.ExecuteAsync("SELECT count(*) FROM generate_series(1, 9223372036854775807)", cancel.Token));
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    }
    // In a transaction, the interrupted statement is undone and the transaction stays open.
    Exec("BEGIN");
    Exec("INSERT INTO copy VALUES (-1)");
    using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
    {
      using var write = Session.Prepare("INSERT INTO copy SELECT a.id FROM t a, t b, t c");
      var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await write.ExecuteAsync(cancel.Token));
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    }
    Assert.That(Session.InTransaction, Is.True);
    await Session.ExecuteAsync("COMMIT");
    Assert.That(Query("SELECT x FROM copy"), Is.EqualTo("-1"));
  }
}

/// <summary>
/// The async methods on a database whose commits are durable (synchronous=FULL), and in serialized-writer
/// mode: they await the sync and the writer gate, and return once the commit is durable and visible.
/// </summary>
public sealed class AsyncDurableTests
{
  string root;

  [SetUp]
  public void CreateDirectory() =>
      root = Path.Combine(Path.GetTempPath(), "ztsql-async-" + Guid.NewGuid().ToString("N"));

  [TearDown]
  public void DeleteDirectory()
  {
    if (Directory.Exists(root))
      Directory.Delete(root, true);
  }

  ZoneTreeSqlDatabase Open(WriteConcurrency concurrency = WriteConcurrency.Optimistic) =>
      ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions { DataDirectory = root, Synchronous = SynchronousMode.Full, WriteConcurrency = concurrency });

  [Test]
  public async Task ADurableCommitIsAwaitedAndVisibleToTheNextStatement()
  {
    var pending = 0;
    using (var db = Open())
    using (var s = db.OpenSession())
    using (var other = db.OpenSession())
    {
      await s.ExecuteAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT NOT NULL)");
      using var insert = s.Prepare("INSERT INTO t (v) VALUES (?1)");
      using var count = s.Prepare("SELECT count(*) FROM t");
      for (var i = 1; i <= 40; ++i)
      {
        ValueTask<long> run;
        if (i % 2 == 0)
        {
          insert.Bind(1, "v" + i);
          run = insert.ExecuteAsync();
        }
        else
          run = s.ExecuteAsync("INSERT INTO t (v) VALUES (?1)", "v" + i);
        if (!run.IsCompleted)
          ++pending;
        Assert.That(await run, Is.EqualTo(1));
        // The commit is visible once the method returns: to the session and to others.
        Assert.That(await count.StepAsync(), Is.True);
        Assert.That(count.GetInt64(0), Is.EqualTo(i));
        count.Reset();
        Assert.That(other.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo((long)i));
      }
      Assert.That(s.ExecuteScalar("PRAGMA integrity_check"), Is.EqualTo("ok"));
    }
    Assert.That(pending, Is.GreaterThan(0), "a durable commit awaits its sync");
    using (var db = ZoneTreeSqlDatabase.Open(root))
    using (var s = db.OpenSession())
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(40L));
  }

  [Test]
  public async Task OverlappingCallsOnASessionEndAPendingSyncOnce()
  {
    using var db = Open();
    using var s = db.OpenSession();
    s.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
    s.Execute("CREATE TABLE big (id INTEGER PRIMARY KEY)");
    s.Execute("INSERT INTO big SELECT value FROM generate_series(1, 2000)");
    using var insert = s.Prepare("INSERT INTO t (v) VALUES (1)");
    using var query = s.Prepare("SELECT 1");
    query.Execute();
    var overlapped = 0;
    for (var i = 0; i < 2000 && overlapped < 20; ++i)
    {
      var first = insert.ExecuteAsync();
      if (!first.IsCompleted)
      {
        // Misuse: another call on the session while the first awaits its commit's sync. The first ends
        // the sync; the second has none of its own to await.
        ++overlapped;
        Assert.That(await query.ExecuteAsync(), Is.Zero);
      }
      Assert.That(await first, Is.EqualTo(1));
      Assert.That(db.DeferredSyncs, Is.Zero, "each pending sync ended once");
    }
    Assert.That(overlapped, Is.GreaterThan(0), "a commit awaited its sync");
    // A whole-table DELETE runs as a truncate, which waits for every commit that left the schema lock
    // before its sync to be visible: none is left.
    var delete = Task.Run(() => s.Execute("DELETE FROM big"));
    Assert.That(delete.Wait(TimeSpan.FromSeconds(30)), Is.True, "the truncate returns");
    Assert.That(await delete, Is.EqualTo(2000));
  }

  [Test]
  public async Task CommitReleaseReturningAndTheRetryingExecuteAwaitTheSync()
  {
    var pending = new Dictionary<string, int>();
    void Count(string path, bool completed) => pending[path] = pending.GetValueOrDefault(path) + (completed ? 0 : 1);
    long expected = 0;
    using (var db = Open())
    using (var s = db.OpenSession())
    using (var other = db.OpenSession())
    {
      await s.ExecuteAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, path TEXT NOT NULL)");
      for (var i = 0; i < 10; ++i)
      {
        await s.ExecuteAsync("BEGIN");
        await s.ExecuteAsync("INSERT INTO t (path) VALUES ('COMMIT')");
        var commitText = s.ExecuteAsync("COMMIT");
        Count("COMMIT", commitText.IsCompleted);
        await commitText;
        Assert.That(other.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(++expected));

        s.BeginTransaction();
        s.Execute("INSERT INTO t (path) VALUES ('CommitAsync')");
        var commit = s.CommitAsync();
        Count("CommitAsync", commit.IsCompleted);
        await commit;
        Assert.That(other.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(++expected));

        // Releasing the savepoint that began the transaction commits it.
        await s.ExecuteAsync("SAVEPOINT outer_sp");
        await s.ExecuteAsync("SAVEPOINT inner_sp");
        await s.ExecuteAsync("INSERT INTO t (path) VALUES ('RELEASE')");
        await s.ExecuteAsync("RELEASE inner_sp");
        Assert.That(s.InTransaction, Is.True);
        var release = s.ExecuteAsync("RELEASE outer_sp");
        Count("RELEASE", release.IsCompleted);
        await release;
        Assert.That(s.InTransaction, Is.False);
        Assert.That(other.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(++expected));

        // An autocommit INSERT ... RETURNING commits before its first row.
        using (var returning = s.Prepare("INSERT INTO t (path) VALUES ('RETURNING') RETURNING path"))
        {
          var first = returning.StepAsync();
          Count("RETURNING", first.IsCompleted);
          Assert.That(await first, Is.True);
          Assert.That(returning.GetString(0), Is.EqualTo("RETURNING"));
          Assert.That(other.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(++expected));
          Assert.That(await returning.StepAsync(), Is.False);
        }

        var run = s.ExecuteAsync(tx => tx.Execute("INSERT INTO t (path) VALUES ('ExecuteAsync')"));
        Count("ExecuteAsync", run.IsCompleted);
        Assert.That(await run, Is.EqualTo(1));
        Assert.That(other.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(++expected));
      }
    }
    Assert.That(pending.Where(p => p.Value > 0).Select(p => p.Key),
        Is.EquivalentTo(new[] { "COMMIT", "CommitAsync", "RELEASE", "RETURNING", "ExecuteAsync" }), "each path awaited a sync");
    using (var db = ZoneTreeSqlDatabase.Open(root))
    using (var s = db.OpenSession())
      Assert.That(s.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(expected));
  }

  [Test]
  public async Task TransactionsBehaveAsSynchronousOnes()
  {
    using var db = Open();
    using var s = db.OpenSession();
    await s.ExecuteAsync("CREATE TABLE parent (id INTEGER PRIMARY KEY)");
    await s.ExecuteAsync("CREATE TABLE child (id INTEGER PRIMARY KEY, p INTEGER REFERENCES parent (id) DEFERRABLE INITIALLY DEFERRED)");
    await s.ExecuteAsync("BEGIN");
    await s.ExecuteAsync("INSERT INTO child VALUES (1, 7)");
    // A failing statement undoes its own changes only.
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await s.ExecuteAsync("INSERT INTO child VALUES (3, 7), (1, 8)"));
    Assert.That(e.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.PrimaryKey));
    await s.ExecuteAsync("SAVEPOINT a");
    await s.ExecuteAsync("INSERT INTO child VALUES (2, 7)");
    await s.ExecuteAsync("ROLLBACK TO a");
    // A violated deferred key fails the commit and leaves the transaction open to fix it.
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await s.CommitAsync());
    Assert.That(e.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Assert.That(s.InTransaction, Is.True);
    await s.ExecuteAsync("INSERT INTO parent VALUES (7)");
    await s.CommitAsync();
    Assert.That(s.InTransaction, Is.False);
    Assert.That(s.ExecuteScalar("SELECT group_concat(id) FROM child"), Is.EqualTo("1"));

    // An autocommit statement checks its deferred keys and commits nothing when one fails.
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await s.ExecuteAsync("INSERT INTO child VALUES (5, 9)"));
    Assert.That(e.Constraint, Is.EqualTo(ZoneTreeSqlConstraint.ForeignKey));
    Assert.That(s.ExecuteScalar("SELECT count(*) FROM child"), Is.EqualTo(1L));
  }

  [Test]
  public async Task TheRetryingExecuteAsyncRunsTheBodyAgainAfterAConflict()
  {
    using var db = Open();
    using var s = db.OpenSession();
    using var other = db.OpenSession();
    s.Execute("CREATE TABLE c (id INTEGER PRIMARY KEY, n INTEGER NOT NULL)");
    s.Execute("INSERT INTO c VALUES (1, 0)");

    var attempts = 0;
    var result = await s.ExecuteAsync(tx =>
    {
      ++attempts;
      var n = (long)tx.ExecuteScalar("SELECT n FROM c WHERE id = 1");
      // The first attempt read a row that another transaction then changes: it conflicts.
      if (attempts == 1)
        other.Execute("UPDATE c SET n = n + 100 WHERE id = 1");
      tx.Execute("UPDATE c SET n = ?1 WHERE id = 1", n + 1);
      return n + 1;
    });
    Assert.That((attempts, result), Is.EqualTo((2, 101L)));
    Assert.That(other.ExecuteScalar("SELECT n FROM c"), Is.EqualTo(101L));

    // Out of attempts, the conflict propagates.
    attempts = 0;
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await s.ExecuteAsync(tx =>
    {
      ++attempts;
      var n = (long)tx.ExecuteScalar("SELECT n FROM c WHERE id = 1");
      other.Execute("UPDATE c SET n = n + 100 WHERE id = 1");
      tx.Execute("UPDATE c SET n = ?1 WHERE id = 1", n + 1);
    }, maxAttempts: 2));
    Assert.That((e.Code, e.IsTransient, attempts), Is.EqualTo((ZoneTreeSqlErrorCode.Busy, true, 2)));
    Assert.That(s.InTransaction, Is.False);

    // Another error rolls back and propagates at once.
    attempts = 0;
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await s.ExecuteAsync(tx =>
    {
      ++attempts;
      tx.Execute("UPDATE c SET n = 0");
      tx.Execute("INSERT INTO c VALUES (1, 0)");
    }));
    Assert.That((e.Constraint, attempts), Is.EqualTo((ZoneTreeSqlConstraint.PrimaryKey, 1)));
    Assert.That(s.InTransaction, Is.False);
    Assert.That(s.ExecuteScalar("SELECT n FROM c"), Is.EqualTo(301L));
    Assert.Throws<ArgumentNullException>(() => s.ExecuteAsync((Func<ZoneTreeSqlSession, long>)null));

    // Concurrent transfers: every one commits once, after any number of conflicts.
    s.Execute("CREATE TABLE account (id INTEGER PRIMARY KEY, balance INTEGER NOT NULL)");
    s.Execute("INSERT INTO account VALUES (1, 1000), (2, 1000)");
    var transfers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
    {
      using var session = db.OpenSession();
      for (var i = 0; i < 25; ++i)
      {
        await session.ExecuteAsync(tx =>
        {
          var from = (long)tx.ExecuteScalar("SELECT balance FROM account WHERE id = 1");
          tx.Execute("UPDATE account SET balance = ? WHERE id = 1", from - 1);
          tx.Execute("UPDATE account SET balance = balance + 1 WHERE id = 2");
        }, maxAttempts: 10_000);
      }
    })).ToArray();
    await Task.WhenAll(transfers);
    Assert.That(s.ExecuteScalar("SELECT balance FROM account WHERE id = 1"), Is.EqualTo(900L));
    Assert.That(s.ExecuteScalar("SELECT sum(balance) FROM account"), Is.EqualTo(2000L));
  }

  [Test]
  public async Task TheWriterGateIsAwaitedWithoutBlocking()
  {
    using var db = Open(WriteConcurrency.Serialized);
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    using var c = db.OpenSession();
    a.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
    a.Execute("BEGIN IMMEDIATE");
    b.BusyTimeout = TimeSpan.FromSeconds(30);
    c.BusyTimeout = TimeSpan.FromSeconds(30);

    var watch = Stopwatch.StartNew();
    var insert = b.ExecuteAsync("INSERT INTO t VALUES (1, 1)");
    var begin = c.ExecuteAsync("BEGIN IMMEDIATE");
    Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)), "the calls return while they wait");
    Assert.That((insert.IsCompleted, begin.IsCompleted), Is.EqualTo((false, false)));
    a.Execute("INSERT INTO t VALUES (2, 2)");
    a.Execute("COMMIT");
    Assert.That(await insert, Is.EqualTo(1));
    await begin;
    Assert.That(c.InTransaction, Is.True);
    c.Execute("UPDATE t SET v = v + 10");
    await c.ExecuteAsync("COMMIT");
    Assert.That(a.ExecuteScalar("SELECT sum(v) FROM t"), Is.EqualTo(23L));

    // The wait times out with Busy, as the synchronous wait does.
    a.Execute("BEGIN IMMEDIATE");
    b.BusyTimeout = TimeSpan.FromMilliseconds(200);
    var sync = Assert.Throws<ZoneTreeSqlException>(() => b.Execute("INSERT INTO t VALUES (3, 3)"));
    watch.Restart();
    var async = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await b.ExecuteAsync("INSERT INTO t VALUES (3, 3)"));
    Assert.That(watch.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromMilliseconds(150)));
    Assert.That((async.Code, async.Message, async.IsTransient), Is.EqualTo((sync.Code, sync.Message, true)));
    Assert.That(async.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Busy));
    // BEGIN IMMEDIATE fails and leaves no transaction; a transaction's first write fails and leaves it open.
    Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await b.ExecuteAsync("BEGIN IMMEDIATE"));
    Assert.That(b.InTransaction, Is.False);
    b.Execute("BEGIN");
    Assert.That(b.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(2L));
    Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await b.ExecuteAsync("UPDATE t SET v = 0"));
    Assert.That(b.InTransaction, Is.True);
    b.Execute("ROLLBACK");
    // The retrying ExecuteAsync retries a gate that stays taken, then fails with Busy.
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await b.ExecuteAsync(tx => tx.Execute("UPDATE t SET v = 0"), maxAttempts: 2));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Busy));
    // A statement that fails to bind fails at once, without waiting for the gate.
    b.BusyTimeout = TimeSpan.FromSeconds(30);
    watch.Restart();
    e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await b.ExecuteAsync("INSERT INTO missing VALUES (1)"));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Error));
    Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
    // A cancelled wait is an interrupt.
    using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
    {
      e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await b.ExecuteAsync("INSERT INTO t VALUES (3, 3)", cancel.Token));
      Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    }
    a.Execute("ROLLBACK");

    // A gate taken for a statement that then failed is released: another writer takes it at once.
    Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await b.ExecuteAsync("INSERT INTO t VALUES (1, 1)"));
    Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await b.ExecuteAsync("UPDATE t SET id = 2 WHERE id = 1"));
    a.BusyTimeout = TimeSpan.FromMilliseconds(100);
    a.Execute("BEGIN IMMEDIATE");
    a.Execute("ROLLBACK");
  }

  [Test]
  public async Task ExplainAnalyzeOfDmlAwaitsTheWriterGate()
  {
    using var db = Open(WriteConcurrency.Serialized);
    using var a = db.OpenSession();
    using var b = db.OpenSession();
    a.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
    a.Execute("BEGIN IMMEDIATE");
    b.BusyTimeout = TimeSpan.FromSeconds(2);
    var watch = Stopwatch.StartNew();
    var explain = b.ExecuteAsync("EXPLAIN ANALYZE INSERT INTO t VALUES (1, 1)");
    Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)), "the call returns while it waits");
    Assert.That(explain.IsCompleted, Is.False);
    a.Execute("COMMIT");
    await explain;
    Assert.That(a.ExecuteScalar("SELECT count(*) FROM t"), Is.EqualTo(1L));
    // EXPLAIN alone runs nothing and takes no gate.
    a.Execute("BEGIN IMMEDIATE");
    var plain = b.ExecuteAsync("EXPLAIN INSERT INTO t VALUES (2, 2)");
    Assert.That(plain.IsCompletedSuccessfully, Is.True);
    a.Execute("ROLLBACK");
  }

  [Test]
  public async Task ImmediateTransactionsDoNotConflictWhileACommitSyncs()
  {
    // In serialized-writer mode, a commit awaiting its sync keeps the writer gate until it is visible,
    // as a blocking one does: the next writer begins after it, and cannot conflict with it.
    using var db = Open(WriteConcurrency.Serialized);
    using (var s = db.OpenSession())
    {
      s.Execute("CREATE TABLE c (id INTEGER PRIMARY KEY, n INTEGER NOT NULL)");
      s.Execute("INSERT INTO c VALUES (1, 0)");
    }
    var writers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
    {
      using var s = db.OpenSession();
      s.BusyTimeout = TimeSpan.FromSeconds(60);
      for (var i = 0; i < 15; ++i)
      {
        await s.ExecuteAsync("BEGIN IMMEDIATE; UPDATE c SET n = n + 1 WHERE id = 1; COMMIT");
        await s.ExecuteAsync(tx => tx.Execute("UPDATE c SET n = n + 1 WHERE id = 1"), maxAttempts: 1);
        await s.ExecuteAsync("UPDATE c SET n = n + 1 WHERE id = 1");
      }
    })).ToArray();
    await Task.WhenAll(writers);
    using var check = db.OpenSession();
    Assert.That(check.ExecuteScalar("SELECT n FROM c"), Is.EqualTo(180L));
  }
}
