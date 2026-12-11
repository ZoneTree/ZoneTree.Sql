using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace ZoneTree.Sql;

/// <summary>A command of a <see cref="ZoneTreeSqlBatch"/>: its SQL text and its parameters.</summary>
public sealed class ZoneTreeSqlBatchCommand : DbBatchCommand
{
  readonly ZoneTreeSqlParameterCollection parameters = new();

  /// <summary>The SQL text: one statement, or several separated by semicolons.</summary>
  [AllowNull]
  public override string CommandText { get; set; } = "";

  /// <summary>Always <see cref="CommandType.Text"/>: setting another type throws <see cref="NotSupportedException"/>.</summary>
  public override CommandType CommandType
  {
    get => CommandType.Text;
    set
    {
      if (value != CommandType.Text)
        throw new NotSupportedException("Only CommandType.Text is supported.");
    }
  }

  /// <summary>
  /// The rows the command's INSERT, UPDATE and DELETE statements changed, or -1 when it has none.
  /// Set by <see cref="ZoneTreeSqlBatch.ExecuteNonQuery"/> only.
  /// </summary>
  public override int RecordsAffected => recordsAffected;

  internal int recordsAffected;

  /// <summary>The parameters, bound by name or, without one, by position.</summary>
  public new ZoneTreeSqlParameterCollection Parameters => parameters;

  /// <inheritdoc/>
  protected override DbParameterCollection DbParameterCollection => parameters;

  /// <inheritdoc/>
  public override DbParameter CreateParameter() => new ZoneTreeSqlParameter();

  /// <inheritdoc/>
  public override bool CanCreateParameter => true;
}

/// <summary>The commands of a <see cref="ZoneTreeSqlBatch"/>, in the order they run.</summary>
public sealed class ZoneTreeSqlBatchCommandCollection : DbBatchCommandCollection
{
  readonly List<ZoneTreeSqlBatchCommand> commands = [];

  /// <inheritdoc/>
  public override int Count => commands.Count;

  /// <inheritdoc/>
  public override bool IsReadOnly => false;

  /// <inheritdoc/>
  public override void Add(DbBatchCommand item) => commands.Add((ZoneTreeSqlBatchCommand)item);

  /// <inheritdoc/>
  public override void Clear() => commands.Clear();

  /// <inheritdoc/>
  public override bool Contains(DbBatchCommand item) => commands.Contains((ZoneTreeSqlBatchCommand)item);

  /// <inheritdoc/>
  public override void CopyTo(DbBatchCommand[] array, int arrayIndex)
  {
    for (var i = 0; i < commands.Count; ++i)
      array[arrayIndex + i] = commands[i];
  }

  /// <inheritdoc/>
  public override IEnumerator<DbBatchCommand> GetEnumerator() => commands.GetEnumerator();

  /// <inheritdoc/>
  public override int IndexOf(DbBatchCommand item) => commands.IndexOf((ZoneTreeSqlBatchCommand)item);

  /// <inheritdoc/>
  public override void Insert(int index, DbBatchCommand item) => commands.Insert(index, (ZoneTreeSqlBatchCommand)item);

  /// <inheritdoc/>
  public override bool Remove(DbBatchCommand item) => commands.Remove((ZoneTreeSqlBatchCommand)item);

  /// <inheritdoc/>
  public override void RemoveAt(int index) => commands.RemoveAt(index);

  /// <inheritdoc/>
  protected override DbBatchCommand GetBatchCommand(int index) => commands[index];

  /// <inheritdoc/>
  protected override void SetBatchCommand(int index, DbBatchCommand batchCommand) => commands[index] = (ZoneTreeSqlBatchCommand)batchCommand;

  internal List<ZoneTreeSqlBatchCommand> Items => commands;
}

/// <summary>
/// Several commands executed in order on one connection. The batch opens no transaction: in the
/// connection's transaction its commands commit with it, and outside one each commits on its own.
/// </summary>
public sealed class ZoneTreeSqlBatch : DbBatch
{
  readonly ZoneTreeSqlBatchCommandCollection commands = new();

  /// <summary>Creates a batch with no connection.</summary>
  public ZoneTreeSqlBatch()
  {
  }

  /// <summary>Creates a batch on a connection.</summary>
  public ZoneTreeSqlBatch(ZoneTreeSqlConnection connection) => Connection = connection;

  /// <summary>The commands, in the order they run.</summary>
  public new ZoneTreeSqlBatchCommandCollection BatchCommands => commands;

  /// <inheritdoc/>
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

  /// <summary>The connection the batch runs on.</summary>
  public new ZoneTreeSqlConnection Connection { get; set; }

  /// <inheritdoc/>
  protected override DbConnection DbConnection
  {
    get => Connection;
    set => Connection = (ZoneTreeSqlConnection)value;
  }

  /// <summary>
  /// The transaction the batch belongs to, for code that sets it. Statements run in the
  /// connection's open transaction whether it is set or not.
  /// </summary>
  public new ZoneTreeSqlTransaction Transaction { get; set; }

  /// <inheritdoc/>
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

  /// <summary>
  /// Runs the commands in order. Returns the rows their INSERT, UPDATE and DELETE statements
  /// changed, summed. Without a transaction open on the connection, each statement commits on its own.
  /// </summary>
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

  /// <summary>
  /// Runs the commands in order. Returns the first command's result as
  /// <see cref="ZoneTreeSqlCommand.ExecuteScalar"/> gives it.
  /// </summary>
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

  /// <inheritdoc/>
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

  /// <summary>Runs synchronously and returns a completed task; a cancelled token interrupts the batch.</summary>
  protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
      RunAsync(() => ExecuteDbDataReader(behavior), cancellationToken);

  /// <summary>Runs synchronously and returns a completed task; a cancelled token interrupts the batch.</summary>
  public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken = default) => RunAsync(ExecuteNonQuery, cancellationToken);

  /// <summary>Runs synchronously and returns a completed task; a cancelled token interrupts the batch.</summary>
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

  /// <summary>Does nothing: each command's statements are prepared when it runs.</summary>
  public override void Prepare()
  {
  }

  /// <summary>Does nothing; returns a completed task.</summary>
  public override Task PrepareAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>Interrupts the statement running on the connection, from any thread.</summary>
  public override void Cancel() => Connection?.Session?.Interrupt();

  /// <inheritdoc/>
  protected override DbBatchCommand CreateDbBatchCommand() => new ZoneTreeSqlBatchCommand();
}

/// <summary>
/// A data source: hands out connections to one database, for dependency injection.
/// </summary>
public sealed class ZoneTreeSqlDataSource : DbDataSource
{
  readonly string connectionString;

  /// <summary>Creates a data source for a connection string.</summary>
  public ZoneTreeSqlDataSource(string connectionString)
  {
    this.connectionString = connectionString;
  }

  /// <inheritdoc/>
  public override string ConnectionString => connectionString;

  /// <summary>Creates a closed connection with the data source's connection string.</summary>
  public new ZoneTreeSqlConnection CreateConnection() => new(connectionString);

  /// <summary>Creates a connection with the data source's connection string and opens it.</summary>
  public new ZoneTreeSqlConnection OpenConnection()
  {
    var c = CreateConnection();
    c.Open();
    return c;
  }

  /// <inheritdoc/>
  protected override DbConnection CreateDbConnection() => CreateConnection();
}
