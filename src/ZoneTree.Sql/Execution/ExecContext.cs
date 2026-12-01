using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Transactions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// What one execution of a statement needs: the transaction, the parameters, and the
/// rows of enclosing queries for correlated subqueries.
/// </summary>
internal sealed class ExecContext
{
  readonly List<(DataChunk Chunk, int Row)> outerRows = [];

  public ZoneSqlDatabase Database { get; init; }

  public ZoneSqlSession Session { get; init; }

  public Transaction Transaction { get; set; }

  public SqlValue[] Parameters { get; set; } = [];

  DateTime statementTime;

  /// <summary>The time 'now' means for the whole statement, as in SQLite; read once, when first needed.</summary>
  public DateTime StatementTime
  {
    get
    {
      if (statementTime == default)
        statementTime = DateTime.UtcNow;
      return statementTime;
    }
    set => statementTime = value;
  }

  /// <summary>Starts a new execution: a new id, and 'now' to be read again.</summary>
  public void NewExecution(long id)
  {
    ExecutionId = id;
    statementTime = default;
  }

  /// <summary>Set by ZoneSqlSession.Interrupt: long loops check it between chunks of rows.</summary>
  public CancellationToken Cancellation { get; set; }

  /// <summary>
  /// In a parallel query's workers: the results of uncorrelated subqueries, computed once
  /// by the first worker that needs one and read by the others.
  /// </summary>
  public System.Collections.Concurrent.ConcurrentDictionary<object, Lazy<object>> SharedSubqueries { get; set; }

  /// <summary>Incremented per execution, so cached subquery results can tell executions apart.</summary>
  public long ExecutionId { get; set; }

  public KeyBuilder Keys { get; } = new();

  /// <summary>The working tables of the recursive CTEs being evaluated.</summary>
  public Dictionary<Planning.CteDefinition, Execution.ColumnStore> WorkingTables { get; } = [];

  public KeyBuilder Keys2 { get; } = new();

  public void PushOuter(DataChunk chunk, int row) => outerRows.Add((chunk, row));

  public void PopOuter() => outerRows.RemoveAt(outerRows.Count - 1);

  public (DataChunk Chunk, int Row) OuterRow(int depth) => outerRows[outerRows.Count - depth];

  public void CheckCancellation() => CheckCancellation(Cancellation);

  public static void CheckCancellation(CancellationToken cancellation)
  {
    if (cancellation.IsCancellationRequested)
      throw ZoneSqlException.Interrupted();
  }
}
