using System.Data.Common;
using System.Text;
using Dapper;
using ZoneTree.Sql.Mapper;

namespace ZoneTree.Sql.Apis;

/// <summary>One row of the profiles table.</summary>
public sealed record Profile(long Id, string Email, string Country, long Status, long Created, long Reputation, string Name, string Bio);

// The named inputs of Dapper and the mapper: both bind these same values.
public readonly record struct IdArg(long Id);

public readonly record struct EmailArg(string Email);

public readonly record struct RangeArg(string Country, long Status, long Limit);

public readonly record struct UpdateArg(long Id, long Reputation);

/// <summary>The schema and the one SQL text of each operation, which every API runs.</summary>
public static class Sql
{
  public const string Create =
      "CREATE TABLE profiles (id INTEGER PRIMARY KEY, email TEXT NOT NULL, country TEXT NOT NULL, status INTEGER NOT NULL, " +
      "created INTEGER NOT NULL, reputation INTEGER NOT NULL, name TEXT NOT NULL, bio TEXT NOT NULL)";

  public static readonly string[] Indexes =
  [
    "CREATE UNIQUE INDEX profiles_email ON profiles (email)",
    "CREATE INDEX profiles_country_status ON profiles (country, status)",
    "CREATE INDEX profiles_reputation ON profiles (reputation)",
  ];

  public const string Insert =
      "INSERT INTO profiles (id, email, country, status, created, reputation, name, bio) " +
      "VALUES (@Id, @Email, @Country, @Status, @Created, @Reputation, @Name, @Bio)";

  public const string GetById = "SELECT email, name, reputation FROM profiles WHERE id = @Id";

  public const string GetByEmail = "SELECT id, name FROM profiles WHERE email = @Email";

  public const string Range =
      "SELECT id, name, reputation FROM profiles WHERE country = @Country AND status = @Status ORDER BY id LIMIT @Limit";

  public const string Update = "UPDATE profiles SET reputation = @Reputation WHERE id = @Id";

  public const string Delete = "DELETE FROM profiles WHERE id = @Id";

  /// <summary>What the writes left: the APIs must agree on it.</summary>
  public const string State = "SELECT count(*), sum(reputation), sum(length(email) + length(name)) FROM profiles";
}

public static class Data
{
  public static readonly string[] Countries = [.. Enumerable.Range(0, 40).Select(i => "C" + i.ToString("00"))];

  /// <summary>The same rows for a seed, with ids from <paramref name="firstId"/> on.</summary>
  public static Profile[] Generate(int count, int seed, long firstId)
  {
    var random = new Random(seed);
    var rows = new Profile[count];
    var bio = new StringBuilder();
    for (var i = 0; i < count; ++i)
    {
      var id = firstId + i;
      bio.Clear();
      for (var k = 0; k < 60; ++k)
        bio.Append((char)('a' + random.Next(26)));
      rows[i] = new Profile(id, $"user{id}@example.com", Countries[random.Next(Countries.Length)], random.Next(5),
          1_700_000_000_000 + random.Next(100_000_000), random.Next(1_000_000), "Name " + id, bio.ToString());
    }
    return rows;
  }
}

/// <summary>
/// The operations through one API, on one open connection. Every API runs the same SQL text. A read turns every
/// column it selects into a .NET value, strings included, and returns the sum of the string lengths and the
/// integers, so all APIs do the same work and must return the same sums. A write returns the rows it changed.
/// </summary>
public interface IApi
{
  long BulkLoad(Profile[] rows);

  long Insert(Profile p);

  long GetById(long id);

  long GetByEmail(string email);

  long Range(string country, long status, long limit);

  long Update(long id, long reputation);

  long Delete(long id);
}

public static class Api
{
  public static readonly string[] Names = ["native", "ado", "dapper", "mapper"];

  public static IApi Create(string name, ZoneTreeSqlConnection connection) => name switch
  {
    "native" => new NativeApi(connection.NativeSession),
    "ado" => new AdoApi(connection),
    "dapper" => new DapperApi(connection),
    "mapper" => new MapperApi(connection.NativeSession),
    _ => throw new ArgumentException($"Unknown API {name}. Use {string.Join(", ", Names)}."),
  };
}

/// <summary>The native API: statements prepared once, parameters found once by name, values read by column.</summary>
sealed class NativeApi : IApi
{
  readonly ZoneTreeSqlSession session;

  readonly ZoneTreeSqlStatement insert, byId, byEmail, range, update, delete;

  readonly int[] insertAt;

  readonly int byIdAt, byEmailAt, countryAt, statusAt, limitAt, updateIdAt, reputationAt, deleteAt;

