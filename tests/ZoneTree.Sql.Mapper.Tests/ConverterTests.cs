using System.ComponentModel.DataAnnotations.Schema;
using ZoneTree.Sql.Mapper;

namespace ZoneTree.Sql.Mapper.Tests;

public sealed class ConverterTests
{
  public readonly record struct CustomerId(long Value) : ISqlConverter<CustomerId, long>
  {
    public static CustomerId FromSql(long value) => new(value - 100);
    public static long ToSql(CustomerId value) => checked(value.Value + 100);
  }

  public readonly record struct Money(decimal Amount) : ISqlConverter<Money, decimal>
  {
    static Money ISqlConverter<Money, decimal>.FromSql(decimal value) => new(value);
    static decimal ISqlConverter<Money, decimal>.ToSql(Money value) => value.Amount;
  }

  public sealed record Name(string Value) : ISqlConverter<Name, string>
  {
    public static Name FromSql(string value) => new(value.ToUpperInvariant());
    public static string ToSql(Name value) => value.Value;
  }

  public readonly record struct Rank(byte Value) : ISqlConverter<Rank, byte>
  {
    public static Rank FromSql(byte value) => value == 0 ? throw new FormatException() : new(value);
    public static byte ToSql(Rank value) => value.Value == 0 ? throw new FormatException() : value.Value;
  }

  public sealed class InvalidName : ISqlConverter<InvalidName, string>
  {
    public static InvalidName FromSql(string value) => null!;
    public static string ToSql(InvalidName value) => null!;
  }

  public record Account([property: Column("account_id")] CustomerId Id, Money? Balance, Name? Label);
  public sealed class Profile
  {
    public required CustomerId Id { get; init; }
    public Name? Label { get; init; }
    public Rank? Priority { get; set; }
  }

  public sealed record Ids(IReadOnlyList<CustomerId?> Keys);

  public readonly record struct Token<T>(int Key, T? Tag) : ISqlConverter<Token<T>, int>
  {
    public static Token<T> FromSql(int value) => new(value, default);
    public static int ToSql(Token<T> value) => value.Key;
  }

  public record Filter(Token<string?> Id, Token<string?>[] Keys);
  public record Entry(Token<string?> Id);

  public readonly record struct DomainKey(int Id) : ISqlConverter<DomainKey, int>
  {
    public static implicit operator DomainKey(int id) => new(id);
    public static DomainKey FromSql(int value) => new(value - 100);
    public static int ToSql(DomainKey key) => key.Id + 100;
  }

