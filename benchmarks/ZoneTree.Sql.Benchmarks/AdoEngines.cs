using System.Data.Common;
using Dapper;
using Microsoft.Data.Sqlite;

namespace ZoneTree.Sql.Benchmarks;

/// <summary>
/// The OLTP operations through ADO.NET: one prepared command per operation, reused,
/// as careful ADO.NET code does.
/// </summary>
public abstract class AdoEngine : IOltpEngine
{
  protected DbConnection Connection;

  DbCommand insert, byId, byEmail, query, update, delete;

  DbParameter[] insertParameters;

  DbParameter byIdParameter, byEmailParameter, updateId, updateValue, deleteId;

  DbParameter[] queryParameters;

  public abstract string Name { get; }

  protected void Initialize(DbConnection connection, string pragmas)
  {
    Connection = connection;
    connection.Open();
    if (BenchStorage.Report && connection is ZoneTreeSqlConnection zt)
      zt.NativeSession.MaxDegreeOfParallelism = Environment.ProcessorCount;
    if (pragmas != null)
      Exec(pragmas);
    if (CreateSchema)
    {
      Exec(Schema.Create);
      foreach (var index in Schema.Indexes)
        Exec(index);
    }
    insert = Command(Named(Schema.Insert), out insertParameters, 8);
    byId = Command(Named(Schema.GetById), out var p1, 1);
    byIdParameter = p1[0];
    byEmail = Command(Named(Schema.GetByEmail), out var p2, 1);
    byEmailParameter = p2[0];
    query = Command(Named(Schema.QueryCountryStatus), out queryParameters, 3);
    update = Command(Named(Schema.Update), out var p3, 2);
    updateId = p3[0];
    updateValue = p3[1];
    delete = Command(Named(Schema.Delete), out var p4, 1);
    deleteId = p4[0];
  }

  /// <summary>?1, ?2, ... become $p1, $p2, ...: both providers bind named parameters.</summary>
  static string Named(string sql)
  {
    for (var i = 9; i >= 1; --i)
      sql = sql.Replace("?" + i, "$p" + i);
    return sql;
  }

  void Exec(string sql)
  {
    using var c = Connection.CreateCommand();
    c.CommandText = sql;
    c.ExecuteNonQuery();
  }

  DbCommand Command(string sql, out DbParameter[] parameters, int count)
  {
    var c = Connection.CreateCommand();
    c.CommandText = sql;
    parameters = new DbParameter[count];
    for (var i = 0; i < count; ++i)
    {
      var p = c.CreateParameter();
      p.ParameterName = "$p" + (i + 1);
      c.Parameters.Add(p);
      parameters[i] = p;
    }
    c.Prepare();
    return c;
  }

  void BindInsert(Profile p)
  {
    insertParameters[0].Value = p.Id;
    insertParameters[1].Value = p.Email;
    insertParameters[2].Value = p.Country;
    insertParameters[3].Value = p.Status;
    insertParameters[4].Value = p.Created;
    insertParameters[5].Value = p.Reputation;
    insertParameters[6].Value = p.Name;
    insertParameters[7].Value = p.Bio;
  }

  public void BulkLoad(IReadOnlyList<Profile> rows)
  {
    using var tx = Connection.BeginTransaction();
    insert.Transaction = tx;
    foreach (var p in rows)
    {
      BindInsert(p);
      insert.ExecuteNonQuery();
    }
    tx.Commit();
    insert.Transaction = null;
  }

  public void Insert(Profile p)
  {
    BindInsert(p);
    insert.ExecuteNonQuery();
  }

  public long GetById(long id)
  {
    byIdParameter.Value = id;
    long result = 0;
    using var r = byId.ExecuteReader();
    while (r.Read())
      result += r.GetString(1).Length + r.GetInt64(2);
    return result;
  }

  public long GetByEmail(string email)
  {
    byEmailParameter.Value = email;
    long result = 0;
    using var r = byEmail.ExecuteReader();
    while (r.Read())
      result += r.GetInt64(0);
    return result;
  }

  public long QueryCountryStatus(string country, long status, int limit)
  {
    queryParameters[0].Value = country;
    queryParameters[1].Value = status;
    queryParameters[2].Value = limit;
    long result = 0;
    using var r = query.ExecuteReader();
    while (r.Read())
      result += r.GetInt64(0) + r.GetInt64(2);
    return result;
  }

  public void UpdateReputation(long id, long reputation)
  {
    updateId.Value = id;
    updateValue.Value = reputation;
    update.ExecuteNonQuery();
  }

  public void Delete(long id)
  {
    deleteId.Value = id;
    delete.ExecuteNonQuery();
  }

  public void Dispose() => Connection.Dispose();

  public abstract void Stabilize();

  public abstract IOltpEngine OpenWorker();

  protected bool CreateSchema = true;
}

public sealed class ZoneTreeSqlAdoEngine : AdoEngine
{
  readonly string directory;

  public ZoneTreeSqlAdoEngine(string directory) : this(directory, true)
  {
  }