  public NativeApi(ZoneTreeSqlSession session)
  {
    this.session = session;
    insert = session.Prepare(Sql.Insert);
    insertAt = [.. new[] { "@Id", "@Email", "@Country", "@Status", "@Created", "@Reputation", "@Name", "@Bio" }.Select(n => At(insert, n))];
    byId = session.Prepare(Sql.GetById);
    byIdAt = At(byId, "@Id");
    byEmail = session.Prepare(Sql.GetByEmail);
    byEmailAt = At(byEmail, "@Email");
    range = session.Prepare(Sql.Range);
    countryAt = At(range, "@Country");
    statusAt = At(range, "@Status");
    limitAt = At(range, "@Limit");
    update = session.Prepare(Sql.Update);
    updateIdAt = At(update, "@Id");
    reputationAt = At(update, "@Reputation");
    delete = session.Prepare(Sql.Delete);
    deleteAt = At(delete, "@Id");
  }

  static int At(ZoneTreeSqlStatement statement, string name) =>
      statement.ParameterIndex(name) is > 0 and var index ? index : throw new InvalidOperationException($"The statement has no {name}.");

  void BindInsert(Profile p)
  {
    insert.Bind(insertAt[0], p.Id);
    insert.Bind(insertAt[1], p.Email);
    insert.Bind(insertAt[2], p.Country);
    insert.Bind(insertAt[3], p.Status);
    insert.Bind(insertAt[4], p.Created);
    insert.Bind(insertAt[5], p.Reputation);
    insert.Bind(insertAt[6], p.Name);
    insert.Bind(insertAt[7], p.Bio);
  }

  public long BulkLoad(Profile[] rows)
  {
    long changed = 0;
    session.BeginTransaction();
    try
    {
      foreach (var p in rows)
      {
        BindInsert(p);
        changed += insert.Execute();
      }
      session.Commit();
    }
    catch
    {
      session.Rollback();
      throw;
    }
    return changed;
  }

  public long Insert(Profile p)
  {
    BindInsert(p);
    return insert.Execute();
  }

  public long GetById(long id)
  {
    byId.Bind(byIdAt, id);
    long sum = 0;
    while (byId.Step())
      sum += byId.GetString(0).Length + byId.GetString(1).Length + byId.GetInt64(2);
    byId.Reset();
    return sum;
  }

  public long GetByEmail(string email)
  {
    byEmail.Bind(byEmailAt, email);
    long sum = 0;
    while (byEmail.Step())
      sum += byEmail.GetInt64(0) + byEmail.GetString(1).Length;
    byEmail.Reset();
    return sum;
  }

  public long Range(string country, long status, long limit)
  {
    range.Bind(countryAt, country);
    range.Bind(statusAt, status);
    range.Bind(limitAt, limit);
    long sum = 0;
    while (range.Step())
      sum += range.GetInt64(0) + range.GetString(1).Length + range.GetInt64(2);
    range.Reset();
    return sum;
  }

  public long Update(long id, long reputation)
  {
    update.Bind(updateIdAt, id);
    update.Bind(reputationAt, reputation);
    return update.Execute();
  }

  public long Delete(long id)
  {
    delete.Bind(deleteAt, id);
    return delete.Execute();
  }
}

/// <summary>ADO.NET as careful code writes it: one prepared command per operation, its parameters reused.</summary>
sealed class AdoApi : IApi
{
  readonly ZoneTreeSqlConnection connection;

  readonly DbCommand insert, byId, byEmail, range, update, delete;

  readonly DbParameter[] insertParameters, byIdParameters, byEmailParameters, rangeParameters, updateParameters, deleteParameters;

  public AdoApi(ZoneTreeSqlConnection connection)
  {
    this.connection = connection;
    insert = Command(Sql.Insert, out insertParameters, "@Id", "@Email", "@Country", "@Status", "@Created", "@Reputation", "@Name", "@Bio");
    byId = Command(Sql.GetById, out byIdParameters, "@Id");
    byEmail = Command(Sql.GetByEmail, out byEmailParameters, "@Email");
    range = Command(Sql.Range, out rangeParameters, "@Country", "@Status", "@Limit");
    update = Command(Sql.Update, out updateParameters, "@Id", "@Reputation");
    delete = Command(Sql.Delete, out deleteParameters, "@Id");
  }

