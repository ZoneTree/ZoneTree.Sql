using System.ComponentModel.DataAnnotations.Schema;
using ZoneTree.Sql.Mapper;

namespace ZoneTree.Sql.Mapper.Tests;

public class BindingTests
{
  public enum Key : uint { High = uint.MaxValue }
  public enum WideKey : ulong { High = ulong.MaxValue }
  public enum SmallKey : ushort { High = ushort.MaxValue }
  public record Item(int Id, string Name);
  public record Pair<T>(int Id, T Value);
  public record Letter(char? Value);

  const string Create = "CREATE TABLE t(id INTEGER PRIMARY KEY, label TEXT)";
  const string Seed = "INSERT INTO t VALUES (-1, 'keep'), (4294967295, 'change')";
  const string Update = "UPDATE t SET label = 'changed' WHERE id IN ?1 RETURNING id";

  static SqlArg Forward<T>(IReadOnlyList<T> values) => SqlArg.List(values);

  [Test]
  public void ExplicitEnumListsKeepTheirSignedness()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.ExecuteCommand(Create);
    session.ExecuteCommand(Seed);
    var keys = new[] { Key.High };
    Assert.That(session.QuerySingle<long>(Update, SqlArg.List(keys)), Is.EqualTo((long)uint.MaxValue));
    Assert.That(session.QuerySingle<string>("SELECT label FROM t WHERE id = -1"), Is.EqualTo("keep"));
    Assert.That(session.QuerySingle<long>(Update, keys), Is.EqualTo((long)uint.MaxValue));
    Assert.That(session.QuerySingle<long>(Update, SqlArg.List(keys.ToList())), Is.EqualTo((long)uint.MaxValue));
    Assert.That(session.QuerySingle<bool>("SELECT 65535 IN ?1", SqlArg.List(new[] { SmallKey.High })), Is.True);
    Assert.That(session.QuerySingle<bool?>("SELECT -1 IN ?1", SqlArg.List(new Key?[] { null, Key.High })), Is.Null);
    Assert.Throws<OverflowException>(() => SqlArg.List(new[] { WideKey.High }));
    Assert.Throws<OverflowException>(() => SqlArg.List(new WideKey?[] { WideKey.High }));
  }

  [Test]
  public void GenericNullableEnumListsKeepNullsAndCheckOverflow()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var keys = new Key?[] { Key.High, null };
    Assert.That(session.QuerySingle<bool>("SELECT 4294967295 IN ?1", SqlArg.List<Key?>(keys)), Is.True);
    Assert.That(session.QuerySingle<bool?>("SELECT -1 IN ?1", Forward(keys)), Is.Null);
    Assert.That(session.QuerySingle<bool>("SELECT 1 IN ?1", Forward(Array.Empty<Key?>())), Is.False);
    Assert.Throws<OverflowException>(() => Forward(new WideKey?[] { null, WideKey.High }));
    var numbers = new int?[] { 1, null };
    Assert.That(Forward(numbers).Source, Is.SameAs(numbers));
  }

  [Test]
  public void CharactersBindAsText()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    Assert.That(session.QuerySingle<string>("SELECT ?1", '1'), Is.EqualTo("1"));
    Assert.That(session.QuerySingle<string>("SELECT ?1", (char?)'ß'), Is.EqualTo("ß"));
    Assert.That(session.QuerySingle<string?>("SELECT CAST(?1 AS TEXT)", (char?)null), Is.Null);
    Assert.That(session.QuerySingle<string>("SELECT @Value", new Letter('x')), Is.EqualTo("x"));
    session.ExecuteCommand("CREATE TABLE letters(value TEXT)");
    session.ExecuteMany("INSERT INTO letters VALUES (?1)", new char?[] { 'a', null });
    Assert.That(session.Query<string?>("SELECT value FROM letters"), Is.EquivalentTo(new string?[] { "a", null }));
  }

  public record Base
  {
    [NotMapped] public virtual int Secret { get; init; }
    [Column("original")] public virtual int Code { get; init; }
  }
  public record Child : Base
  {
    public override int Secret { get; init; }
    public override int Code { get; init; }
  }
  public record Grandchild : Child
  {
    [Column("replacement")] public override int Code { get; init; }
  }
  public record Hiding : Base
  {
    public new int Secret { get; init; }
  }

  public class StoredKey
  {
    [Column("mapped")] public int Id { get; set; }
  }

  public sealed class HiddenKey : StoredKey
  {
    [NotMapped] public new int Id;
    public string? Label { get; init; }
  }

  [Test]
  public void HiddenFieldCannotRedirectPropertyReadsOrWrites()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.ExecuteCommand(Create);
    session.ExecuteCommand("INSERT INTO t VALUES (1, 'one'), (2, 'two')");
    var key = new HiddenKey { Id = 2 };
    ((StoredKey)key).Id = 1;
    Assert.That(session.ExecuteCommand("DELETE FROM t WHERE id = @mapped", key), Is.EqualTo(1));
    var row = session.QuerySingle<HiddenKey>("SELECT id AS mapped, label FROM t");
    Assert.That(((StoredKey)row).Id, Is.EqualTo(2));
    Assert.That(row.Id, Is.Zero);
    Assert.That(row.Label, Is.EqualTo("two"));
  }

  [Test]
  public void MappingAttributesFollowOverridesOnReadsAndWrites()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var child = new Child { Code = 6, Secret = 777 };
    const string sql = "SELECT @original AS original, 55 AS Code, 999 AS Secret";
    Assert.That(session.QuerySingle<Child>(sql, child), Is.EqualTo(new Child { Code = 6 }));
    Assert.That(session.QuerySingle<Grandchild>("SELECT 6 AS original, 7 AS replacement").Code, Is.EqualTo(7));
    Assert.That(session.QuerySingle<Hiding>("SELECT 6 AS original, 7 AS Secret").Secret, Is.EqualTo(7));
    session.ExecuteCommand(Create);
    var write = "INSERT INTO t VALUES (@Secret, 'bad')";
    Assert.Throws<ArgumentException>(() => session.ExecuteCommand(write, child));
    Assert.That(session.QuerySingle<int>("SELECT count(*) FROM t"), Is.Zero);
  }

  public readonly record struct Options([property: NotMapped] int Limit = 19,
    [property: NotMapped] string Label = "default")
  {
    public int Id { get; init; }
  }

  public readonly record struct OptionalSecret([property: NotMapped] string Secret = null!)
  {
    public int Id { get; init; }
    public bool Initialized { get; } = true;
  }

  [Test]
  public void IgnoringAllConstructorParametersKeepsStructDefaults()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var row = session.QuerySingle<Options>("SELECT 7 AS Id, 5 AS LimitValue");
    Assert.That(row, Is.EqualTo(new Options(19, "default") { Id = 7 }));
    var secret = session.QuerySingle<OptionalSecret>("SELECT 8 AS Id");
    Assert.That(secret, Is.EqualTo(new OptionalSecret(null!) { Id = 8 }));
    Assert.That(secret.Initialized, Is.True);
  }

  const string Nested = """SELECT (SELECT "@id" FROM (SELECT @id)) FROM (SELECT 99 AS "@id")""";
  const string Bare = """SELECT (SELECT "?" FROM (SELECT ?)) FROM (SELECT 99 AS "?")""";

  [Test]
  public async Task ScriptParametersKeepTheirOriginalColumnNamesAndGlobalSlots()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var (first, last) = session.QueryMultiple<int, int>(Nested + "; SELECT ?1", 22);
    Assert.That(first.Single(), Is.EqualTo(22));
    Assert.That(last.Single(), Is.EqualTo(22));
    var (a, b, c) = await session.QueryMultipleAsync<int, int, (int, int, int)>(
      Nested + "; " + Bare + "; SELECT ?, ?1, @id", 22, 33, 44);
    Assert.That(a.Single(), Is.EqualTo(22));
    Assert.That(b.Single(), Is.EqualTo(33));
    Assert.That(c.Single(), Is.EqualTo((44, 22, 22)));
    var (left, right) = session.QueryMultiple<int, int>("SELECT ?; SELECT ? + ?1", 2, 3);
    Assert.That(left.Single(), Is.EqualTo(2));
    Assert.That(right.Single(), Is.EqualTo(5));
  }

  [Test]
  public Task ServerUsesTheSameCollectionCharacterAndScriptBindings() => MapperTests.WithServer(async session =>
  {
    session.ExecuteCommand(Create);
    session.ExecuteCommand(Seed);
    Assert.That(await session.QuerySingleAsync<long>(Update, SqlArg.List(new[] { Key.High })), Is.EqualTo((long)uint.MaxValue));
    Assert.That(await session.QuerySingleAsync<long>(Update, Forward(new Key?[] { Key.High, null })), Is.EqualTo((long)uint.MaxValue));
    Assert.That(session.QuerySingle<string>("SELECT label FROM t WHERE id = -1"), Is.EqualTo("keep"));
    Assert.That(session.QuerySingle<string>("SELECT ?1", '1'), Is.EqualTo("1"));
    var (first, last) = await session.QueryMultipleAsync<int, int>(Nested + "; " + Bare, 22, 33);
    Assert.That(first.Single(), Is.EqualTo(22));
    Assert.That(last.Single(), Is.EqualTo(33));
  });

  public class ParentKey
  {
    public virtual int Id { get; init; }
  }

  public sealed class TenantKey : ParentKey
  {
    [Column("tenant_id")] public override int Id { get; init; }
    [Column("Id")] public int LocalId { get; init; }
  }

  const string InsertParent = "INSERT INTO t VALUES (@Id, 'parent')";
  const string InsertLocal = "INSERT INTO t VALUES (2, 'local')";
  const string SelectKey = "SELECT 1 AS tenant_id, 2 AS Id";
  const string DeleteKey = "DELETE FROM t WHERE id = @Id";

  public sealed class Span : ParentKey
  {
    [Column("trace_id")] public override int Id { get; init; }
    [Column("Id")] public int LocalId { get; init; }
  }

  public sealed record ReadOnlySpan<T>(int Id);

  [Test]
  public void OnlyRealSqlArgBuffersBypassModelBinding()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.ExecuteCommand(Create);
    session.ExecuteCommand(InsertParent, new ParentKey { Id = 1 });
    session.ExecuteCommand(InsertLocal);
    Func<string, Span, long> delete = (sql, key) => session.ExecuteCommand(sql, key);
    Assert.That(delete(DeleteKey, new Span { Id = 1, LocalId = 2 }), Is.EqualTo(1));
    Assert.That(session.QuerySingle<int>("SELECT id FROM t"), Is.EqualTo(1));
    Assert.That(session.QuerySingle<int>("SELECT @Id", new ReadOnlySpan<SqlArg>(7)), Is.EqualTo(7));

    SqlArg[] args = [1, 2];
    System.Span<SqlArg> buffer = args;
    System.ReadOnlySpan<SqlArg> view = buffer;
    const string sum = "SELECT ?1 + ?2";
    Assert.That(session.QuerySingle<int>(sum, args), Is.EqualTo(3));
    Assert.That(session.QuerySingle<int>(sum, buffer), Is.EqualTo(3));
    Assert.That(session.QuerySingle<int>(sum, view), Is.EqualTo(3));
  }

  public sealed record ImplicitKey(int Id)
  {
    public static implicit operator ImplicitKey(int id) => new(id + 100);
  }

  public sealed record ExternalId(int Id)
  {
    public static implicit operator SqlArg(ExternalId key) => key.Id + 100;
  }

  public record DomainKey(int Id)
  {
    public static implicit operator SqlArg(DomainKey key) => key.Id + 100;
  }

  public sealed record DerivedKey(int Id) : DomainKey(Id)
  {
    public static explicit operator SqlArg(DerivedKey key) => key.Id + 200;
  }

  [Test]
  public void MapperUsesTheImplicitOperatorEvenWhenAnExplicitOneIsMoreSpecific()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var key = new DerivedKey(2);
    SqlArg expected = key;
    Assert.That(session.QuerySingle<long>("SELECT ?1", key), Is.EqualTo(expected.Value.Int64));
    session.ExecuteCommand("CREATE TABLE saved(id INTEGER)");
    const string sql = "INSERT INTO saved VALUES (@Id)";
    session.ExecuteCommand(sql, key);
    session.ExecuteMany(sql, new[] { key });
    session.ExecuteMany("INSERT INTO saved VALUES (@Value)", new[] { new Pair<DerivedKey>(1, key) });
    Assert.That(session.Query<int>("SELECT id FROM saved"), Is.EqualTo(new[] { 102, 102, 102 }));
  }

  [Test]
  public Task ServerConversionsAlsoUseTheImplicitOperator() => MapperTests.WithServer(async session =>
  {
    var key = new DerivedKey(2);
    session.ExecuteCommand("CREATE TABLE saved(id INTEGER)");
    const string sql = "INSERT INTO saved VALUES (@Id)";
    await session.ExecuteCommandAsync(sql, key);
    await session.ExecuteManyAsync(sql, new[] { key });
    Assert.That(session.Query<int>("SELECT id FROM saved"), Is.EqualTo(new[] { 102, 102 }));
  });

  [Test]
  public void SingleAndBatchUseTheSameSqlArgConversion()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.ExecuteCommand("CREATE TABLE saved(id INTEGER)");
    var key = new ExternalId(2);
    const string sql = "INSERT INTO saved VALUES (@Id)";
    session.ExecuteCommand(sql, key);
    session.ExecuteMany(sql, new[] { key });
    Assert.That(session.Query<int>("SELECT id FROM saved ORDER BY rowid"), Is.EqualTo(new[] { 102, 102 }));
  }

  [Test]
  public Task ServerBatchesUseSqlArgConversionsForRowsAndMembers() => MapperTests.WithServer(async session =>
  {
    session.ExecuteCommand("CREATE TABLE saved(id INTEGER)");
    var key = new ExternalId(2);
    await session.ExecuteManyAsync("INSERT INTO saved VALUES (@Id)", new[] { key });
    await session.ExecuteManyAsync("INSERT INTO saved VALUES (@Value)", new[] { new Pair<ExternalId>(1, key) });
    Assert.That(session.Query<int>("SELECT id FROM saved ORDER BY rowid"), Is.EqualTo(new[] { 102, 102 }));
  });

  public sealed class ScalarKey : ParentKey
  {
    public static implicit operator SqlArg(ScalarKey? key) => key == null ? SqlArg.Null : key.Id + 100;
  }

  sealed class PrivateKey : ParentKey
  {
    public static implicit operator SqlArg(PrivateKey? key) => key == null ? SqlArg.Null : key.Id + 200;
  }

  public sealed record AlternativeKey(int Id)
  {
    public static implicit operator AlternativeKey(ParentKey key) => new(key.Id + 100);
  }

  [Test]
  public async Task PrivateScalarConversionDoesNotCompeteWithBaseOverloads()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var key = new PrivateKey { Id = 2 };
    Assert.That(session.QuerySingle<int>("SELECT @Id", new AlternativeKey(3)), Is.EqualTo(3));
    Assert.That(session.QuerySingle<int>("SELECT @Id", new ParentKey { Id = 1 }), Is.EqualTo(1));
    Assert.That(session.QuerySingle<int>("SELECT ?1", key), Is.EqualTo(202));
    Assert.That(await session.QuerySingleAsync<int>("SELECT @Id", new ParentKey { Id = 1 }), Is.EqualTo(1));
    Assert.That(await session.QuerySingleAsync<int>("SELECT ?1", default, key), Is.EqualTo(202));
    Assert.That(await session.QuerySingleAsync<int?>("SELECT ?1", (PrivateKey?)null), Is.Null);
  }

  [Test]
  public void OneElementValueTuplesRoundTrip()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var row = ValueTuple.Create(42);
    Assert.That(session.QuerySingle<ValueTuple<int>>("SELECT ?1", row), Is.EqualTo(row));
    Assert.That(session.QuerySingle<ValueTuple<int?>>("SELECT NULL").Item1, Is.Null);
    session.ExecuteCommand("CREATE TABLE t(id INTEGER)");
    session.ExecuteMany("INSERT INTO t VALUES (?1)", new[] { row });
    Assert.That(session.QuerySingle<int>("SELECT id FROM t"), Is.EqualTo(42));
  }

  [Test]
  public async Task NamedModelConversionsDoNotCaptureOrdinaryArguments()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    int number = 4;
    ImplicitKey model = number;
    Assert.That(session.QuerySingle<int>("SELECT @Id", model), Is.EqualTo(104));
    Assert.That(session.QuerySingle<int>("SELECT ?1", number), Is.EqualTo(4));
    Assert.That(await session.QuerySingleAsync<int>("SELECT @Id", model), Is.EqualTo(104));
    Assert.That(await session.QuerySingleAsync<int>("SELECT ?1", default, number), Is.EqualTo(4));
    Assert.That(await session.QueryFirstAsync<int>("SELECT @Id", default, model), Is.EqualTo(104));
    Assert.That(await session.QueryFirstAsync<int>("SELECT ?1", number), Is.EqualTo(4));
  }

  [Test]
  public void UserDefinedSqlArgConversionSurvivesABaseModelOverload()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    Assert.That(session.QuerySingle<int>("SELECT @Id", new ParentKey { Id = 1 }), Is.EqualTo(1));
    Assert.That(session.QuerySingle<int>("SELECT ?1", new ScalarKey { Id = 2 }), Is.EqualTo(102));
    Assert.That(session.QuerySingle<int?>("SELECT ?1", (ScalarKey?)null), Is.Null);
  }

  public record RemainingKey(int Id);

  [Test]
  public async Task ProjectedReceiverResolvesTheDerivedBinderAndResultReader()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.ExecuteCommand(Create);
    // Keep the derived async overload and reader exclusive to the projected receiver.
    await session.ExecuteCommandAsync(InsertParent, new ParentKey { Id = 1 });
    session.ExecuteCommand(InsertLocal);
    var keys = session.Query<TenantKey>(SelectKey);
    foreach (var (db, key) in keys.Select(key => (session, key)))
    {
      Assert.That(await db.ExecuteCommandAsync(DeleteKey, key), Is.EqualTo(1));
      Assert.That(db.QuerySingle<RemainingKey>("SELECT id FROM t").Id, Is.EqualTo(1));
    }
    Assert.That(session.QuerySingle<int>("SELECT id FROM t"), Is.EqualTo(1));
  }

  public record BatchKey(int Id);
  public sealed record LocalKey(int Id) : BatchKey(Id);

  [Test]
  public async Task BatchSpreadsUseTheCommonRowTypeSelectedByTheCompiler()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.ExecuteCommand(Create);
    const string sql = "INSERT INTO t VALUES (?1, 'number')";
    long[] numbers = [2, 3];
    Assert.That(session.ExecuteMany(sql, [1, ..numbers]), Is.EqualTo(3));
    BatchKey[] keys = [new(5)];
    Assert.That(await session.ExecuteManyAsync(InsertParent, [new LocalKey(4), ..keys]), Is.EqualTo(2));
    var more = session.Query<Item>("SELECT 6 AS Id, 'six' AS Name");
    Assert.That(session.ExecuteMany("INSERT INTO t VALUES (@Id, @Name)", [..more]), Is.EqualTo(1));
    Assert.That(session.Query<int>("SELECT id FROM t ORDER BY id"), Is.EqualTo(new[] { 1, 2, 3, 4, 5, 6 }));
  }

  [Test]
  public void IndexedResultUsesDerivedBinderEvenWhenBaseOverloadExists()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.ExecuteCommand(Create);
    session.ExecuteCommand(InsertParent, new ParentKey { Id = 1 });
    session.ExecuteCommand(InsertLocal);
    var keys = session.Query<TenantKey>(SelectKey);
    Assert.That(session.ExecuteCommand(DeleteKey, keys[0]), Is.EqualTo(1));
    Assert.That(session.QuerySingle<int>("SELECT id FROM t"), Is.EqualTo(1));
  }

  [Test]
  public Task ServerLinqResultUsesDerivedBinderEvenWhenBaseOverloadExists() => MapperTests.WithServer(async session =>
  {
    session.ExecuteCommand(Create);
    session.ExecuteCommand(InsertParent, new ParentKey { Id = 1 });
    session.ExecuteCommand(InsertLocal);
    var keys = await session.QueryAsync<TenantKey>(SelectKey);
    Assert.That(session.ExecuteCommand(DeleteKey, keys.Single()), Is.EqualTo(1));
    Assert.That(session.QuerySingle<int>("SELECT id FROM t"), Is.EqualTo(1));
  });

  [Test]
  public async Task InferredResultsCanSupplyOtherMapperCalls()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.ExecuteCommand(Create);
    const string insert = "INSERT INTO t VALUES (@Id, @Name)";
    var rows = session.Query<Item>("SELECT 1 AS Id, 'Ada' AS Name");
    session.ExecuteMany(insert, rows);
    var row = await session.QuerySingleAsync<Item>("SELECT 2 AS Id, 'Ben' AS Name").ConfigureAwait(false);
    session.ExecuteCommand(insert, row);
    var ids = session.Query<int>("SELECT id FROM t");
    Assert.That(session.QuerySingle<int>("SELECT count(*) FROM t WHERE id IN ?1", ids), Is.EqualTo(2));
    var key = session.QuerySingle<ConverterTests.CustomerId>("SELECT 103");
    session.ExecuteCommand("INSERT INTO t VALUES (?1, 'Cat')", key);
    var (first, second) = await session.QueryMultipleAsync<int, int>("SELECT 1; SELECT 103");
    Assert.That(session.QuerySingle<string>("SELECT label FROM t WHERE id IN ?1 AND id NOT IN ?2", second, first), Is.EqualTo("Cat"));
    var more = session.Query<Item>("SELECT 4 AS Id, 'Dee' AS Name");
    foreach (var item in more) session.ExecuteCommand(insert, item);
    session.ExecuteMany(insert, session.Query<Item>("SELECT 5 AS Id, 'Eve' AS Name").ToArray());
    var results = session.QueryMultiple<int, int>("SELECT 4; SELECT 5");
    var combined = session.QueryInto("SELECT id FROM t WHERE id BETWEEN 4 AND 5", results.Item1);
    Assert.That(session.QuerySingle<int>("SELECT count(*) FROM t WHERE id IN ?1", combined), Is.EqualTo(2));
    Assert.That(session.QuerySingle<bool>("SELECT ?1 IN ?2", (more[0].Id, combined)), Is.True);
  }

  [Test]
  public void NullableTupleAndGenericArgumentsPreserveNullElements()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var pair = new Pair<string?>(5, null);
    Assert.That(session.QuerySingle<Pair<string?>>("SELECT @Id AS Id, @Value AS Value", pair), Is.EqualTo(pair));
    var tuple = (Name: (string?)null, Id: 2);
    Assert.That(session.QuerySingle<int>("SELECT ?2", tuple), Is.EqualTo(2));
    Assert.That(session.QuerySingle<int>("SELECT ?2", ("text", 3)), Is.EqualTo(3));
    var names = new List<string?> { "a", null };
    Assert.That(session.QuerySingle<bool?>("SELECT ?1 IN ?2", ("x", names)), Is.Null);
    Assert.That(session.QuerySingle<bool?>("SELECT ?1 IN ?2", ("x", names.ToArray())), Is.Null);
    Assert.That(session.QuerySingle<bool?>("SELECT ?1 IN ?2", ("x", (IReadOnlyList<string?>)names)), Is.Null);
  }
}
