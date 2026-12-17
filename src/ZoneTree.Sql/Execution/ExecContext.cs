using System.Diagnostics;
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
  List<(DataChunk Chunk, int Row, long Id)> outerRows;
  long nextOuterId;

  KeyBuilder keys;

  // Only recursive CTEs, RETURNING reads of the target and budgeted
  // correlated batches need this state. Keep ordinary statements small.
  sealed class SubqueryState
  {
    public Dictionary<Planning.CteDefinition, ColumnStore> WorkingTables;
    public long ReturningExecutionId;
    public List<HashJoinOp> CachedBuilds;
    public int BuildScopes;
  }

  SubqueryState subqueries;

  SubqueryState Subqueries => subqueries ??= new();

  public ZoneTreeSqlDatabase Database { get; init; }

  public ZoneTreeSqlSession Session { get; init; }

  public Transaction Transaction { get; set; }

  public SqlValue[] Parameters { get; set; } = [];

  public SqlList?[] Lists { get; init; }

  public Dictionary<(int Slot, Catalog.Collation Collation), object> ListSets;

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

  /// <summary>Each transaction attempt needs its own subquery and materialized CTE results.</summary>
  public void NewExecution(Transaction transaction)
  {
    Transaction = transaction;
    ExecutionId = Database.NextExecutionId();
    statementTime = default;
  }

  /// <summary>The session's interrupt and the statement's timeout: long loops check them between chunks of rows.</summary>
  public Interruption Interruption { get; set; }

  /// <summary>EXPLAIN ANALYZE runs the plan: every operator opened records its rows, loops and time (Operator.Profile).</summary>
  public bool Profiling { get; set; }

  /// <summary>
  /// The statement's memory budget and spill files, shared by parallel workers; null when
  /// no limit is set, and then nothing is counted.
  /// </summary>
  public QueryMemory Memory { get; set; }

  /// <summary>Under a budget, keep invariant builds only across rows of the current correlated batch.</summary>
  public readonly struct BuildScope : IDisposable
  {
    readonly SubqueryState state;
    readonly int start;

    public BuildScope(ExecContext context)
    {
      state = context.Subqueries;
      start = state.CachedBuilds?.Count ?? 0;
      ++state.BuildScopes;
    }

    public void Dispose()
    {
      if (state == null)
        return;
      --state.BuildScopes;
      var builds = state.CachedBuilds;
      if (builds == null)
        return;
      for (var i = start; i < builds.Count; ++i)
        builds[i].ReleaseBuild();
      builds.RemoveRange(start, builds.Count - start);
    }
  }

  public bool CacheBuild(HashJoinOp join)
  {
    if (subqueries is not { BuildScopes: > 0 } state)
      return false;
    (state.CachedBuilds ??= []).Add(join);
    return true;
  }

  /// <summary>
  /// In a parallel query's workers: the results of uncorrelated subqueries, computed once
  /// by the first worker that needs one and read by the others.
  /// </summary>
  public System.Collections.Concurrent.ConcurrentDictionary<object, Lazy<object>> SharedSubqueries { get; set; }

  /// <summary>Incremented per execution, so cached subquery results can tell executions apart.</summary>
  public long ExecutionId { get; set; }

  /// <summary>Cache identity for subqueries that read the write target in RETURNING.</summary>
  public long ReturningExecutionId
  {
    get => subqueries?.ReturningExecutionId ?? 0;
    set
    {
      // Parallel workers copy the default id even for ordinary reads.
      if (value != 0 || subqueries != null)
        Subqueries.ReturningExecutionId = value;
    }
  }

  /// <summary>How many triggers and foreign key actions run one inside another (DmlExecutor.EnterTrigger).</summary>
  public int TriggerDepth;

  // Triggers and cascades share the outer statement's unresolved references.
  public List<ZoneTreeSqlSession.PendingKey> ImmediateKeys;

  /// <summary>The table being dropped, including during any nested cascade or trigger.</summary>
  public int DroppingTableId { get; init; }

  public KeyBuilder Keys => keys ??= new();

  /// <summary>The working tables of the recursive CTEs being evaluated.</summary>
  public Dictionary<Planning.CteDefinition, ColumnStore> WorkingTables => Subqueries.WorkingTables ??= [];

  public void PushOuter(DataChunk chunk, int row) => (outerRows ??= []).Add((chunk, row, ++nextOuterId));

  public void PopOuter() => outerRows.RemoveAt(outerRows.Count - 1);

  public (DataChunk Chunk, int Row) OuterRow(int depth)
  {
    var frame = outerRows[^depth];
    return (frame.Chunk, frame.Row);
  }

  // Chunks and row positions are reused. The id identifies the actual row
  // for which a correlated WITH definition was materialized.
  public long OuterRowId(int offset) => outerRows[outerRows.Count - 1 - offset].Id;

  /// <summary>A nested reader evaluates a CTE in its defining scope.</summary>
  public readonly struct OuterScope : IDisposable
  {
    readonly ExecContext context;
    readonly List<(DataChunk, int, long)> saved;

    public OuterScope(ExecContext context, int offset)
    {
      if (offset == 0)
        return;
      this.context = context;
      saved = context.outerRows;
      context.outerRows = saved.GetRange(0, saved.Count - offset);
    }

    public void Dispose()
    {
      if (saved != null)
        context.outerRows = saved;
    }
  }

  public void CheckCancellation() => Interruption.Check();
}

/// <summary>
/// What stops a statement: the session's interrupt, the token of the async method running it, and
/// its deadline when it has a timeout. Parallel workers copy it and share the deadline.
/// </summary>
/// <remarks>
/// The async method's token is read from the session at each check, as it stands while the method
/// runs: a method that steps a statement started by another reads its own token, and outside one
/// there is none. Reading it costs nothing where registering a callback on a cancellable token
/// would allocate per statement.
/// </remarks>
internal readonly struct Interruption(CancellationToken token, StatementDeadline deadline, ZoneTreeSqlSession session = null)
{
  public StatementDeadline Deadline => deadline;

  /// <summary>The session's interrupt for the execution.</summary>
  public CancellationToken Token => token;

  public void Check()
  {
    if (token.IsCancellationRequested || session != null && session.AsyncCancellation.IsCancellationRequested)
      throw ZoneTreeSqlException.Interrupted();
    if (deadline != null && deadline.Expired)
      throw ZoneTreeSqlException.TimedOut(deadline.Limit);
  }
}

/// <summary>
/// A statement's timeout. Each step of its work restarts it: the start, which runs DML, its
/// conflict retries included, and DDL, and each fetch of a chunk of rows; time the caller spends
/// between rows does not count.
/// </summary>
internal sealed class StatementDeadline(TimeSpan limit)
{
  readonly long ticks = (long)Math.Min(limit.TotalSeconds * Stopwatch.Frequency, long.MaxValue / 4);

  long expires;

  public TimeSpan Limit => limit;

  public void Restart() => Volatile.Write(ref expires, Stopwatch.GetTimestamp() + ticks);

  public bool Expired => Stopwatch.GetTimestamp() > Volatile.Read(ref expires);
}
