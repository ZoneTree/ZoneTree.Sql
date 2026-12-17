using ZoneTree.Sql.Mapper;

namespace ZoneTree.Sql.Benchmarks;

/// <summary>
/// The OLTP operations through ZoneTree.Sql.Mapper on the native session: one session call per
/// operation, as application code writes it. Generated code binds the arguments and reads the
/// rows, and the session reuses its cached prepared statements. Run it next to
/// zonetree-sql-native, zonetree-sql-ado and zonetree-sql-dapper to compare the APIs on ZoneTree.Sql.
/// </summary>
public sealed class ZoneTreeSqlMapperEngine : IOltpEngine
{
  const string InsertSql = "INSERT INTO profiles (id, email, country, status, created, reputation, name, bio) VALUES (@Id, @Email, @Country, @Status, @Created, @Reputation, @Name, @Bio)";

  const string ByEmailSql = "SELECT id FROM profiles WHERE email = ?1";

  readonly ZoneTreeSqlDatabase database;

  readonly ZoneTreeSqlSession session;

  readonly bool owner;

  public ZoneTreeSqlMapperEngine(string directory)
  {
    database = ZoneTreeSqlDatabase.Open(BenchStorage.Apply(new ZoneTreeSqlOptions { DataDirectory = directory }));
    owner = true;
    session = database.OpenSession();
    session.Execute(Schema.Create);
    foreach (var index in Schema.Indexes)
      session.Execute(index);
  }

  ZoneTreeSqlMapperEngine(ZoneTreeSqlDatabase database)
  {
    this.database = database;
    session = database.OpenSession();
  }

  public string Name => "zonetree-sql-mapper";

  public void BulkLoad(IReadOnlyList<Profile> rows)
  {
    session.BeginTransaction();
    try
    {
      session.ExecuteMany(InsertSql, rows);
      session.Commit();
    }
    catch
    {
      session.Rollback();
      throw;
    }
  }

  public void Insert(Profile p) => session.ExecuteCommand(InsertSql, p);

  public long GetById(long id)
  {
    long result = 0;
    foreach (var (_, name, reputation) in session.Query<(string Email, string Name, long Reputation)>(Schema.GetById, id))
      result += name.Length + reputation;
    return result;
  }

  public long GetByEmail(string email)
  {
    long result = 0;
    foreach (var id in session.Query<long>(ByEmailSql, email))
      result += id;
    return result;
  }

  public long QueryCountryStatus(string country, long status, int limit)
  {
    long result = 0;
    foreach (var (id, _, reputation) in session.Query<(long Id, string Name, long Reputation)>(
        Schema.QueryCountryStatus, country, status, limit))
      result += id + reputation;
    return result;
  }

  public void UpdateReputation(long id, long reputation) => session.ExecuteCommand(Schema.Update, id, reputation);

  public void Delete(long id) => session.ExecuteCommand(Schema.Delete, id);

  public void Stabilize() => database.Checkpoint();

  public IOltpEngine OpenWorker() => new ZoneTreeSqlMapperEngine(database);

  public void Dispose()
  {
    session.Dispose();
    if (owner)
      database.Dispose();
  }
}