  DbCommand Command(string sql, out DbParameter[] parameters, params string[] names)
  {
    var command = connection.CreateCommand();
    command.CommandText = sql;
    parameters = new DbParameter[names.Length];
    for (var i = 0; i < names.Length; ++i)
    {
      var parameter = command.CreateParameter();
      parameter.ParameterName = names[i];
      command.Parameters.Add(parameter);
      parameters[i] = parameter;
    }
    command.Prepare();
    return command;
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

  public long BulkLoad(Profile[] rows)
  {
    long changed = 0;
    using var transaction = connection.BeginTransaction();
    insert.Transaction = transaction;
    foreach (var p in rows)
    {
      BindInsert(p);
      changed += insert.ExecuteNonQuery();
    }
    transaction.Commit();
    insert.Transaction = null;
    return changed;
  }

  public long Insert(Profile p)
  {
    BindInsert(p);
    return insert.ExecuteNonQuery();
  }

  public long GetById(long id)
  {
    byIdParameters[0].Value = id;
    long sum = 0;
    using var reader = byId.ExecuteReader();
    while (reader.Read())
      sum += reader.GetString(0).Length + reader.GetString(1).Length + reader.GetInt64(2);
    return sum;
  }

  public long GetByEmail(string email)
  {
    byEmailParameters[0].Value = email;
    long sum = 0;
    using var reader = byEmail.ExecuteReader();
    while (reader.Read())
      sum += reader.GetInt64(0) + reader.GetString(1).Length;
    return sum;
  }

  public long Range(string country, long status, long limit)
  {
    rangeParameters[0].Value = country;
    rangeParameters[1].Value = status;
    rangeParameters[2].Value = limit;
    long sum = 0;
    using var reader = range.ExecuteReader();
    while (reader.Read())
      sum += reader.GetInt64(0) + reader.GetString(1).Length + reader.GetInt64(2);
    return sum;
  }

  public long Update(long id, long reputation)
  {
    updateParameters[0].Value = id;
    updateParameters[1].Value = reputation;
    return update.ExecuteNonQuery();
  }

  public long Delete(long id)
  {
    deleteParameters[0].Value = id;
    return delete.ExecuteNonQuery();
  }
}

/// <summary>Dapper as applications call it: the SQL text and a parameter object on every call.</summary>
sealed class DapperApi(ZoneTreeSqlConnection connection) : IApi
{
  public long BulkLoad(Profile[] rows)
  {
    using var transaction = connection.BeginTransaction();
    long changed = connection.Execute(Sql.Insert, rows, transaction);
    transaction.Commit();
    return changed;
  }

  public long Insert(Profile p) => connection.Execute(Sql.Insert, p);

  public long GetById(long id)
  {
    var (email, name, reputation) = connection.QuerySingle<(string, string, long)>(Sql.GetById, new IdArg(id));
    return email.Length + name.Length + reputation;
  }

  public long GetByEmail(string email)
  {
    var (id, name) = connection.QuerySingle<(long, string)>(Sql.GetByEmail, new EmailArg(email));
    return id + name.Length;
  }

  public long Range(string country, long status, long limit)
  {
    long sum = 0;
    foreach (var (id, name, reputation) in connection.Query<(long, string, long)>(Sql.Range, new RangeArg(country, status, limit)))
      sum += id + name.Length + reputation;
    return sum;
  }

  public long Update(long id, long reputation) => connection.Execute(Sql.Update, new UpdateArg(id, reputation));

  public long Delete(long id) => connection.Execute(Sql.Delete, new IdArg(id));
}

/// <summary>The mapper on the native session, with the same calls and parameter objects as Dapper.</summary>
sealed class MapperApi(ZoneTreeSqlSession session) : IApi
{
  public long BulkLoad(Profile[] rows)
  {
    session.BeginTransaction();
    try
    {
      var changed = session.ExecuteMany(Sql.Insert, rows);
      session.Commit();
      return changed;
    }
    catch
    {
      session.Rollback();
      throw;
    }
  }

  public long Insert(Profile p) => session.ExecuteCommand(Sql.Insert, p);

  public long GetById(long id)
  {
    var (email, name, reputation) = session.QuerySingle<(string, string, long)>(Sql.GetById, new IdArg(id));
    return email.Length + name.Length + reputation;
  }

  public long GetByEmail(string email)
  {
    var (id, name) = session.QuerySingle<(long, string)>(Sql.GetByEmail, new EmailArg(email));
    return id + name.Length;
  }

  public long Range(string country, long status, long limit)
  {
    long sum = 0;
    foreach (var (id, name, reputation) in session.Query<(long, string, long)>(Sql.Range, new RangeArg(country, status, limit)))
      sum += id + name.Length + reputation;
    return sum;
  }

  public long Update(long id, long reputation) => session.ExecuteCommand(Sql.Update, new UpdateArg(id, reputation));

  public long Delete(long id) => session.ExecuteCommand(Sql.Delete, new IdArg(id));
}
