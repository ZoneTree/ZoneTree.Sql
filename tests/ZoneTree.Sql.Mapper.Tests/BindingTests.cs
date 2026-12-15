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

  [Test]
  public void IgnoringAllConstructorParametersKeepsStructDefaults()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    var row = session.QuerySingle<Options>("SELECT 7 AS Id, 5 AS LimitValue");
    Assert.That(row, Is.EqualTo(new Options(19, "default") { Id = 7 }));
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
    Assert.That(session.QuerySingle<string>("SELECT label FROM t WHERE id = -1"), Is.EqualTo("keep"));
    Assert.That(session.QuerySingle<string>("SELECT ?1", '1'), Is.EqualTo("1"));
    var (first, last) = await session.QueryMultipleAsync<int, int>(Nested + "; " + Bare, 22, 33);
    Assert.That(first.Single(), Is.EqualTo(22));
    Assert.That(last.Single(), Is.EqualTo(33));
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
