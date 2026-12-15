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
using (var embedded = database.OpenSession())
{
  embedded.ExecuteCommand("CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT, balance DECIMAL)");
  embedded.ExecuteCommand("INSERT INTO customers VALUES (?1, ?2, ?3)", expected.Id, expected.Name, expected.Balance);
  if (embedded.Query<Customer>(select, 100m).Single() != expected)
    throw new InvalidOperationException("Embedded result differs.");
}

var users = new ZoneTreeSqlUserList();
users.Set(ZoneTreeSqlServerUser.Create("app", "secret", new Dictionary<string, ZoneTreeSqlRole> { ["shop"] = ZoneTreeSqlRole.Read }));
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
Console.WriteLine("Native AOT mapper passed for embedded and server sessions.");

public record Customer(long Id, string Name, decimal Balance);