  ZoneTreeSqlAdoEngine(string directory, bool create)
  {
    this.directory = directory;
    CreateSchema = create;
    Initialize(new ZoneTreeSqlConnection(BenchStorage.ConnectionString(directory)), null);
  }

  public override string Name => "zonetree-sql-ado";

  public override void Stabilize() => ((ZoneTreeSqlConnection)Connection).NativeSession.Database.Checkpoint();

  public override IOltpEngine OpenWorker() => new ZoneTreeSqlAdoEngine(directory, false);
}

public sealed class SqliteAdoEngine : AdoEngine
{
  readonly string path;

  public SqliteAdoEngine(string path) : this(path, true)
  {
  }

  SqliteAdoEngine(string path, bool create)
  {
    this.path = path;
    CreateSchema = create;
    Initialize(new SqliteConnection($"Data Source={path}"),
        "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-1048576; PRAGMA mmap_size=1073741824; PRAGMA temp_store=MEMORY;");
  }

  public override string Name => "sqlite-ado";

  public override void Stabilize()
  {
    using var c = Connection.CreateCommand();
    c.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
    c.ExecuteNonQuery();
  }

  public override IOltpEngine OpenWorker() => new SqliteAdoEngine(path, false);
}

/// <summary>
/// The OLTP operations through Dapper: a new command per call, as most application code does.
/// </summary>
public abstract class DapperEngine : IOltpEngine
{
  protected DbConnection Connection;

  public abstract string Name { get; }

  protected void Initialize(DbConnection connection, string pragmas)
  {
    Connection = connection;
    connection.Open();
    if (BenchStorage.Report && connection is ZoneTreeSqlConnection zt)
      zt.NativeSession.MaxDegreeOfParallelism = Environment.ProcessorCount;
    if (pragmas != null)
      connection.Execute(pragmas);
    if (!CreateSchema)
      return;
    connection.Execute(Schema.Create);
    foreach (var index in Schema.Indexes)
      connection.Execute(index);
  }

  const string InsertSql = "INSERT INTO profiles (id, email, country, status, created, reputation, name, bio) VALUES (@Id, @Email, @Country, @Status, @Created, @Reputation, @Name, @Bio)";

  public void BulkLoad(IReadOnlyList<Profile> rows)
  {
    using var tx = Connection.BeginTransaction();
    foreach (var p in rows)
      Connection.Execute(InsertSql, p, tx);
    tx.Commit();
  }

  public void Insert(Profile p) => Connection.Execute(InsertSql, p);

  public long GetById(long id)
  {
    long result = 0;
    foreach (var (email, name, reputation) in Connection.Query<(string, string, long)>("SELECT email, name, reputation FROM profiles WHERE id = @id", new { id }))
      result += name.Length + reputation;
    return result;
  }

  public long GetByEmail(string email)
  {
    long result = 0;
    foreach (var id in Connection.Query<long>("SELECT id FROM profiles WHERE email = @email", new { email }))
      result += id;
    return result;
  }

  public long QueryCountryStatus(string country, long status, int limit)
  {
    long result = 0;
    foreach (var (id, _, reputation) in Connection.Query<(long, string, long)>(
        "SELECT id, name, reputation FROM profiles WHERE country = @country AND status = @status ORDER BY id LIMIT @limit", new { country, status, limit }))
      result += id + reputation;
    return result;
  }

  public void UpdateReputation(long id, long reputation) =>
      Connection.Execute("UPDATE profiles SET reputation = @reputation WHERE id = @id", new { id, reputation });

  public void Delete(long id) => Connection.Execute("DELETE FROM profiles WHERE id = @id", new { id });

  public void Dispose() => Connection.Dispose();

  public abstract void Stabilize();

  public abstract IOltpEngine OpenWorker();

  protected bool CreateSchema = true;
}

public sealed class ZoneTreeSqlDapperEngine : DapperEngine
{
  readonly string directory;

  public ZoneTreeSqlDapperEngine(string directory) : this(directory, true)
  {
  }

  ZoneTreeSqlDapperEngine(string directory, bool create)
  {
    this.directory = directory;
    CreateSchema = create;
    Initialize(new ZoneTreeSqlConnection(BenchStorage.ConnectionString(directory)), null);
  }

  public override string Name => "zonetree-sql-dapper";

  public override void Stabilize() => ((ZoneTreeSqlConnection)Connection).NativeSession.Database.Checkpoint();

  public override IOltpEngine OpenWorker() => new ZoneTreeSqlDapperEngine(directory, false);
}

public sealed class SqliteDapperEngine : DapperEngine
{
  readonly string path;

  public SqliteDapperEngine(string path) : this(path, true)
  {
  }

  SqliteDapperEngine(string path, bool create)
  {
    this.path = path;
    CreateSchema = create;
    Initialize(new SqliteConnection($"Data Source={path}"),
        "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-1048576; PRAGMA mmap_size=1073741824; PRAGMA temp_store=MEMORY;");
  }

  public override string Name => "sqlite-dapper";

  public override void Stabilize() => Connection.Execute("PRAGMA wal_checkpoint(TRUNCATE)");

  public override IOltpEngine OpenWorker() => new SqliteDapperEngine(path, false);
}
