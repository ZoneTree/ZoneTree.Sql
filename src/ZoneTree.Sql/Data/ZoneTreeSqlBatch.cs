using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace ZoneTree.Sql;

public sealed class ZoneTreeSqlBatchCommand : DbBatchCommand
{
  readonly ZoneTreeSqlParameterCollection parameters = new();

  [AllowNull]
  public override string CommandText { get; set; } = "";

  public override CommandType CommandType
  {
    get => CommandType.Text;
    set
    {
      if (value != CommandType.Text)
        throw new NotSupportedException("Only CommandType.Text is supported.");
    }
  }

  public override int RecordsAffected => recordsAffected;

  internal int recordsAffected;

  public new ZoneTreeSqlParameterCollection Parameters => parameters;

  protected override DbParameterCollection DbParameterCollection => parameters;

  public override DbParameter CreateParameter() => new ZoneTreeSqlParameter();

  public override bool CanCreateParameter => true;
}

public sealed class ZoneTreeSqlBatchCommandCollection : DbBatchCommandCollection
{
  readonly List<ZoneTreeSqlBatchCommand> commands = [];

  public override int Count => commands.Count;

  public override bool IsReadOnly => false;

  public override void Add(DbBatchCommand item) => commands.Add((ZoneTreeSqlBatchCommand)item);

  public override void Clear() => commands.Clear();

  public override bool Contains(DbBatchCommand item) => commands.Contains((ZoneTreeSqlBatchCommand)item);

  public override void CopyTo(DbBatchCommand[] array, int arrayIndex)
  {
    for (var i = 0; i < commands.Count; ++i)
      array[arrayIndex + i] = commands[i];
  }

  public override IEnumerator<DbBatchCommand> GetEnumerator() => commands.GetEnumerator();

  public override int IndexOf(DbBatchCommand item) => commands.IndexOf((ZoneTreeSqlBatchCommand)item);

  public override void Insert(int index, DbBatchCommand item) => commands.Insert(index, (ZoneTreeSqlBatchCommand)item);

  public override bool Remove(DbBatchCommand item) => commands.Remove((ZoneTreeSqlBatchCommand)item);

  public override void RemoveAt(int index) => commands.RemoveAt(index);

  protected override DbBatchCommand GetBatchCommand(int index) => commands[index];

  protected override void SetBatchCommand(int index, DbBatchCommand batchCommand) => commands[index] = (ZoneTreeSqlBatchCommand)batchCommand;

  internal List<ZoneTreeSqlBatchCommand> Items => commands;
}

/// <summary>
/// Several commands executed in order on one connection, as one unit of work.
/// </summary>
public sealed class ZoneTreeSqlBatch : DbBatch
{
  readonly ZoneTreeSqlBatchCommandCollection commands = new();

  public ZoneTreeSqlBatch()
  {
  }

  public ZoneTreeSqlBatch(ZoneTreeSqlConnection connection) => Connection = connection;

  public new ZoneTreeSqlBatchCommandCollection BatchCommands => commands;

  protected override DbBatchCommandCollection DbBatchCommands => commands;

  int timeout = 30;

  /// <summary>Seconds each step of a statement's work may take, as ZoneTreeSqlCommand.CommandTimeout; 0 sets no limit.</summary>
  public override int Timeout
  {
    get => timeout;
    set
    {
      ArgumentOutOfRangeException.ThrowIfNegative(value);
      timeout = value;
    }
  }

  public new ZoneTreeSqlConnection Connection { get; set; }

  protected override DbConnection DbConnection
  {
    get => Connection;
    set => Connection = (ZoneTreeSqlConnection)value;
  }

  public new ZoneTreeSqlTransaction Transaction { get; set; }

  protected override DbTransaction DbTransaction
  {
    get => Transaction;
    set => Transaction = (ZoneTreeSqlTransaction)value;
  }

  ZoneTreeSqlCommand Command(ZoneTreeSqlBatchCommand batchCommand)
  {
    var command = new ZoneTreeSqlCommand(batchCommand.CommandText, Connection) { Transaction = Transaction, CommandTimeout = Timeout };
    foreach (ZoneTreeSqlParameter p in batchCommand.Parameters)
      command.Parameters.Add(p);
    return command;
  }

  public override int ExecuteNonQuery()
  {
    var total = 0;
    foreach (var c in commands.Items)
    {
      using var command = Command(c);
      var n = command.ExecuteNonQuery();
      c.recordsAffected = n;
      if (n > 0)
        total += n;
    }
    return total;
  }

  public override object ExecuteScalar()
  {
    object result = null;
    var first = true;
    foreach (var c in commands.Items)
    {
      using var command = Command(c);
      if (first)
      {
        result = command.ExecuteScalar();
        first = false;
      }
      else
        command.ExecuteNonQuery();
    }
    return result;
  }

  protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => ExecuteReader(behavior);

  /// <summary>One reader over every command's result sets, each bound by its own parameters.</summary>
  public new ZoneTreeSqlDataReader ExecuteReader(CommandBehavior behavior = CommandBehavior.Default)
  {
    if (commands.Count == 0)
      throw new InvalidOperationException("The batch has no commands.");
    var statements = new List<ZoneTreeSqlStatement>();
    var owners = new List<ZoneTreeSqlCommand>();
    ZoneTreeSqlCommand first = null;
    foreach (var c in commands.Items)
    {
      var command = Command(c);
      first ??= command;
      foreach (var s in command.Statements())
      {
        statements.Add(s);
        owners.Add(command);
      }
    }
    var reader = new ZoneTreeSqlDataReader(first, statements, behavior, owners);
    first.ActiveReader = reader;
    return reader;
  }

  protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
      RunAsync(() => ExecuteDbDataReader(behavior), cancellationToken);

  public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken = default) => RunAsync(ExecuteNonQuery, cancellationToken);

  public override Task<object> ExecuteScalarAsync(CancellationToken cancellationToken = default) => RunAsync(ExecuteScalar, cancellationToken);

  /// <summary>Runs synchronously, as DbCommand's async methods do: a cancelled token interrupts the batch.</summary>
  Task<T> RunAsync<T>(Func<T> run, CancellationToken cancellationToken)
  {
    if (cancellationToken.IsCancellationRequested)
      return Task.FromCanceled<T>(cancellationToken);
    using var registration = cancellationToken.CanBeCanceled ? cancellationToken.Register(Cancel) : default;
    try
    {
      return Task.FromResult(run());
    }
    catch (Exception e)
    {
      return Task.FromException<T>(e);
    }
  }

  public override void Prepare()
  {
  }

  public override Task PrepareAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>Interrupts the statement running on the connection, from any thread.</summary>
  public override void Cancel() => Connection?.Session?.Interrupt();

  protected override DbBatchCommand CreateDbBatchCommand() => new ZoneTreeSqlBatchCommand();
}

/// <summary>
/// A data source: hands out connections to one database, for dependency injection.
/// </summary>
public sealed class ZoneTreeSqlDataSource : DbDataSource
{
  readonly string connectionString;

  public ZoneTreeSqlDataSource(string connectionString)
  {
    this.connectionString = connectionString;
  }

  public override string ConnectionString => connectionString;

  public new ZoneTreeSqlConnection CreateConnection() => new(connectionString);

  public new ZoneTreeSqlConnection OpenConnection()
  {
    var c = CreateConnection();
    c.Open();
    return c;
  }

  protected override DbConnection CreateDbConnection() => CreateConnection();
}
