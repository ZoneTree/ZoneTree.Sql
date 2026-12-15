using System.Net;
using System.Runtime.CompilerServices;
using ZoneTree.Sql;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Mapper;
using ZoneTree.Sql.Server;

if (RuntimeFeature.IsDynamicCodeSupported)
  throw new InvalidOperationException("Run the published Native AOT executable.");

using var database = ZoneTreeSqlDatabase.OpenInMemory();
var expected = new Customer(1, "Alice", 125.75m);
const string select = "SELECT balance, name, id FROM customers WHERE balance > ?1";
const string insert = "INSERT INTO customers VALUES (@Id, @Name, @Balance)";
const string script = "SELECT id, name FROM customers WHERE id = @Id; SELECT count(*) FROM customers";
using (var embedded = database.OpenSession())
{
  embedded.ExecuteCommand("CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT, balance DECIMAL)");
  embedded.ExecuteCommand("INSERT INTO customers VALUES (?1, ?2, ?3)", expected.Id, expected.Name, expected.Balance);
  if (embedded.QuerySingle<CustomerId>("SELECT id FROM customers WHERE id = ?1", new CustomerId(1)) != new CustomerId(1))
    throw new InvalidOperationException("Embedded converter result differs.");
  if (embedded.Query<Customer>(select, 100m).Single() != expected)
    throw new InvalidOperationException("Embedded result differs.");
  if (embedded.QuerySingle<Customer>("SELECT * FROM customers WHERE id IN ?1", new[] { new CustomerId(1) }) != expected)
    throw new InvalidOperationException("Embedded collection differs.");
  embedded.ExecuteMany(insert, new[] { new Customer(2, "Bob", 10m) });
  var (rows, counts) = embedded.QueryMultiple<(long, string), long>(script, new Key(new CustomerId(1)));
  if (rows.Single() != (1L, "Alice") || counts.Single() != 2)
    throw new InvalidOperationException("Embedded batch differs.");
  var (nested, bare) = embedded.QueryMultiple<int, int>(
    """SELECT (SELECT "@id" FROM (SELECT @id)) FROM (SELECT 99 AS "@id"); SELECT ?""", 22, 33);
  if (nested.Single() != 22 || bare.Single() != 33)
    throw new InvalidOperationException("Script parameter names or slots changed.");
}

var users = new ZoneTreeSqlUserList();
users.Set(ZoneTreeSqlServerUser.Create("app", "secret", new Dictionary<string, ZoneTreeSqlRole> { ["shop"] = ZoneTreeSqlRole.Write }));
var options = new ZoneTreeSqlServerOptions { Users = users };
options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
options.Databases["shop"] = database;
await using var server = await ZoneTreeSqlServer.StartAsync(options);
await using var client = await ZoneTreeSqlClient.ConnectAsync(new ZoneTreeSqlClientOptions
{
  Host = "127.0.0.1", Port = ((IPEndPoint)server.LocalEndPoints.Single()).Port,
  User = "app", Password = "secret", Database = "shop"
});
await using var remote = await client.OpenSessionAsync();
if (await remote.QuerySingleAsync<Customer>(select, 100m) != expected)
  throw new InvalidOperationException("Server result differs.");
await remote.ExecuteManyAsync(insert, new[] { new Customer(3, "Cat", 25m), new Customer(4, "Dan", 50m) });
var (customers, totals) = await remote.QueryMultipleAsync<(CustomerId, string), long>(script, new Key(new CustomerId(3)));
if (customers.Single() != (new CustomerId(3), "Cat") || totals.Single() != 4)
  throw new InvalidOperationException("Server batch differs.");
if (await remote.QuerySingleAsync<Customer>("SELECT * FROM customers WHERE id IN @Ids",
      new Filter([new CustomerId(1), null, new CustomerId(1)])) != expected)
  throw new InvalidOperationException("Remote collection differs.");
if (remote.QuerySingle<long>("SELECT count(*) FROM customers WHERE id IN ?1", Enumerable.Range(1, 10_000).ToArray()) != 4)
  throw new InvalidOperationException("Remote collection scan differs.");
var names = new List<string?> { "Alice", null };
if (await remote.QuerySingleAsync<bool?>("SELECT 'Bob' IN ?1", default, names) != null)
  throw new InvalidOperationException("Nullable collection binding differs.");
var selected = await remote.QueryAsync<int>("SELECT id FROM customers WHERE name = ?1", "Alice");
if (!remote.QuerySingle<bool>("SELECT 1 IN ?1", selected) ||
    !remote.QuerySingle<bool>("SELECT 4294967295 IN ?1", SqlArg.List(new[] { Code.High })) ||
    !remote.QuerySingle<bool>("SELECT 4294967295 IN ?1", SqlArg.List<Code?>([null, Code.High])) ||
    remote.QuerySingle<string>("SELECT ?1", '1') != "1")
  throw new InvalidOperationException("Inferred list, unsigned enum or character binding differs.");
if (await remote.QuerySingleAsync<ulong>("SELECT ?1", default, new CustomerId(7)) != 7UL ||
    remote.QuerySingle<ulong>("SELECT ?1", 42UL) != 42UL)
  throw new InvalidOperationException("Positional binding differs.");
var keep = new List<long> { 1, 2, 3 };
await remote.QueryIntoAsync("DELETE FROM customers WHERE id NOT IN ?1 RETURNING id", keep, keep);
if (keep.Single() != 4 || remote.QuerySingle<int>("SELECT count(*) FROM customers") != 3)
  throw new InvalidOperationException("QueryInto lost its input collection.");
Console.WriteLine("Native AOT mapper passed for embedded and server sessions.");

public record Customer(long Id, string Name, decimal Balance);
public enum Code : uint { High = uint.MaxValue }
public readonly record struct Filter(CustomerId?[] Ids);
public readonly record struct Key(CustomerId Id);
public readonly record struct CustomerId(long Value) : ISqlConverter<CustomerId, long>
{
  public static CustomerId FromSql(long value) => new(value);
  public static long ToSql(CustomerId value) => value.Value;
}
