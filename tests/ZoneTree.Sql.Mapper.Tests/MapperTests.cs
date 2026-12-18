using System.ComponentModel.DataAnnotations.Schema;
using System.Net;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Mapper;
using ZoneTree.Sql.Server;

namespace ZoneTree.Sql.Mapper.Tests;

public class MapperTests
{
  public record Customer(long Id, string Name, decimal Balance);
  public readonly record struct Key([property: Column("customer_id")] int Id, string? Name);
  public readonly record struct Score(long Id, long Points);
  public readonly record struct Counter(int Total);
  sealed class Counters : List<Counter> { }
  sealed class PrivateIds : List<int> { }
  public sealed record AliasedIds
  {
    [Column("first_id")] public int Id { get; init; }
    [Column("second_id")] public int ID { get; init; }
  }
  public record Excluded(int Id, [property: NotMapped] int Secret = -1, int Score = 0);
  public record FilterIds(IReadOnlyList<int> Ids);
  public enum State : byte { New, Active }

  public sealed class Profile
  {
    [Column("login")]
    public required string Name { get; init; }
    public State Status { get; set; }
    public int? Score { get; set; }
    public string? Note { get; set; }
    [NotMapped]
    public object? Extra { get; set; }
    public string Label => Name + Status;
  }

  public record Sample(Guid Id, DateOnly Day, TimeOnly AtTime, DateTime Instant, byte[] Payload,
    bool Flag, double Ratio, decimal? Amount);

  const string Create = "CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT, balance DECIMAL(12,2))";
  const string Insert = "INSERT INTO customers VALUES (?1, ?2, ?3)";
  const string Select = "SELECT balance, id, name FROM customers WHERE balance > ?1 ORDER BY id";
  const string SampleTable = """
    CREATE TABLE samples (id UUID, day DATE, atTime TIME, instant TIMESTAMP, payload BLOB,
                          flag BOOLEAN, ratio REAL, amount DECIMAL)
    """;
  const string SampleInsert = "INSERT INTO samples VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)";
  static readonly DateTime Now = new(2026, 12, 15, 20, 33, 45, 123);

  public readonly record struct Filter(decimal Min);
  public sealed class Change
  {
    [Column("customer")]
    public int CustomerId { get; set; }
    public string? Name { get; init; }
    public int? Rank { get; init; }
    public State? Status { get; set; }
    [NotMapped] public int Unused => throw new InvalidOperationException();
  }

  [Test]
  public void PreparedTupleAndStructBindingDoNotBoxValues()
  {
    // The generated code is compiled with this assembly.
    var debuggable = Attribute.GetCustomAttribute(typeof(MapperTests).Assembly, typeof(System.Diagnostics.DebuggableAttribute));
    if ((debuggable as System.Diagnostics.DebuggableAttribute)?.IsJITOptimizerDisabled == true)
      Assert.Ignore("Debug builds keep the boxing that the optimizing JIT removes.");
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.Execute("CREATE TABLE scores(id INTEGER PRIMARY KEY, points INTEGER)");
    session.Execute("INSERT INTO scores VALUES (1, 42)");
    const string sql = "SELECT id, points FROM scores WHERE id = @Id";
    using var statement = session.Prepare(sql);
    statement.Bind(1, 1);
    var item = new Score(1, 42);
    long Read()
    {
      long points = statement.QuerySingle<(long, long)>().Item2;
      points += session.QuerySingle<(long, long)>(sql, item).Item2;
      points += session.QuerySingleAsync<(long, long)>(sql, item).Result.Item2;
      return points;
    }
    for (int i = 0; i < 100; ++i) Read();
    long least = long.MaxValue;
    for (int sample = 0; sample < 3; ++sample)
    {
      long total = 0;
      var before = GC.GetAllocatedBytesForCurrentThread();
      for (int i = 0; i < 100; ++i) total += Read();
      least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
      Assert.That(total, Is.EqualTo(12_600));
    }
    Assert.That(least, Is.Zero);
  }

