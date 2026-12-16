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
  /// Set by <see cref="ZoneTreeSqlBatch.ExecuteNonQuery"/> and <see cref="ZoneTreeSqlBatch.ExecuteNonQueryAsync"/> only.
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
  /// The transaction the batch belongs to. When set, it must still be active on this
  /// connection. When unset, statements use the connection's current transaction.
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

  /// <summary>
  /// The statements of every command for one reader, with the command that binds each, and the first
  /// command, which owns the reader.
  /// </summary>
  (ZoneTreeSqlCommand First, List<ZoneTreeSqlStatement> Statements, List<ZoneTreeSqlCommand> Owners) Prepared()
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
    return (first, statements, owners);
  }

  /// <summary>One reader over every command's result sets, each bound by its own parameters.</summary>
  public new ZoneTreeSqlDataReader ExecuteReader(CommandBehavior behavior = CommandBehavior.Default)
  {
    var (first, statements, owners) = Prepared();
    var reader = new ZoneTreeSqlDataReader(first, statements, behavior, owners);
    reader.Start();
    first.ActiveReader = reader;
    return reader;
  }

  /// <summary>
  /// Runs the commands as <see cref="ExecuteReader"/> does, up to the first result set, without holding
  /// the thread while a statement waits (see <see cref="ExecuteNonQueryAsync"/>).
  /// </summary>
  protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled<DbDataReader>(cancellationToken) : RunReaderAsync(behavior, cancellationToken);

  async Task<DbDataReader> RunReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
  {
    var (first, statements, owners) = Prepared();
    var reader = new ZoneTreeSqlDataReader(first, statements, behavior, owners);
    await reader.StartAsync(cancellationToken).ConfigureAwait(false);
    first.ActiveReader = reader;
    return reader;
  }

  /// <summary>
  /// Runs the commands as <see cref="ExecuteNonQuery"/> does, without holding the thread while a statement
  /// waits for the writer gate or for the sync of a durable commit. When nothing waits, it completes
  /// synchronously. A token cancelled before the call cancels the task; cancelled while the batch runs, it
  /// interrupts the statement, as <see cref="Cancel"/> does.
  /// </summary>
  public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken = default) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled<int>(cancellationToken) : RunNonQueryAsync(cancellationToken);

  async Task<int> RunNonQueryAsync(CancellationToken cancellationToken)
  {
    var total = 0;
    foreach (var c in commands.Items)
    {
      using var command = Command(c);
      var n = await command.RunNonQueryAsync(cancellationToken).ConfigureAwait(false);
      c.recordsAffected = n;
      if (n > 0)
        total += n;
    }
    return total;
  }

  /// <summary>
  /// Runs the commands as <see cref="ExecuteScalar"/> does, without holding the thread while a statement
  /// waits (see <see cref="ExecuteNonQueryAsync"/>).
  /// </summary>
  public override Task<object> ExecuteScalarAsync(CancellationToken cancellationToken = default) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled<object>(cancellationToken) : RunScalarAsync(cancellationToken);

  async Task<object> RunScalarAsync(CancellationToken cancellationToken)
  {
    object result = null;
    var first = true;
    foreach (var c in commands.Items)
    {
      using var command = Command(c);
      if (first)
      {
        result = await command.RunScalarAsync(cancellationToken).ConfigureAwait(false);
        first = false;
      }
      else
        await command.RunNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
    return result;
  }

  /// <summary>Does nothing: each command's statements are prepared when it runs.</summary>
  public override void Prepare()
  {
  }

  /// <summary>Does nothing; returns a completed task.</summary>
  public override Task PrepareAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <summary>
  /// Interrupts the statements running on the connection, from any thread, as <see cref="ZoneTreeSqlCommand.Cancel"/>
  /// does. The async methods do not call it: their cancellation token stops the statement they run.
  /// </summary>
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
