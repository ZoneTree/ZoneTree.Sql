using System.ComponentModel.DataAnnotations.Schema;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Mapper.Tests
{
  using ZoneTree.Sql.Mapper;
  using Competing;

  public class CompetingExtensionTests
  {
    public class Parent { public virtual int Id { get; init; } }
    public sealed class Child : Parent
    {
      [Column("tenant_id")] public override int Id { get; init; }
      [Column("Id")] public int LocalId { get; init; }
    }

    const string Read = "SELECT 1 AS tenant_id, 2 AS Id";
    const string Delete = "DELETE FROM t WHERE id = @Id";

    [Test]
    public void QueryResultUsesFinalBinder()
    {
      using var database = ZoneTreeSqlDatabase.OpenInMemory();
      using var session = database.OpenSession();
      session.ExecuteCommand("CREATE TABLE t(id INTEGER PRIMARY KEY)");
      session.ExecuteCommand("INSERT INTO t VALUES (1),(2)");
      var key = session.QuerySingle<Child>(Read);
      session.ExecuteCommand(Delete, key);
      Assert.That(session.QuerySingle<int>("SELECT id FROM t"), Is.EqualTo(1));
    }

    [Test]
    public Task ServerQueryResultUsesFinalBinder() => MapperTests.WithServer(session =>
    {
      session.ExecuteCommand("CREATE TABLE t(id INTEGER PRIMARY KEY)");
      session.ExecuteCommand("INSERT INTO t VALUES (1),(2)");
      var key = session.QuerySingle<Child>(Read);
      session.ExecuteCommand(Delete, key);
      Assert.That(session.QuerySingle<int>("SELECT id FROM t"), Is.EqualTo(1));
      return Task.CompletedTask;
    });
  }
}

namespace ZoneTree.Sql.Mapper.Tests.Competing
{
  // Before generation these are the only candidates. After generation the
  // exact string overload wins, changing the inferred type of the local.
  static class Extensions
  {
    public static CompetingExtensionTests.Parent QuerySingle<T>(this ZoneTreeSqlSession session, object sql) => throw new InvalidOperationException();
    public static CompetingExtensionTests.Parent QuerySingle<T>(this ZoneTreeSqlClientSession session, object sql) => throw new InvalidOperationException();
  }
}