  [Test]
  public void IndexedCollectionReusesBuffersAfterWarmup()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    // Give the planner real selectivity. Four IDs on a four-row table justify a scan.
    session.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY); INSERT INTO t SELECT value FROM generate_series(1, 1000); ANALYZE");
    long[] ids = [3, 1, 1, 4];
    var rows = new List<long>(4);
    int Read() => session.QueryInto("SELECT id FROM t WHERE id IN ?1", rows, ids).Count;
    for (var i = 0; i < 100; ++i) Read();
    long least = long.MaxValue;
    for (var sample = 0; sample < 3; ++sample)
    {
      long total = 0;
      var before = GC.GetAllocatedBytesForCurrentThread();
      for (var i = 0; i < 100; ++i) total += Read();
      least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
      Assert.That(total, Is.EqualTo(300));
    }
    Assert.That(least, Is.Zero);
  }

  [Test]
  public void BatchesHandleNullsInputShapesAndCollectionExpressions()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.ExecuteCommand("CREATE TABLE amounts (n INTEGER)");
    const string sql = "INSERT INTO amounts VALUES (?1)";
    Assert.That(session.ExecuteMany(sql, [1, 2]), Is.EqualTo(2));
    Assert.That(session.ExecuteMany<int?>(sql, [null, 4]), Is.EqualTo(2));
    Assert.That(session.Query<int?>("SELECT n FROM amounts ORDER BY rowid"), Is.EqualTo(new int?[] {1, 2, null, 4}));
    var wrong = "INSERT INTO amounts VALUES (?2)";
    Assert.Throws<ArgumentException>(() => session.ExecuteMany(wrong, new[] { 1 }));
    Assert.Throws<ArgumentOutOfRangeException>(() => session.ExecuteMany(sql, new[] { 1 }, batchSize: 0));
    Assert.Throws<ArgumentNullException>(() => session.ExecuteMany("INSERT INTO amounts VALUES (@Id)", new Customer[] { null! }));
    Assert.That(session.QuerySingle<long>("SELECT COUNT(*) FROM amounts"), Is.EqualTo(4));
  }

  [Test]
  public async Task BindsNamedParametersAndReadsPositionalTuples()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var change = new Change { CustomerId = 1, Name = null, Status = State.Active };
    const string read = "SELECT :STATUS, @customer, $Rank, @Name, @customer";
    var result = session.QuerySingle<(State Mode, int Id, int? Rank, string? Name, long Copy)>(read, change);
    Assert.That(result, Is.EqualTo((State.Active, 1, (int?)null, (string?)null, 1L)));
    change.Status = null;
    Assert.That(await session.QuerySingleAsync<State?>("SELECT @status", change), Is.Null);
    var pair = await session.QueryFirstAsync<(int, int)>("SELECT @customer, @customer", CancellationToken.None, change);
    Assert.That(pair, Is.EqualTo((1, 1)));
    var rows = new List<(int Key, int Value)>();
    session.QueryInto("SELECT @customer, 2", rows, change);
    Assert.That(rows.Single(), Is.EqualTo((1, 2)));
    await session.QueryIntoAsync("SELECT @customer, 3", rows, change);
    Assert.That(rows.Single(), Is.EqualTo((1, 3)));
    Assert.That(session.QuerySingle<(int, int)>("SELECT ?1, ?2", (3, 4)), Is.EqualTo((3, 4)));
    Assert.That(session.QuerySingle<(int, int, int, int, int, int, int, int)>(
      "SELECT 1, 2, 3, 4, 5, 6, 7, 8").Item8, Is.EqualTo(8));
    Assert.Throws<InvalidOperationException>(() => session.Query<(int, long)>("SELECT 1"));
    Assert.Throws<InvalidOperationException>(() => session.Query<(int, long)>("SELECT 1, NULL"));
    Assert.Throws<InvalidOperationException>(() => session.Query<(int, long)>("SELECT 1, '2'"));
    var missing = "SELECT @Unused";
    Assert.Throws<ArgumentException>(() => session.Query<int>(missing, change));
    var unnamed = "SELECT ?1";
    Assert.Throws<ArgumentException>(() => session.Query<int>(unnamed, change));
  }

  [Test]
  public async Task BatchReusesTypedStatementsAndRespectsCallerTransaction()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.ExecuteCommand(Create);
    const string insert = "INSERT INTO customers (balance, name, id) VALUES (@balance, @name, @id)";
    var customers = new[] { new Customer(1, "Alice", 25m), new Customer(2, "Bob", 105m) };
    Assert.That(session.ExecuteMany(insert, customers), Is.EqualTo(2));
    Assert.That(session.ExecuteMany(insert, Array.Empty<Customer>()), Is.Zero);
    Assert.That(session.ExecuteCommand(insert, new Customer(3, "Cat", 25m)), Is.EqualTo(1));
    Assert.That(await session.ExecuteCommandAsync(insert, new Customer(4, "Don", 1m)), Is.EqualTo(1));
    Assert.That(session.Query<Customer>("SELECT * FROM customers WHERE balance > @min", new Filter(100m)).Single(),
      Is.EqualTo(customers[1]));
    var updates = new List<(decimal Price, int Id)> { (100m, 1), (200m, 2), (300m, 99) };
    Assert.That(await session.ExecuteManyAsync("UPDATE customers SET balance = ?1 WHERE id = ?2", updates), Is.EqualTo(2));
    const string delete = "DELETE FROM customers WHERE id = ?1";
    using var cancel = new CancellationTokenSource();
    cancel.Cancel();
    Assert.CatchAsync<OperationCanceledException>(async () =>
      await session.ExecuteManyAsync(delete, new[] { 1, 2 }, cancel.Token));
    session.Execute("BEGIN");
    Assert.That(session.ExecuteMany(delete, new[] { 1, 2 }), Is.EqualTo(2));
    Assert.Throws<ZoneTreeSqlException>(() => session.ExecuteMany(insert, new[] { customers[0], customers[0] }));
    session.Execute("ROLLBACK");
    Assert.That(session.QuerySingle<long>("SELECT COUNT(*) FROM customers"), Is.EqualTo(4));
    var bad = "DELETE FROM customers WHERE id = ?1; DELETE FROM customers";
    Assert.Throws<ArgumentException>(() => session.ExecuteMany(bad, new[] { 1 }));
    Assert.That(session.QuerySingle<long>("SELECT COUNT(*) FROM customers"), Is.EqualTo(4));
    var invalid = "DELETE FROM customers WHERE id = ?1 RETURNING *";
    Assert.Throws<ArgumentException>(() => session.ExecuteMany(invalid, new[] { 1 }));
  }

  [Test]
  public async Task MultipleKeepsParametersAndEmptyResultsSeparate()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    const string script = "SELECT ?; SELECT 'a;b', ? WHERE FALSE; /* ; */ SELECT ?1, ?, ?2;";
    var (first, empty, last) = await session.QueryMultipleAsync<int, (string, long), (int, int, int)>(script, 10, 20, 30);
    Assert.That(first.Single(), Is.EqualTo(10));
    Assert.That(empty, Is.Empty);
    Assert.That(last.Single(), Is.EqualTo((10, 30, 20)));
    var (a, b) = session.QueryMultiple<int, (string, int)>(
      "SELECT @id; SELECT @name, @id", new Customer(7, "A", 0m));
    Assert.That(a.Single(), Is.EqualTo(7));
    Assert.That(b.Single(), Is.EqualTo(("A", 7)));
    var invalid = "SELECT 1; CREATE TABLE should_not_run(id INTEGER)";
    Assert.Throws<ArgumentException>(() => session.QueryMultiple<int, int>(invalid));
    session.ExecuteCommand("CREATE TABLE should_not_run(id INTEGER)");
    var wrong = "SELECT 1; SELECT 2; SELECT 3;";
    Assert.Throws<ArgumentException>(() => session.QueryMultiple<int, int>(wrong));
    Assert.Throws<InvalidOperationException>(() => session.QueryMultiple<int, int>("SELECT 1; SELECT 'x'"));
    Assert.That(session.QuerySingle<int>("SELECT 42"), Is.EqualTo(42));
  }

  [Test]
  public void BindsOncePerProjectionAndReusesStatements()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.ExecuteCommand(Create);
    Assert.That(session.ExecuteCommand(Insert, 1, "Alice", 25.75m), Is.EqualTo(1));
    session.ExecuteCommand(Insert, 2, "Bob", 105.50m);
    var expected = new Customer(2, "Bob", 105.50m);
    Assert.That(session.Query<Customer>(Select, 100m), Is.EqualTo(new[] { expected }));
    var sql = "SELECT name, balance, id, 'extra' AS extra FROM customers WHERE id = ?1";
    Assert.That(session.QuerySingle<Customer>(sql, 2), Is.EqualTo(expected));
    using var query = session.Prepare(Select);
    query.Bind(1, 0m);
    Assert.That(query.QueryFirst<Customer>().Name, Is.EqualTo("Alice"));
    Assert.Throws<InvalidOperationException>(() => query.QuerySingle<Customer>());
    query.Bind(1, 100m);
    Assert.That(query.QuerySingle<Customer>(), Is.EqualTo(expected));
    query.Bind(1, 200m);
    Assert.That(query.Query<Customer>(), Is.Empty);
    Assert.That(query.QueryFirstOrDefault<Customer>(), Is.Null);
    Assert.That(query.QuerySingleOrDefault<Customer>(), Is.Null);
    Assert.Throws<InvalidOperationException>(() => query.QueryFirst<Customer>());
  }

  [Test]
  public async Task MapsRecordsPropertiesNullableValuesAndAliases()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var key = await session.QuerySingleAsync<Key>("SELECT ?1 AS customer_id, NULL AS name", 3);
    Assert.That(key, Is.EqualTo(new Key(3, null)));
    var row = session.QuerySingle<Profile>("SELECT NULL AS note, ?1 AS login, ?2 AS status, ?3 AS score",
        "a'b", (int)State.Active, (int?)null);
    Assert.That(row.Label, Is.EqualTo("a'bActive"));
    Assert.That(row.Note, Is.Null);
    Assert.That(row.Score, Is.Null);
    Assert.That(await session.QuerySingleAsync<int?>("SELECT NULL"), Is.Null);
    Assert.That(await session.QuerySingleAsync<int?>("SELECT 17"), Is.EqualTo(17));
    Assert.That(await session.QuerySingleOrDefaultAsync<long>("SELECT 1 WHERE FALSE"), Is.Zero);
    Assert.That(await session.QueryFirstOrDefaultAsync<string>("SELECT 'a' WHERE FALSE"), Is.Null);
    Assert.That(session.QuerySingle<int>("SELECT 123"), Is.EqualTo(123));
  }

  [Test]
  public async Task NativeTypesRoundTrip()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var id = Guid.NewGuid();
    await session.ExecuteCommandAsync(SampleTable);
    await session.ExecuteCommandAsync(SampleInsert, id, DateOnly.FromDateTime(Now), TimeOnly.FromDateTime(Now),
        Now, new byte[] { 1, 0, 3 }, true, 1.25, (decimal?)123.45m);
    var row = await session.QuerySingleAsync<Sample>("SELECT * FROM samples");
    CheckSample(row, id);
  }

  static void CheckSample(Sample row, Guid id)
  {
    Assert.That(row.Id, Is.EqualTo(id));
    Assert.That(row.Day, Is.EqualTo(DateOnly.FromDateTime(Now)));
    Assert.That(row.AtTime, Is.EqualTo(TimeOnly.FromDateTime(Now)));
    Assert.That(row.Instant, Is.EqualTo(Now));
    Assert.That(row.Payload, Is.EqualTo(new byte[] { 1, 0, 3 }));
    Assert.That(row.Flag, Is.True);
    Assert.That(row.Ratio, Is.EqualTo(1.25));
    Assert.That(row.Amount, Is.EqualTo(123.45m));
  }

  [Test]
  public void MappingErrorsDoNotSilentlyDefault()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    Assert.Throws<InvalidOperationException>(() => session.Query<int>("SELECT NULL"));
    Assert.Throws<InvalidOperationException>(() => session.Query<int>("SELECT 1, 2"));
    Assert.Throws<InvalidOperationException>(() => session.Query<int>("SELECT '123'"));
    Assert.Throws<OverflowException>(() => session.Query<byte>("SELECT 256"));
    Assert.Throws<InvalidOperationException>(() => session.Query<Customer>("SELECT 1 AS id, 1 AS balance"));
    Assert.Throws<InvalidOperationException>(() => session.Query<Customer>("SELECT 1 AS id, NULL AS name, 1 AS balance"));
    Assert.Throws<InvalidOperationException>(() => session.Query<Customer>(
        "SELECT 1 AS id, 2 AS ID, 1 AS balance, 'x' AS name"));
    Assert.That(session.QuerySingle<int>("SELECT 3"), Is.EqualTo(3));
  }

  // A Mapper query on a prepared statement starts a new execution, wherever native stepping left it.
  [Test]
  public void QueryOnAPreparedStatementStartsOverAfterNativeStepping()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    using var statement = session.Prepare("SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3");
    while (statement.Step())
    {
    }
    Assert.That(statement.Query<int>(), Is.EqualTo(new[] { 1, 2, 3 }));
    statement.Step();
    Assert.That(statement.QueryFirst<int>(), Is.EqualTo(1));
  }

  [Test]
  public async Task StreamingStopsAndResetsOnBreakAndCancellation()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    using var statement = session.Prepare("SELECT 1 UNION ALL SELECT 2");
    Assert.That(statement.Stream<int>().First(), Is.EqualTo(1));
    Assert.That(statement.Stream<int>().ToArray(), Is.EqualTo(new[] { 1, 2 }));
    using var cancel = new CancellationTokenSource();
    Assert.CatchAsync<OperationCanceledException>(async () =>
    {
      await foreach (var _ in statement.StreamAsync<int>().WithCancellation(cancel.Token))
        cancel.Cancel();
    });
    Assert.That(await statement.QueryAsync<int>(), Is.EqualTo(new[] { 1, 2 }));
    Assert.CatchAsync<OperationCanceledException>(async () => await session.QueryAsync<int>("SELECT 1", cancel.Token));
  }

  [Test]
  public async Task ResetCannotReplayAStreamingWrite([Values] bool useAsync)
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.Execute("CREATE TABLE counter(n INTEGER); INSERT INTO counter VALUES(0)");
    using var statement = session.Prepare("UPDATE counter SET n=n+1 RETURNING n");
    bool more;
    if (useAsync)
    {
      await using var rows = statement.StreamAsync<int>().GetAsyncEnumerator();
      Assert.That(await rows.MoveNextAsync(), Is.True);
      Assert.That(rows.Current, Is.EqualTo(1));
      session.Reset();
      more = await rows.MoveNextAsync();
    }
    else
    {
      using var rows = statement.Stream<int>().GetEnumerator();
      Assert.That(rows.MoveNext(), Is.True);
      Assert.That(rows.Current, Is.EqualTo(1));
      session.Reset();
      more = rows.MoveNext();
    }
    Assert.That(session.ExecuteScalar("SELECT n FROM counter"), Is.EqualTo(1));
    Assert.That(more, Is.False);
    Assert.That(statement.Stream<int>().Single(), Is.EqualTo(2));
  }

  [Test]
  public void BindingsAndColumnPositionsAreLocalToEachExecution()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    using var other = database.OpenSession();
    using var first = session.Prepare("SELECT 1 AS id, 'Alice' AS name, 12 AS balance UNION ALL SELECT 2, 'Bob', 15");
    using var rows = first.Stream<Customer>().GetEnumerator();
    Assert.That(rows.MoveNext(), Is.True);
    Assert.That(rows.Current, Is.EqualTo(new Customer(1, "Alice", 12m)));
    Assert.That(other.QuerySingle<Customer>("SELECT 25 AS balance, 'Cat' AS name, 3 AS id"),
        Is.EqualTo(new Customer(3, "Cat", 25m)));
    Assert.That(rows.MoveNext(), Is.True);
    Assert.That(rows.Current, Is.EqualTo(new Customer(2, "Bob", 15m)));
  }

  [Test]
  public void TypedNullAndFailedMappingLeavePreparedStatementReusable()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    Assert.That(session.QuerySingle<int?>("SELECT ?1", SqlArg.Null), Is.Null);
    using var statement = session.Prepare("SELECT ?1 AS value");
    statement.BindNull(1);
    Assert.Throws<InvalidOperationException>(() => statement.QuerySingle<long>());
    statement.Bind(1, 123L);
    Assert.That(statement.QuerySingle<long>(), Is.EqualTo(123));
  }

  [Test]
  public void WarmPreparedValueReadsDoNotAllocate()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.Execute("CREATE TABLE scores(id INTEGER PRIMARY KEY, points INTEGER)");
    session.Execute("INSERT INTO scores VALUES (1, 42)");
    using var statement = session.Prepare("SELECT id, points FROM scores WHERE id = ?1");
    statement.Bind(1, 1);
    var rows = new List<Score>(1);

    long Read()
    {
      long total = statement.QuerySingle<Score>().Points;
      foreach (var row in statement.Stream<Score>()) total += row.Points;
      total += statement.QueryInto(rows)[0].Points;
      return total;
    }

    for (int i = 0; i < 100; ++i) Read();
    // A native read snapshot can expire between executions. Check the steady state.
    long least = long.MaxValue;
    for (int sample = 0; sample < 3; ++sample)
    {
      long total = 0;
      var before = GC.GetAllocatedBytesForCurrentThread();
      for (int i = 0; i < 100; ++i) total += Read();
      least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
      Assert.That(total, Is.EqualTo(12_600));
    }
    Assert.That(least, Is.Zero);
  }

  [Test]
  public async Task ReusesTheCallersListAndInfersTheRowType()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    const string sql = "SELECT ?1 AS customer_id, 'Ada' AS name WHERE ?1 > 0";
    // Counter occurs only as the inferred element type of a derived list.
    var counts = new Counters();
    session.QueryInto("SELECT 1 AS total", counts);
    Assert.That(counts.Single().Total, Is.EqualTo(1));
    var rows = new List<Key>(8) { new(-1, null) };
    Assert.That(session.QueryInto(sql, rows, 2), Is.SameAs(rows));
    Assert.That(rows, Is.EqualTo(new[] { new Key(2, "Ada") }));
    Assert.That(await session.QueryIntoAsync(sql, rows, 0), Is.SameAs(rows));
    Assert.That(rows, Is.Empty);
    using var query = session.Prepare(sql);
    query.Bind(1, 3);
    Assert.That(query.QueryInto(rows), Is.SameAs(rows));
    Assert.That(await query.QueryIntoAsync(rows), Is.SameAs(rows));
    Assert.That(rows, Is.EqualTo(new[] { new Key(3, "Ada") }));
    Assert.That(rows.Capacity, Is.EqualTo(8));
    Assert.Throws<ArgumentNullException>(() => session.QueryInto<Key>(sql, null!, 1));
    using var cancel = new CancellationTokenSource();
    cancel.Cancel();
    Assert.CatchAsync<OperationCanceledException>(async () => await session.QueryIntoAsync(sql, rows, cancel.Token, 1));
    Assert.That(await session.QueryIntoAsync(sql, rows, CancellationToken.None, 4), Is.SameAs(rows));
    Assert.That(rows.Single().Id, Is.EqualTo(4));
  }

  [Test]
  public void ResolvesAliasesBeforeCheckingForCaseInsensitiveCollisions()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var ids = new AliasedIds { Id = 11, ID = 22 };
    var result = session.QuerySingle<AliasedIds>(
      "SELECT @second_id AS second_id, @first_id AS first_id", ids);
    Assert.That(result, Is.EqualTo(ids));
    Assert.That(session.QuerySingle<Excluded>("SELECT 1 AS Id, 57 AS Secret, 9 AS Score"),
      Is.EqualTo(new Excluded(1, -1, 9)));
    Assert.That(session.QuerySingle<Excluded>("SELECT 1 AS Id, 9 AS Score"),
      Is.EqualTo(new Excluded(1, -1, 9)));
  }

  [Test]
  public void UnsignedArgumentsUseCheckedIntegersAndByteArraysStayBlobs()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    Assert.That(session.QuerySingle<byte>("SELECT ?1", byte.MaxValue), Is.EqualTo(byte.MaxValue));
    Assert.That(session.QuerySingle<byte?>("SELECT ?1", (byte?)null), Is.Null);
    Assert.That(session.QuerySingle<ushort>("SELECT ?1", ushort.MaxValue), Is.EqualTo(ushort.MaxValue));
    Assert.That(session.QuerySingle<ushort?>("SELECT ?1", (ushort?)7), Is.EqualTo(7));
    Assert.That(session.QuerySingle<ulong>("SELECT ?1", (ulong)long.MaxValue), Is.EqualTo((ulong)long.MaxValue));
    Assert.That(session.QuerySingle<ulong?>("SELECT ?1", (ulong?)null), Is.Null);
    Assert.That(session.QuerySingle<uint>("SELECT ?1", uint.MaxValue), Is.EqualTo(uint.MaxValue));
    Assert.Throws<OverflowException>(() => session.QuerySingle<ulong>("SELECT ?1", ulong.MaxValue));
    Assert.Throws<OverflowException>(() => session.QuerySingle<ulong>("SELECT ?1", (ulong?)ulong.MaxValue));
    byte[] bytes = [1, 2];
    Assert.That(session.QuerySingle<bool>("SELECT 1 IN ?1", (IReadOnlyList<byte>)bytes), Is.True);
    Assert.That(session.QuerySingle<byte[]>("SELECT ?1", bytes), Is.EqualTo(bytes));
    Assert.That(session.QuerySingle<byte[]?>("SELECT ?1", (byte[]?)null), Is.Null);
  }

  [Test]
  public async Task CollectionOverloadsAcceptNullableElementsAndRespectTheTokenPosition()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    List<string?> names = ["a", null];
    IReadOnlyList<string?> view = names;
    Assert.That(session.QuerySingle<bool?>("SELECT 'x' IN ?1", names), Is.Null);
    Assert.That(session.QuerySingle<bool?>("SELECT 'a' IN ?1", view), Is.True);
    Assert.That(session.QuerySingle<bool>("SELECT 'a' IN ?1", new List<string> { "a" }), Is.True);
    Assert.That(session.QuerySingle<bool>("SELECT 1 IN ?1", new PrivateIds { 1, 2 }), Is.True);
    Assert.That(await session.QuerySingleAsync<bool>("SELECT 1 IN ?1", default, new[] { 1 }), Is.True);
    Assert.That(await session.QuerySingleAsync<bool>(parameters: new[] { 1 }, sql: "SELECT 1 IN ?1",
      cancellationToken: CancellationToken.None), Is.True);
    Assert.That(await session.QuerySingleAsync<bool>(arg1: new[] { 101 }, arg0: new ConverterTests.CustomerId(1),
      sql: "SELECT ?1 IN ?2", cancellationToken: default), Is.True);
    Assert.That(await session.QuerySingleAsync<int>("SELECT ?1", default, 7), Is.EqualTo(7));
    Assert.That(await session.QuerySingleAsync<int>("SELECT @Total", default, new Counter(8)), Is.EqualTo(8));
  }

  [Test]
  public async Task EmbeddedValidatesBeforeWritingAndConsumesInputsBeforeRefilling()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY, label TEXT); INSERT INTO t VALUES(1,'A'),(2,'B'),(3,'C')");
    var update = "UPDATE t SET label=?2 WHERE id=?1";
    Assert.Throws<ArgumentException>(() => session.ExecuteCommand(update, 1));
    Assert.ThrowsAsync<ArgumentException>(async () => await session.ExecuteCommandAsync(update, 1, "bad", 3));
    Assert.That(session.QuerySingle<string>("SELECT label FROM t WHERE id=1"), Is.EqualTo("A"));
    Assert.That(session.ExecuteCommand(update, 1, SqlArg.Null), Is.EqualTo(1));
    Assert.That(session.QuerySingle<string?>("SELECT label FROM t WHERE id=1"), Is.Null);
    const string label = "UPDATE t SET label=?1 WHERE id=1";
    Assert.That(await session.ExecuteCommandAsync(label, default, new ConverterTests.Name("saved")), Is.EqualTo(1));
    Assert.That(session.QuerySingle<string>("SELECT label FROM t WHERE id=1"), Is.EqualTo("saved"));
    var ids = new List<int> { 1, 2 };
    session.QueryInto("DELETE FROM t WHERE id NOT IN ?1 RETURNING id", ids, ids);
    Assert.That(ids, Is.EqualTo(new[] { 3 }));
    Assert.That(session.Query<int>("SELECT id FROM t ORDER BY id"), Is.EqualTo(new[] { 1, 2 }));
  }

  [Test]
  public void SessionQueriesDoNotKeepBindingsOrFailedExecutions()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var sql = "SELECT ?1"; // Exercise invalid argument counts with runtime SQL.
    Assert.That(session.QuerySingle<int?>(sql, 7), Is.EqualTo(7));
    Assert.Throws<ArgumentException>(() => session.QuerySingle<int?>(sql));
    Assert.Throws<ArgumentException>(() => session.QuerySingle<int>(sql, 8, 9));
    Assert.That(session.QuerySingle<int?>(sql, SqlArg.Null), Is.Null);
    Assert.Throws<InvalidOperationException>(() => session.QuerySingle<int>(sql, "hello"));
    Assert.That(session.QuerySingle<int>(sql, 42), Is.EqualTo(42));
    session.Dispose();
    Assert.Throws<ObjectDisposedException>(() => session.QuerySingle<int>(sql, 1));
  }

  [Test]
  public async Task ConcurrentStreamsDoNotShareMutableColumnPositions()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    using var other = database.OpenSession();
    using var first = session.Prepare("SELECT 1 AS id, 'Alice' AS name, 12 AS balance UNION ALL SELECT 2, 'Bob', 15");
    using var second = other.Prepare("SELECT 14 AS balance, 'Cat' AS name, 3 AS id");
    var stream = first.Stream<Customer>();
    var seen = 0;
    foreach (var row in stream)
    {
      ++seen;
      Assert.That(row.Id, Is.EqualTo(seen));
      await foreach (var nested in second.StreamAsync<Customer>())
        Assert.That(nested, Is.EqualTo(new Customer(3, "Cat", 14m)));
    }
    Assert.That(seen, Is.EqualTo(2));
    IEnumerable<Customer> viaInterface = stream;
    Assert.That(viaInterface.Count(), Is.EqualTo(2));
    IAsyncEnumerable<Customer> asyncInterface = first.StreamAsync<Customer>();
    await using var cursor = asyncInterface.GetAsyncEnumerator();
    Assert.That(await cursor.MoveNextAsync(), Is.True);
    Assert.That(cursor.Current, Is.SameAs(cursor.Current));
  }

  [Test]
  public async Task FailedAndCancelledStreamsReleaseTheStatement()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    using var statement = session.Prepare("SELECT 1 UNION ALL SELECT NULL");
    Assert.Throws<InvalidOperationException>(() =>
    {
      foreach (var _ in statement.Stream<int>()) { }
    });
    using var queryToken = new CancellationTokenSource();
    using var enumerationToken = new CancellationTokenSource();
    Assert.CatchAsync<OperationCanceledException>(async () =>
    {
      await foreach (var _ in statement.StreamAsync<int?>(queryToken.Token).WithCancellation(enumerationToken.Token))
        queryToken.Cancel();
    });
    Assert.That(statement.Query<int?>(), Is.EqualTo(new int?[] { 1, null }));
  }

  internal static async Task WithServer(Func<ZoneTreeSqlClientSession, Task> run)
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    var users = new ZoneTreeSqlUserList();
    users.Set(ZoneTreeSqlServerUser.Create("app", "secret", new Dictionary<string, ZoneTreeSqlRole> { ["shop"] = ZoneTreeSqlRole.Write }));
    var options = new ZoneTreeSqlServerOptions { Users = users };
    options.Databases["shop"] = database;
    options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
    await using var server = await ZoneTreeSqlServer.StartAsync(options);
    await using var client = await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions
    {
      Host = "127.0.0.1", Port = ((IPEndPoint)server.LocalEndPoints.Single()).Port,
      User = "app", Password = "secret", Database = "shop"
    });
    await using var session = await client.OpenSessionAsync();
    await run(session);
  }

  [Test]
  public Task ServerConsumesInputsBeforeRefillingTheDestination() => WithServer(async session =>
  {
    session.ExecuteCommand("CREATE TABLE t(id INTEGER PRIMARY KEY)");
    session.ExecuteCommand("INSERT INTO t VALUES (1),(2),(3)");
    var ids = new List<int> { 1, 2 };
    const string read = "SELECT id FROM t WHERE id IN @Ids ORDER BY id";
    await session.QueryIntoAsync(read, ids, new FilterIds(ids));
    Assert.That(ids, Is.EqualTo(new[] { 1, 2 }));
    session.QueryInto(read, ids, ids.AsReadOnly());
    Assert.That(ids, Is.EqualTo(new[] { 1, 2 }));
    await using (var statement = session.Prepare(read))
    {
      statement.BindList(1, ids);
      statement.QueryInto(ids);
      Assert.That(ids, Is.EqualTo(new[] { 1, 2 }));
      await statement.QueryIntoAsync(ids);
      Assert.That(ids, Is.EqualTo(new[] { 1, 2 }));
    }
    session.QueryInto("DELETE FROM t WHERE id NOT IN ?1 RETURNING id", ids, ids);
    Assert.That(ids, Is.EqualTo(new[] { 3 }));
    Assert.That(session.Query<int>("SELECT id FROM t ORDER BY id"), Is.EqualTo(new[] { 1, 2 }));
    await session.QueryIntoAsync(read, ids, ids);
    Assert.That(ids, Is.Empty);
  });

  [Test]
  public Task ServerValidatesPositionalArgumentsBeforeWrites() => WithServer(async session =>
  {
    session.ExecuteCommand("CREATE TABLE t(id INTEGER PRIMARY KEY, label TEXT)");
    session.ExecuteCommand("INSERT INTO t VALUES (1,'original')");
    var update = "UPDATE t SET label=?2 WHERE id=?1";
    Assert.Throws<ArgumentException>(() => session.ExecuteCommand(update, 1));
    Assert.ThrowsAsync<ArgumentException>(async () => await session.ExecuteCommandAsync(update, 1, "bad", 3));
    Assert.That(session.QuerySingle<string>("SELECT label FROM t"), Is.EqualTo("original"));
    Assert.That(session.ExecuteCommand(update, 1, SqlArg.Null), Is.EqualTo(1));
    Assert.That(session.QuerySingle<string?>("SELECT label FROM t"), Is.Null);
    var label = "UPDATE t SET label=?1 WHERE id=1";
    var saved = new ConverterTests.Name("saved");
    // Both overload shapes exist in the same compilation. A bare default must
    // never become an extra SQL NULL before the converted argument.
    await session.ExecuteCommandAsync(update, 1, saved);
    await session.ExecuteCommandAsync(label, default, saved);
    Assert.That(session.QuerySingle<string>("SELECT label FROM t"), Is.EqualTo("saved"));
    Assert.That(session.QuerySingle<int>("SELECT ?2 + ?2 /* ?3 */", SqlArg.Null, 7), Is.EqualTo(14));
    Assert.That(session.QuerySingle<int>("SELECT @id + @id", 4), Is.EqualTo(8));
    Assert.That(await session.QuerySingleAsync<bool>("SELECT 1 IN ?1", default, new[] { 1 }), Is.True);
    Assert.That(session.QuerySingle<ulong>("SELECT ?1", (ulong)long.MaxValue), Is.EqualTo((ulong)long.MaxValue));
  });

  [Test]
  public Task ServerReadsWritesPreparedStatementsAndEarlyClose() => WithServer(async session =>
  {
    session.ExecuteCommand(Create);
    var keys = new[] { new ConverterTests.CustomerId(1), new ConverterTests.CustomerId(3) };
    Assert.That(await session.QuerySingleAsync<bool>("SELECT 101 IN ?1", keys), Is.True);
    Assert.That(session.QuerySingle<bool>("SELECT 101 NOT IN ?1", Array.Empty<long>()), Is.True);
    var script = "SELECT 1; SELECT 2";
    Assert.Throws<Parsing.SqlSyntaxException>(() => session.Query<int>(script));
    Assert.That(session.QuerySingle<string>("SELECT 'a;b';"), Is.EqualTo("a;b"));
    await session.ExecuteCommandAsync(Insert, 1, "Alice", 25.75m);
    var row = await session.QuerySingleAsync<Customer>(Insert + " RETURNING *", 2, "Bob", 105.50m);
    Assert.That(row, Is.EqualTo(new Customer(2, "Bob", 105.50m)));
    Assert.That(session.Query<Customer>(Select, 100m).Single(), Is.EqualTo(row));
    var rows = new List<Customer>(4);
    Assert.That(await session.QueryIntoAsync(Select, rows, 100m), Is.SameAs(rows));
    Assert.That(rows.Single(), Is.EqualTo(row));
    Assert.That(session.QueryInto(Select, rows, 200m), Is.Empty);
    Assert.That(await session.QuerySingleAsync<int?>("SELECT ?1", 42), Is.EqualTo(42));
    var unbound = "SELECT ?1";
    Assert.ThrowsAsync<ArgumentException>(async () => await session.QuerySingleAsync<int?>(unbound));
    Assert.That(await session.QuerySingleAsync<int?>(unbound, SqlArg.Null), Is.Null);
    await using var statement = session.Prepare(Select);
    statement.Bind(1, 0m);
    await foreach (var customer in statement.StreamAsync<Customer>())
    {
      Assert.That(customer.Name, Is.EqualTo("Alice"));
      break;
    }
    Assert.Throws<InvalidOperationException>(() => statement.QuerySingle<Customer>());
    Assert.That(await statement.QueryAsync<Customer>(), Has.Count.EqualTo(2));
    statement.Bind(1, 100m);
    Assert.That(statement.QueryFirst<Customer>(), Is.EqualTo(row));
    using var cancel = new CancellationTokenSource();
    cancel.Cancel();
    Assert.CatchAsync<OperationCanceledException>(async () => await statement.QueryAsync<Customer>(cancel.Token));
    Assert.That(await statement.QuerySingleAsync<Customer>(), Is.EqualTo(row));

    session.FetchBytes = 128;
    await using var scan = session.Prepare("SELECT value FROM generate_series(1, 512)");
    long sum = 0;
    await foreach (var value in scan.StreamAsync<long>()) sum += value;
    Assert.That(sum, Is.EqualTo(512 * 513 / 2));
    foreach (var value in scan.Stream<long>())
    {
      Assert.That(value, Is.EqualTo(1));
      break;
    }
    Assert.That((await scan.QueryAsync<long>()).Count, Is.EqualTo(512));

    var id = Guid.NewGuid();
    await session.ExecuteCommandAsync(SampleTable);
    await session.ExecuteCommandAsync(SampleInsert, id, DateOnly.FromDateTime(Now), TimeOnly.FromDateTime(Now),
        Now, new byte[] { 1, 0, 3 }, true, 1.25, 123.45m);
    CheckSample(session.QuerySingle<Sample>("SELECT * FROM samples"), id);

    const string namedInsert = "INSERT INTO customers VALUES (@Id, @Name, @Balance)";
    var many = Enumerable.Range(3, 17).Select(i => new Customer(i, $"C{i}", i)).ToArray();
    Assert.That(await session.ExecuteManyAsync(namedInsert, many, batchSize: 4), Is.EqualTo(17));
    Assert.That(session.ExecuteMany("UPDATE customers SET balance = ?1 WHERE id = ?2",
      new[] { (300m, 3), (400m, 4) }, batchSize: 1), Is.EqualTo(2));
    var (all, none, tail) = await session.QueryMultipleAsync<Customer, int, (int, string)>(
      "SELECT * FROM customers ORDER BY id; SELECT 1 WHERE FALSE; SELECT @Id, @Name", many[0]);
    Assert.That(all.Count, Is.EqualTo(19));
    Assert.That(all[2].Balance, Is.EqualTo(300m));
    Assert.That(none, Is.Empty);
    Assert.That(tail.Single(), Is.EqualTo((3, "C3")));
    var (numbers, next) = session.QueryMultiple<int, (int, int)>(
      "SELECT value FROM generate_series(1, ?); SELECT ?1, ?", 512, 10);
    Assert.That(numbers, Is.EqualTo(Enumerable.Range(1, 512)));
    Assert.That(next.Single(), Is.EqualTo((512, 10)));
    Assert.Throws<InvalidOperationException>(() => session.QueryMultiple<int, int>(
      "SELECT 'bad' FROM generate_series(1, 512); SELECT 2"));
    await session.BeginTransactionAsync();
    Assert.CatchAsync<ZoneTreeSqlException>(async () => await session.ExecuteManyAsync(namedInsert,
      new[] { new Customer(30, "added", 3), many[0] }));
    await session.RollbackAsync();
    Assert.That(await session.QuerySingleAsync<int>("SELECT COUNT(*) FROM customers"), Is.EqualTo(19));
    Assert.CatchAsync<OperationCanceledException>(async () => await session.QueryMultipleAsync<int, int>(
      "SELECT 1; SELECT 2", cancel.Token));
    Assert.That(await session.QuerySingleAsync<(long, string)>(
      "SELECT id, name FROM customers WHERE id = @id", many[1]), Is.EqualTo((4L, "C4")));

    var typed = new ConverterTests.Account(new(200), new ConverterTests.Money(19.25m), new("Ada"));
    const string typedInsert = "INSERT INTO customers VALUES (@account_id, @Label, @Balance)";
    Assert.That(await session.ExecuteManyAsync(typedInsert, new[] { typed }), Is.EqualTo(1));
    var (accounts, ids) = await session.QueryMultipleAsync<ConverterTests.Account, ConverterTests.CustomerId>(
      "SELECT id AS account_id, balance, name AS label FROM customers WHERE id = ?1; SELECT ?1",
      CancellationToken.None, typed.Id);
    Assert.That(accounts.Single(), Is.EqualTo(typed with { Label = new ConverterTests.Name("ADA") }));
    Assert.That(ids.Single(), Is.EqualTo(typed.Id));
    Assert.That(session.QuerySingle<ConverterTests.Money>(
      "SELECT balance FROM customers WHERE id = ?1", typed.Id), Is.EqualTo(typed.Balance));
    Assert.That(await session.ExecuteCommandAsync(
      "UPDATE customers SET balance = ?1 WHERE id = ?2", typed.Balance, typed.Id), Is.EqualTo(1));
    Assert.Throws<FormatException>(() => session.QuerySingle<ConverterTests.Rank>("SELECT 0"));
    Assert.That(session.QuerySingle<int>("SELECT 1"), Is.EqualTo(1));
  });
}