  [Test]
  public async Task ImplicitDomainConversionDoesNotChangeNativeScalarBinding()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    int number = 1;
    DomainKey domain = number;
    Assert.That(session.QuerySingle<int>("SELECT ?1", domain), Is.EqualTo(101));
    Assert.That(session.QuerySingle<int>("SELECT ?1", number), Is.EqualTo(1));
    const string pair = "SELECT ?1, ?2";
    Assert.That(session.QuerySingle<(int, int)>(pair, number, domain), Is.EqualTo((1, 101)));
    Assert.That(session.QuerySingle<(int, int)>(pair, domain, number), Is.EqualTo((101, 1)));
    Assert.That(session.QuerySingle<(int, int)>(pair, number, number), Is.EqualTo((1, 1)));
    Assert.That(await session.QuerySingleAsync<int>("SELECT ?1", default, domain), Is.EqualTo(101));
    Assert.That(await session.QuerySingleAsync<int>("SELECT ?1", default, number), Is.EqualTo(1));
    Assert.That(session.QuerySingle<int>("SELECT ?1", (SqlArg)number), Is.EqualTo(1));
  }

  public record Tagged<T>(int Id)
  {
    public enum Status { None, Active }
  }

  [Test]
  public void NestedTupleNamesShareOneModelAndConverterSignature()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var left = new Tagged<(int Left, string? Right)>(1);
    var start = new Tagged<(int Start, string? End)>(2);
    Assert.That(session.QuerySingle<int>("SELECT @Id", left), Is.EqualTo(1));
    Assert.That(session.QuerySingle<int>("SELECT @Id", start), Is.EqualTo(2));
    var first = new Token<(int Left, int Right)[]>(3, null);
    var second = new Token<(int Start, int End)[]>(4, null);
    Assert.That(session.QuerySingle<int>("SELECT ?1", first), Is.EqualTo(3));
    Assert.That(session.QuerySingle<int>("SELECT ?1", second), Is.EqualTo(4));
    var status = session.QuerySingle<Tagged<(int Left, int Right)>.Status>("SELECT 1");
    Assert.That(session.QuerySingle<Tagged<(int Start, int End)>.Status>("SELECT 1"), Is.EqualTo(status));
  }

  [Test]
  public void GenericConvertersShareOverloadsAcrossNestedNullability()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var key = new Token<string?>(5, null);
    var other = new Token<string>(6, "tag");
    Assert.That(session.QuerySingle<Token<string?>>("SELECT ?1", key), Is.EqualTo(key));
    Assert.That(session.QuerySingle<Token<string>>("SELECT ?1", other).Key, Is.EqualTo(6));
    Assert.That(session.QuerySingle<bool>("SELECT 5 IN ?1", new[] { key }), Is.True);
    Assert.That(session.QuerySingle<bool>("SELECT 6 IN ?1", new[] { other }), Is.True);
    Assert.That(session.QuerySingle<bool>("SELECT @Id IN @Keys", new Filter(key, [key])), Is.True);
    Assert.That(session.QuerySingle<Entry>("SELECT 5 AS Id").Id, Is.EqualTo(key));
  }

  [Test]
  public async Task CollectionParametersWorkForNamedPositionalTupleAndBatchInputs()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.Execute("CREATE TABLE t(id INTEGER PRIMARY KEY); INSERT INTO t VALUES(101),(102),(103)");
    var ids = new[] { new CustomerId(1), new CustomerId(3) };
    Assert.That(session.Query<CustomerId>("SELECT id FROM t WHERE id IN ?1 ORDER BY id", ids), Is.EqualTo(ids));
    var input = new Ids([new CustomerId(1), null]);
    Assert.That(session.QuerySingle<CustomerId>("SELECT id FROM t WHERE id IN @Keys", input), Is.EqualTo(ids[0]));
    Assert.That(await session.QuerySingleAsync<int>("SELECT count(*) FROM t WHERE id IN ?1 AND id > ?2", ids, 102), Is.EqualTo(1));
    Assert.That(session.QuerySingle<bool>("SELECT ?1 IN ?2", (new CustomerId(1), ids)), Is.True);
    Assert.That(session.QuerySingle<bool?>("SELECT 'Ada' IN ?1", new Name?[] { null, new("Bob") }), Is.Null);
    Assert.That(session.QuerySingle<bool>("SELECT 1 IN ?1", SqlArg.List(new byte[] { 1, 2 })), Is.True);
    Assert.That(session.QuerySingle<bool>("SELECT ?1 IN ?2", new byte[] { 1 }, new byte[][] { [1], [2] }), Is.True);
    var (first, last) = session.QueryMultiple<int, int>("SELECT id FROM t WHERE id IN ?1; SELECT id FROM t WHERE id NOT IN ?1", new long[] { 102 });
    Assert.That(first, Is.EqualTo(new[] { 102 }));
    Assert.That(last, Is.EquivalentTo(new[] { 101, 103 }));
    Assert.That(session.ExecuteMany("DELETE FROM t WHERE id IN @Keys", new[] { input, new Ids([ids[1]]) }), Is.EqualTo(2));
    Assert.That(session.QuerySingle<int>("SELECT count(*) FROM t WHERE id IN ?1", new List<int> { 102 }), Is.EqualTo(1));
  }

  [Test]
  public async Task ConvertsScalarsAndMixedArguments()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var id = new CustomerId(7);
    var amount = new Money(12.50m);
    Assert.That(session.QuerySingle<long>("SELECT ?1", id), Is.EqualTo(107L));
    Assert.That(session.QuerySingle<CustomerId>("SELECT 107"), Is.EqualTo(id));
    var result = session.QuerySingle<(CustomerId, int, Money)>("SELECT ?1, ?2, ?3", id, 42, amount);
    Assert.That(result, Is.EqualTo((id, 42, amount)));
    Assert.That(await session.QueryFirstAsync<Money>("SELECT ?1", CancellationToken.None, amount), Is.EqualTo(amount));
    var (first, last) = await session.QueryMultipleAsync<CustomerId, Money>("SELECT ?; SELECT ?", id, amount);
    Assert.That(first.Single(), Is.EqualTo(id));
    Assert.That(last.Single(), Is.EqualTo(amount));
    var rows = new List<CustomerId>();
    Assert.That(await session.QueryIntoAsync("SELECT ?1", rows, CancellationToken.None, id), Is.SameAs(rows));
    Assert.That(rows.Single(), Is.EqualTo(id));
    Assert.That(session.QueryFirstOrDefault<CustomerId?>("SELECT ?1 WHERE FALSE", id), Is.Null);
    using var statement = session.Prepare("SELECT 107 UNION ALL SELECT 108");
    Assert.That(statement.Stream<CustomerId>().ToArray(), Is.EqualTo(new[] { id, new CustomerId(8) }));
  }

  [Test]
  public async Task ConvertsNamedModelsTuplesAndBatchRows()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.ExecuteCommand("CREATE TABLE a(account_id INTEGER PRIMARY KEY, label TEXT, balance DECIMAL)");
    var ada = new Account(new(1), new Money(10.75m), new Name("Ada"));
    var nil = new Account(new(2), null, null);
    const string insert = "INSERT INTO a VALUES (@account_id, @Label, @Balance)";
    Assert.That(await session.ExecuteManyAsync(insert, new[] { ada, nil }), Is.EqualTo(2));
    Assert.That(session.QuerySingle<int>("SELECT account_id FROM a WHERE label = ?1", "Ada"), Is.EqualTo(101));
    Assert.That(session.QuerySingle<Account>("SELECT * FROM a WHERE account_id = @account_id", ada),
      Is.EqualTo(ada with { Label = new Name("ADA") }));
    Assert.That(session.QuerySingle<Account>("SELECT * FROM a WHERE account_id = ?1", nil.Id), Is.EqualTo(nil));
    var profile = new Profile { Id = ada.Id, Label = ada.Label, Priority = new Rank(3) };
    var copy = session.QuerySingle<Profile>("SELECT @Id AS id, @Label AS label, @Priority AS priority", profile);
    Assert.That(copy.Id, Is.EqualTo(ada.Id));
    Assert.That(copy.Label, Is.EqualTo(new Name("ADA")));
    Assert.That(copy.Priority, Is.EqualTo(new Rank(3)));
    Assert.That(session.ExecuteMany("UPDATE a SET balance = ?1 WHERE account_id = ?2",
      new[] { (new Money(5m), ada.Id) }), Is.EqualTo(1));
    Assert.That(session.QuerySingle<Money>("SELECT balance FROM a WHERE account_id = ?1", ada.Id), Is.EqualTo(new Money(5m)));
    Assert.That(session.ExecuteMany("DELETE FROM a WHERE account_id = ?1", new[] { ada.Id, nil.Id }), Is.EqualTo(2));
    Assert.That(session.ExecuteCommand("INSERT INTO a VALUES (?1, ?2, ?3)", ada.Id, "test", ada.Balance), Is.EqualTo(1));
  }

  [Test]
  public void NullsBypassConvertersAndFailuresReleaseStatements()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    CustomerId? key = null;
    Assert.That(session.QuerySingle<CustomerId?>("SELECT ?1", key), Is.Null);
    key = new CustomerId(5);
    Assert.That(session.QuerySingle<long>("SELECT ?1", key), Is.EqualTo(105));
    Assert.That(session.QuerySingle<Name?>("SELECT CAST(?1 AS TEXT)", (Name?)null), Is.Null);
    Assert.Throws<InvalidOperationException>(() => session.QuerySingle<InvalidName>("SELECT 'invalid'"));
    Assert.Throws<InvalidOperationException>(() => session.QuerySingle<string>("SELECT ?1", new InvalidName()));
    Assert.Throws<InvalidOperationException>(() => session.QuerySingle<CustomerId>("SELECT NULL"));
    Assert.Throws<InvalidOperationException>(() => session.QuerySingle<CustomerId>("SELECT '107'"));
    Assert.Throws<OverflowException>(() => session.QuerySingle<Rank>("SELECT 256"));
    Assert.Throws<FormatException>(() => session.QuerySingle<Rank>("SELECT ?1", 0));
    Assert.Throws<FormatException>(() => session.QuerySingle<int>("SELECT ?1", new Rank(0)));
    var invalid = new Profile { Id = new(3), Priority = new Rank(0) };
    Assert.Throws<FormatException>(() => session.QuerySingle<int>("SELECT @Priority", invalid));
    invalid.Priority = new Rank(2);
    Assert.That(session.QuerySingle<Rank>("SELECT @Priority", invalid), Is.EqualTo(new Rank(2)));
    using var query = session.Prepare("SELECT ?1");
    query.Bind(1, 0);
    Assert.Throws<FormatException>(() => query.QuerySingle<Rank>());
    query.Bind(1, 4);
    Assert.That(query.QuerySingle<Rank>(), Is.EqualTo(new Rank(4)));
  }

  [Test]
  public void WarmConvertedValueReadsDoNotAllocate()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    const string sql = "SELECT ?1, ?2";
    using var query = session.Prepare(sql);
    var id = new CustomerId(7);
    var rank = new Rank(3);
    query.Bind(1, CustomerId.ToSql(id));
    query.Bind(2, Rank.ToSql(rank));

    long Read()
    {
      var (key, value) = query.QuerySingle<(CustomerId, Rank)>();
      var (other, number) = session.QuerySingle<(CustomerId, Rank)>(sql, id, rank);
      return key.Value + value.Value + other.Value + number.Value;
    }

    for (int i = 0; i < 100; ++i) Read();
    long least = long.MaxValue;
    for (int sample = 0; sample < 3; ++sample)
    {
      long total = 0;
      long before = GC.GetAllocatedBytesForCurrentThread();
      for (int i = 0; i < 100; ++i) total += Read();
      least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
      Assert.That(total, Is.EqualTo(2_000));
    }
    Assert.That(least, Is.Zero);
  }
}
