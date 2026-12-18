using System.Runtime.CompilerServices;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Transactions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql;

/// <summary>
/// A connection to a database: its transaction state and settings. Not thread-safe:
/// use one session per thread at a time.
/// </summary>
public sealed class ZoneTreeSqlSession : IDisposable
{
  // Independent sessions can run nested writes on the same thread through a SQL function.
  internal HashSet<TriggerDef> ActiveTriggers;

  bool explicitActive;

  bool explicitReadOnly;

  bool explicitSnapshot;

  Transaction explicitTx;

  CatalogBuilder pendingCatalog;

  CatalogSnapshot pendingSnapshot;

  List<TableDef> pendingChanged;

  bool holdsDdlGate;

  bool holdsWriterGate;

  internal readonly record struct UndoPoint(int Writes, int Deferred);

  readonly record struct SavepointState(string Name, UndoPoint Mark, bool Started, SequenceRestore.RestorePoint? Sequences,
      CatalogSnapshot Pending, int Changed, CatalogSnapshot Temporary, ReaderScope Readers = null);

  readonly List<SavepointState> savepoints = [];

  // The database shares each parsed statement. Its identity distinguishes statements
  // in the same script without hashing the entire script for every lookup.
  // Only idle items are cached. Scan for the oldest return only on a full-cache
  // miss, so renting and returning a hot item need no list nodes or allocations.
  sealed class IdleCache<T>(int capacity) where T : class
  {
    readonly Dictionary<Statement, (T Item, long Returned)> entries = new(ReferenceEqualityComparer.Instance);
    long clock;

    public T Take(Statement syntax) => entries.Remove(syntax, out var entry) ? entry.Item : null;

    // Return the item left outside the cache, including a duplicate when two
    // commands of the same syntax were in use at once.
    public T Put(Statement syntax, T item)
    {
      T displaced = null;
      if (entries.Count == capacity)
      {
        if (entries.ContainsKey(syntax))
          return item;
        Statement oldest = null;
        long first = long.MaxValue;
        foreach (var (key, entry) in entries)
        {
          if (entry.Returned < first)
          {
            first = entry.Returned;
            oldest = key;
          }
        }
        displaced = Take(oldest);
      }
      return entries.TryAdd(syntax, (item, ++clock)) ? displaced : item;
    }

    public void Clear(Action<T> dispose = null)
    {
      if (dispose != null)
        foreach (var entry in entries.Values)
          dispose(entry.Item);
      entries.Clear();
    }
  }

  readonly IdleCache<ZoneTreeSqlStatement> statementCache = new(256);

  bool disposed;

  internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);

  internal ZoneTreeSqlSession(ZoneTreeSqlDatabase database)
  {
    Database = database;
    Synchronous = database.Options.Synchronous;
    ForeignKeys = database.Options.ForeignKeys;
    busyTimeout = WithinBusyTimeoutRange(database.Options.BusyTimeout);
    queryMemoryLimit = Math.Max(0, database.Options.QueryMemoryLimit);
  }

  long queryMemoryLimit;

  /// <summary>
  /// The memory each statement execution of this session may use for the rows it holds, in
  /// bytes; PRAGMA query_memory_limit sets it too. Past it, sorts, hash aggregates, hash joins,
  /// DISTINCT and set operations spill to disk with the same results, as do the query of CREATE
  /// TABLE ... AS SELECT and the sort of a new index's entries, and anything else that holds rows
  /// fails with <see cref="ZoneTreeSqlErrorCode.NoMem"/>. 0 sets no limit. Starts at
  /// <see cref="ZoneTreeSqlOptions.QueryMemoryLimit"/>.
  /// </summary>
  /// <remarks>
  /// Under <see cref="ZoneTreeSqlRestrictions.MaxQueryMemoryLimit"/> it reads as at most the cap, no
  /// limit included, and a value past the cap, or 0, fails with <see cref="ZoneTreeSqlErrorCode.Auth"/>.
  /// </remarks>
  public long QueryMemoryLimit
  {
    get
    {
      var cap = restrictions?.MaxQueryMemoryLimit ?? 0;
      return cap > 0 && (queryMemoryLimit == 0 || queryMemoryLimit > cap) ? cap : queryMemoryLimit;
    }
    set
    {
      ArgumentOutOfRangeException.ThrowIfNegative(value);
      restrictions?.AuthorizeQueryMemoryLimit(value, "a query memory limit of");
      queryMemoryLimit = value;
    }
  }

  /// <summary>
  /// A memory budget for one statement execution under <see cref="QueryMemoryLimit"/>, which the caller
  /// disposes, deleting its spill files; null without a limit, so nothing is counted.
  /// </summary>
  internal QueryMemory NewQueryMemory()
  {
    var limit = QueryMemoryLimit;
    var forced = Database.Options.ForceQueryMemoryLimit;
    return limit > 0 || forced > 0 ? new QueryMemory(limit, forced, Database.TempDirectory, Database) : null;
  }

  /// <summary>Set by the property or PRAGMA threads; 0 follows the database's option.</summary>
  int maxDegreeOfParallelism;

  /// <summary>
  /// The threads one statement execution of this session may run on: aggregates, sorts, joins'
  /// build sides and window functions over large scans, and the scans of CREATE INDEX, ANALYZE
  /// and the truncate's count, split into key ranges read in parallel. 1 runs them serially.
  /// PRAGMA threads reads and sets it as SQLite's auxiliary threads, one less. Until set it
  /// follows <see cref="ZoneTreeSqlOptions.MaxDegreeOfParallelism"/>. It is read when a statement
  /// runs, so a prepared statement follows a change at its next execution.
  /// </summary>
  /// <remarks>
  /// Under <see cref="ZoneTreeSqlRestrictions.MaxDegreeOfParallelism"/> it reads as at most the cap,
  /// and a value past the cap fails with <see cref="ZoneTreeSqlErrorCode.Auth"/>. A value below 1 or
  /// above 1,024, the bound the database's option is read within, throws
  /// <see cref="ArgumentOutOfRangeException"/>; PRAGMA threads takes 0 to 1,023.
  /// </remarks>
  public int MaxDegreeOfParallelism
  {
    get
    {
      var degree = maxDegreeOfParallelism > 0 ? maxDegreeOfParallelism : Database.Options.DegreeOfParallelism;
      var cap = restrictions?.MaxDegreeOfParallelism ?? 0;
      return cap > 0 && degree > cap ? cap : degree;
    }
    set
    {
      ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
      ArgumentOutOfRangeException.ThrowIfGreaterThan(value, ZoneTreeSqlOptions.DegreeOfParallelismLimit);
      restrictions?.AuthorizeDegreeOfParallelism(value, "a degree of parallelism of", 0);
      maxDegreeOfParallelism = value;
    }
  }

  ZoneTreeSqlRestrictions restrictions;

  /// <summary>
  /// What the host does not let this session's SQL do: reach files, change settings of the whole
  /// database, leave read-only, or raise its memory limit or degree of parallelism past a cap. A
  /// refused statement fails with <see cref="ZoneTreeSqlErrorCode.Auth"/>. Null, the default,
  /// restricts nothing. Only the host sets it: the session's SQL cannot change it, and
  /// <see cref="Reset"/> keeps it. It applies from the next statement execution, to statements
  /// already prepared too.
  /// </summary>
  public ZoneTreeSqlRestrictions Restrictions
  {
    get => restrictions;
    set => restrictions = value;
  }

  /// <summary>
  /// What runs this session's administration statements, such as CREATE DATABASE, KILL SESSION or SHUTDOWN: a
  /// server sets it on each session it opens, so that it knows which session asks. Null, the default, runs none:
  /// they fail as not supported. Only the host sets it, and <see cref="Reset"/> keeps it.
  /// </summary>
  public IZoneTreeSqlAdministration Administration { get; set; }

  /// <summary>The database the session belongs to.</summary>
  public ZoneTreeSqlDatabase Database { get; }

  /// <summary>NORMAL or FULL. OFF is chosen when the database opens.</summary>
  public SynchronousMode Synchronous { get; set; }

  /// <summary>
  /// PRAGMA case_sensitive_like: LIKE is case-sensitive. False by default: LIKE ignores the case
  /// of ASCII letters, as in SQLite. A statement reads it when it starts: a plan bound with the
  /// other value, of a prepared or a cached statement, or of a trigger, binds again.
  /// </summary>
  public bool CaseSensitiveLike { get; set; }

  /// <summary>PRAGMA number_type for new columns declared as bare NUMBER.
  /// Null means the importer must choose a type before creating the column.</summary>
  internal SqlType NumberType { get; set; }

  /// <summary>
  /// PRAGMA foreign_keys: enforces foreign key constraints. Starts at
  /// <see cref="ZoneTreeSqlOptions.ForeignKeys"/>. Change it only outside a transaction.
  /// </summary>
  public bool ForeignKeys
  {
    get;
    set
    {
      if (InTransaction && value != field)
        throw ZoneTreeSqlException.Error("Change PRAGMA foreign_keys before starting a transaction or after it ends");
      field = value;
    }
  }

  /// <summary>
  /// PRAGMA defer_foreign_keys: every foreign key is checked when the transaction
  /// commits. It turns off when the transaction ends, as in SQLite.
  /// </summary>
  public bool DeferForeignKeys { get; set; }

  internal void EndForeignKeyChecks()
  {
    deferredKeys = null;
    DeferForeignKeys = false;
  }

  /// <summary>A possible violation to check at statement end or commit.</summary>
  internal readonly record struct PendingKey(TableDef Child, ForeignKeyDef Key, SqlValue[] Values, int ParentId)
  {
    // The same constraint may be queued by either side. Keep distinct types
    // separate and compare the actual values, including embedded zero bytes.
    public bool Equals(PendingKey other)
    {
      if (Key != other.Key || Child != other.Child || ParentId != other.ParentId)
        return false;
      for (var i = 0; i < Values.Length; ++i)
        if (Values[i].Type != other.Values[i].Type ||
            Expressions.Comparison.Compare(Values[i], other.Values[i], Collation.Binary) != 0 ||
            Expressions.Comparison.DifferentNumericRepresentation(Values[i], other.Values[i]))
          return false;
      return true;
    }

    public override int GetHashCode()
    {
      var hash = new HashCode();
      hash.Add(Key);
      hash.Add(ParentId);
      foreach (ref readonly var value in Values.AsSpan())
        hash.Add(HyperLogLog.Hash(in value));
      return hash.ToHashCode();
    }
  }

  List<PendingKey> deferredKeys;

  internal void QueueKey(ExecContext context, TableDef child, ForeignKeyDef key, SqlValue[] values,
      int parentId, ForeignKeyAction action = ForeignKeyAction.NoAction)
  {
    var pending = new PendingKey(child, key, values, parentId);
    if (DeferForeignKeys || (key.Deferred && action != ForeignKeyAction.Restrict))
      (deferredKeys ??= []).Add(pending);
    else if (action == ForeignKeyAction.Restrict)
      throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.ForeignKey, "FOREIGN KEY constraint failed");
    else
      (context.ImmediateKeys ??= []).Add(pending);
  }

  /// <summary>Checks the deferred foreign keys against the transaction's rows; throws when one is violated.</summary>
  void CheckDeferredKeys(Transaction tx, CatalogSnapshot mainSchema = null, CatalogSnapshot tempSchema = null)
  {
    if (deferredKeys == null || deferredKeys.Count == 0)
      return;
    var context = new ExecContext { Database = Database, Session = this };
    context.NewExecution(tx);
    CheckKeys(context, deferredKeys, mainSchema, tempSchema);
    deferredKeys = null;
  }

  internal void CheckKeys(ExecContext context, List<PendingKey> keys, CatalogSnapshot mainSchema = null, CatalogSnapshot tempSchema = null)
  {
    ForeignKeyEnforcer main = null, temp = null;
    var seen = keys.Count > 1 ? new HashSet<PendingKey>() : null;
    foreach (var entry in keys)
    {
      context.CheckCancellation();
      if (seen != null && !seen.Add(entry))
        continue;
      // A TEMP trigger can write across schemas during a DROP cascade.
      // Only the schema being changed has an unpublished replacement.
      ref var enforcer = ref (entry.Child.Temporary ? ref temp : ref main);
      enforcer ??= new ForeignKeyEnforcer(Database, (entry.Child.Temporary ? tempSchema : mainSchema) ?? ConstraintCatalog(entry.Child.Temporary));
      if (enforcer.Violated(entry.Child, entry.Key, entry.Values, context, entry.ParentId))
        throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.ForeignKey, "FOREIGN KEY constraint failed");
    }
  }

  TimeSpan busyTimeout;

  /// <summary>
  /// How long a statement retries conflicts or waits for a lock before it fails: from zero to
  /// <see cref="int.MaxValue"/> milliseconds, about 24.8 days, the range of SQLite's busy timeout. Starts at
  /// <see cref="ZoneTreeSqlOptions.BusyTimeout"/>, brought within the range; PRAGMA busy_timeout sets it in
  /// milliseconds. A value outside the range throws <see cref="ArgumentOutOfRangeException"/>.
  /// </summary>
  public TimeSpan BusyTimeout
  {
    get => busyTimeout;
    set
    {
      ArgumentOutOfRangeException.ThrowIfLessThan(value, TimeSpan.Zero);
      ArgumentOutOfRangeException.ThrowIfGreaterThan(value, MaxBusyTimeout);
      busyTimeout = value;
    }
  }

  /// <summary>The longest <see cref="BusyTimeout"/>: SQLite's, an int of milliseconds, which the waits take.</summary>
  internal static readonly TimeSpan MaxBusyTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

  /// <summary>A busy timeout option brought within the range of <see cref="BusyTimeout"/>.</summary>
  internal static TimeSpan WithinBusyTimeoutRange(TimeSpan timeout) =>
      timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout > MaxBusyTimeout ? MaxBusyTimeout : timeout;

  /// <summary>
  /// The rowid of the last row an INSERT of this session added to a rowid table, as
  /// last_insert_rowid() returns it; 0 before the first.
  /// </summary>
  public long LastInsertRowid { get; internal set; }

  /// <summary>The rows the last INSERT, UPDATE or DELETE of this session changed, as changes() returns them.</summary>
  public long Changes { get; internal set; }

  /// <summary>The rows every INSERT, UPDATE and DELETE of this session changed, as total_changes() returns them.</summary>
  public long TotalChanges { get; internal set; }

  /// <summary>True while an explicit transaction is open: from BEGIN to COMMIT or ROLLBACK.</summary>
  public bool InTransaction => explicitActive;

  bool ReadOnlyTransaction => explicitActive && (explicitReadOnly || explicitTx is { IsReadOnly: true });

  // BEGIN is lazy. Track transaction boundaries independently of the
  // storage transaction, including SQL and session resets.
  internal long TransactionVersion { get; private set; }

  bool readOnly;

  /// <summary>
  /// Refuses changes to the database, as SQLite's PRAGMA query_only: INSERT, UPDATE, DELETE,
  /// DDL (TEMP objects too), ANALYZE and VACUUM fail with <see cref="ZoneTreeSqlErrorCode.ReadOnly"/>,
  /// while queries, transactions, savepoints and VACUUM INTO run. Always true on a database
  /// opened read-only, and under <see cref="ZoneTreeSqlRestrictions.ReadOnly"/>, where setting it to
  /// false fails with <see cref="ZoneTreeSqlErrorCode.Auth"/>.
  /// </summary>
  public bool ReadOnly
  {
    get => readOnly || Database.IsReadOnly || restrictions is { ReadOnly: true };
    set
    {
      if (!value && restrictions is { ReadOnly: true })
        throw ZoneTreeSqlRestrictions.NotAuthorized("the session is read-only");
      readOnly = value;
    }
  }

  internal void EnsureWritable()
  {
    if (ReadOnly)
      throw ZoneTreeSqlException.ReadOnlyDatabase();
    // Check before DDL takes the schema gate and before ANALYZE writes
    // statistics outside the transaction's row store.
    if (ReadOnlyTransaction)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.ReadOnly, "attempt to write a readonly transaction");
  }

  // ───────────────────────────── Interrupts ─────────────────────────────

  CancellationTokenSource interrupt = new();

  /// <summary>
  /// Stops the statements running in this session; safe to call from any thread, such as a
  /// Ctrl+C handler. Each fails with <see cref="ZoneTreeSqlErrorCode.Interrupt"/> at its next check,
  /// which comes between chunks of rows. An interrupted statement fails as any other does: in
  /// an explicit transaction its own changes are undone and the transaction stays open. A
  /// statement that starts after the call runs as usual.
  /// </summary>
  public void Interrupt() => Volatile.Read(ref interrupt).Cancel();

  /// <summary>
  /// The cancellation of a statement execution that starts now. An interrupt that came while
  /// no statement ran does not stop it: the used source is replaced.
  /// </summary>
  internal CancellationToken StartExecution()
  {
    var source = interrupt;
    if (source.IsCancellationRequested)
    {
      source = new CancellationTokenSource();
      Volatile.Write(ref interrupt, source);
    }
    return source.Token;
  }

  // ───────────────────────────── Async execution ─────────────────────────────
  //
  // The async methods run a statement's work synchronously, as the synchronous methods do, and
  // await only what would block the thread: the writer gate in serialized-writer mode, taken
  // before the work, and the sync of a durable commit. ZoneTree decides a durable commit before
  // its sync, so the work finishes its bookkeeping as for a commit that returned, and leaves the
  // sync for the method to await before it returns (docs/design.md §5.5). DDL commits under the
  // schema lock held exclusive, which a thread owns, and keeps blocking: it is rare.

  /// <summary>Set while an async method runs its synchronous part: a durable DML commit then defers its sync.</summary>
  bool deferSync;

  /// <summary>
  /// The running async method's token, which the interruption checks of its statements read
  /// (<see cref="Interruption"/>): a cancelled one stops them as <see cref="Interrupt"/> does.
  /// </summary>
  CancellationToken asyncCancellation;

  internal CancellationToken AsyncCancellation => asyncCancellation;

  /// <summary>
  /// The sync of the durable commit the async method's statement left, and its transaction; null when none.
  /// <see cref="AwaitSync"/> takes it, so the sync ends once.
  /// </summary>
  DeferredSync pendingSync;

  sealed class DeferredSync(Transaction transaction, Task<bool> sync)
  {
    public readonly Transaction Transaction = transaction;

    public readonly Task<bool> Sync = sync;
  }

  /// <summary>The gate the pending commit's transaction held, released once the commit is visible.</summary>
  bool releaseWriterGateAfterSync;

  /// <summary>Taken by an async method for the statement it runs, which claims it in <see cref="AcquireWriterGate"/>.</summary>
  bool writerGateAhead;

  internal bool HasPendingSync => pendingSync != null;

  /// <summary>
  /// Starts an async method's synchronous part, which the returned scope ends: durable DML commits
  /// defer their sync (<see cref="AwaitSync"/>), the interruption checks of the work read the token,
  /// which stops it as <see cref="Interrupt"/> does, and at the end a writer gate taken ahead that no
  /// statement claimed is released. Nothing is registered on the token, so a cancellable one costs
  /// nothing.
  /// </summary>
  internal AsyncScope EnterAsync(CancellationToken cancellationToken) => new(this, cancellationToken);

  internal readonly struct AsyncScope : IDisposable
  {
    readonly ZoneTreeSqlSession session;

    readonly bool outerDeferSync;

    readonly CancellationToken outerCancellation;

    public AsyncScope(ZoneTreeSqlSession session, CancellationToken cancellationToken)
    {
      this.session = session;
      outerDeferSync = session.deferSync;
      outerCancellation = session.asyncCancellation;
      session.deferSync = true;
      session.asyncCancellation = cancellationToken;
    }

    public void Dispose()
    {
      session.deferSync = outerDeferSync;
      session.asyncCancellation = outerCancellation;
      session.ReleaseWriterGateAhead();
    }
  }

  /// <summary>
  /// Awaits the sync of the durable commit the async method's statement left, then finishes the commit
  /// as a blocking one finishes after its sync: the row cache learns it, the ZoneTree transaction ends,
  /// and the writer gate the transaction held is released.
  /// </summary>
  /// <remarks>
  /// The session's bookkeeping ran as for a commit that returned. A failed sync throws here, and leaves
  /// the commit in doubt and the database refusing commits until it reopens, as a blocking commit does.
  /// </remarks>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
  internal async ValueTask AwaitSync()
  {
    // Taken before the await: a call that overlaps this one on the session, which is misuse, finds no
    // sync to end again.
    var pending = Interlocked.Exchange(ref pendingSync, null);
    if (pending == null)
      return;
    var committed = false;
    try
    {
      committed = await pending.Sync.ConfigureAwait(false);
    }
    finally
    {
      try
      {
        pending.Transaction.EndSync(committed);
      }
      finally
      {
        Database.EndDeferredSync();
        if (releaseWriterGateAfterSync)
        {
          releaseWriterGateAfterSync = false;
          ReleaseWriterGate();
        }
      }
    }
    // ZoneTree reports a conflict before the sync, so a deferred commit ends committed or failed.
    if (!committed)
      throw ZoneTreeSqlException.Conflict();
  }

  /// <summary>
  /// Whether a statement takes the writer gate in serialized-writer mode, so an async method can await
  /// it first: autocommit DML, BEGIN IMMEDIATE and EXCLUSIVE, SAVEPOINT, the first write of a
  /// transaction, and EXPLAIN ANALYZE of such DML, which runs it. DDL acquires its gates together
  /// synchronously. Also left out is an autocommit
  /// DELETE without WHERE, which may run as a truncate, which takes no writer gate (<see cref="TryTruncate"/>).
  /// </summary>
  internal bool NeedsWriterGate(Statement syntax)
  {
    if (holdsWriterGate || ReadOnly || Database.Options.WriteConcurrency != WriteConcurrency.Serialized)
      return false;
    // A read-only transaction refuses the write before the gate.
    var writable = !ReadOnlyTransaction;
    return syntax switch
    {
      InsertStatement or UpdateStatement or SavepointStatement => writable,
      DeleteStatement d => writable && (explicitActive || d.Where != null || d.Returning != null || d.OrderBy != null || d.Limit != null),
      BeginStatement b => !explicitActive && b.Mode != TransactionMode.Deferred && !b.ReadOnly,
      ExplainStatement { Analyze: true } e => NeedsWriterGate(e.Statement),
      _ => false,
    };
  }

  /// <summary>
  /// Takes the writer gate ahead of the statement an async method runs, without holding the thread:
  /// the statement's <see cref="AcquireWriterGate"/> finds it held and claims it. The wait honors the
  /// busy timeout and fails as the synchronous one does, with <see cref="ZoneTreeSqlErrorCode.Busy"/>;
  /// a cancelled token stops it with <see cref="ZoneTreeSqlErrorCode.Interrupt"/>.
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
  internal async ValueTask TakeWriterGateAheadAsync(CancellationToken cancellationToken)
  {
    bool taken;
    try
    {
      taken = await Database.WriterGate.WaitAsync(BusyTimeout, cancellationToken).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw ZoneTreeSqlException.Interrupted();
    }
    if (!taken)
      throw WriterGateBusy();
    holdsWriterGate = true;
    writerGateAhead = true;
  }

  /// <summary>Releases a writer gate taken ahead that no statement claimed.</summary>
  internal void ReleaseWriterGateAhead()
  {
    if (!writerGateAhead)
      return;
    writerGateAhead = false;
    ReleaseWriterGate();
  }

  /// <summary>The session's TEMP tables, indexes, views and triggers.</summary>
  CatalogSnapshot temporary = CatalogSnapshot.Empty;

  /// <summary>The TEMP objects when the explicit transaction began, restored by ROLLBACK.</summary>
  CatalogSnapshot temporaryAtBegin;

  CatalogSnapshot mergedShared;

  CatalogSnapshot mergedTemporary;

  CatalogSnapshot merged;

  // REFERENCES always names a table in the declaring table's own schema.
  internal CatalogSnapshot ConstraintCatalog(bool temp) => temp ? temporary : pendingSnapshot ?? Database.Catalog;

  bool HasTemporary => temporary.Tables.Count + temporary.Views.Count + temporary.Indexes.Count + temporary.Triggers.Count > 0;

  /// <summary>
  /// The catalog statements bind against: the database's, with this session's TEMP objects
  /// over it, as SQLite searches the temp schema first.
  /// </summary>
  internal CatalogSnapshot Catalog
  {
    get
    {
      var shared = pendingSnapshot ?? Database.Catalog;
      if (!HasTemporary)
        return shared;
      if (!ReferenceEquals(mergedShared, shared) || !ReferenceEquals(mergedTemporary, temporary))
      {
        if (temporary.Triggers.Count != 0 && !ReferenceEquals(mergedShared, shared))
          RetireDroppedTriggers(shared);
        merged = WithTemporary(shared, temporary);
        mergedShared = shared;
        mergedTemporary = temporary;
      }
      return merged;
    }
  }

  /// <summary>The published catalog when the explicit transaction took its snapshot.</summary>
  CatalogSnapshot explicitCatalog;

  /// <summary>
  /// The catalog schema reads (sqlite_schema and the schema PRAGMAs) see. In an explicit transaction it is the
  /// one its snapshot saw, with the transaction's own changes, so a dump lists the schema of the rows it reads;
  /// statements still bind against <see cref="Catalog"/>.
  /// </summary>
  internal CatalogSnapshot SchemaCatalog
  {
    get
    {
      var snapshot = explicitCatalog;
      if (snapshot == null || pendingSnapshot != null || ReferenceEquals(snapshot, Database.Catalog))
        return Catalog;
      return HasTemporary ? WithTemporary(snapshot, temporary) : snapshot;
    }
  }

  internal static CatalogSnapshot WithTemporary(CatalogSnapshot shared, CatalogSnapshot temporary)
  {
    var b = shared.ToBuilder();
    foreach (var (name, t) in temporary.Tables)
    {
      b.Views.Remove(name);
      b.Tables[name] = t;
    }
    foreach (var (name, i) in temporary.Indexes)
      b.Indexes[name] = i;
    foreach (var (name, v) in temporary.Views)
    {
      b.Tables.Remove(name);
      b.Views[name] = v;
    }
    foreach (var (name, t) in temporary.Triggers)
      b.Triggers[name] = t;
    return b.Build(shared, temporary);
  }

  // A DROP in this or another session can retire the main target of a
  // temporary trigger. Check identities, since a rename preserves the target.
  void RetireDroppedTriggers(CatalogSnapshot shared)
  {
    CatalogBuilder changed = null;
    foreach (var trigger in temporary.Triggers.Values)
    {
      var target = trigger.TargetId;
      if (target >= ZoneTreeSqlDatabase.TemporaryIdStart ||
          shared.FindTable(trigger.Table)?.ObjectId == target || shared.FindView(trigger.Table)?.ObjectId == target)
        continue;
      if (shared.Tables.Values.Any(t => t.ObjectId == target) || shared.Views.Values.Any(v => v.ObjectId == target))
        continue;
      (changed ??= temporary.ToBuilder()).Triggers.Remove(trigger.Name);
    }
    if (changed != null)
      temporary = changed.Build();
  }

  /// <summary>Whether DDL creates, changes or drops a TEMP object.</summary>
  bool IsTemporaryDdl(Statement statement)
  {
    var name = statement switch
    {
      CreateTableStatement t => t.Name,
      CreateViewStatement v => v.Name,
      CreateTriggerStatement t => t.Name,
      CreateIndexStatement i => i.Name,
      DropStatement d => d.Name,
      AlterTableStatement a => a.Table,
      ReindexStatement r => r.Name,
      _ => null,
    };
    var temporaryKeyword = statement is CreateTableStatement { Temporary: true }
        or CreateViewStatement { Temporary: true } or CreateTriggerStatement { Temporary: true };
    if (name?.Schema is { } schema)
    {
      if (schema.Equals("temp", StringComparison.OrdinalIgnoreCase) || schema.Equals("temporary", StringComparison.OrdinalIgnoreCase))
        return true;
      if (!schema.Equals("main", StringComparison.OrdinalIgnoreCase))
        throw ZoneTreeSqlException.Error($"unknown database {schema}");
      if (temporaryKeyword)
        throw ZoneTreeSqlException.Error("temporary objects must be created in the temp schema");
      return false;
    }
    if (temporaryKeyword)
      return true;
    return statement switch
    {
      CreateTriggerStatement s => temporary.Tables.ContainsKey(s.Table) || temporary.Views.ContainsKey(s.Table),
      CreateIndexStatement s => temporary.Tables.ContainsKey(s.Table) || temporary.Views.ContainsKey(s.Table),
      DropStatement s => s.Kind switch
      {
        // Tables and views share a namespace. A wrong object kind in TEMP
        // must never redirect an unqualified operation to main.
        ObjectKind.Table or ObjectKind.View => temporary.Tables.ContainsKey(s.Name.Name) || temporary.Views.ContainsKey(s.Name.Name),
        ObjectKind.Index => temporary.Indexes.ContainsKey(s.Name.Name),
        _ => temporary.Triggers.ContainsKey(s.Name.Name),
      },
      ReindexStatement { Name: { } target } => !Collations.TryParse(target.Name, out _) &&
          (temporary.Tables.ContainsKey(target.Name) || temporary.Indexes.ContainsKey(target.Name)),
      AlterTableStatement s => temporary.Tables.ContainsKey(s.Table.Name) || temporary.Views.ContainsKey(s.Table.Name),
      _ => false,
    };
  }

  /// <summary>
  /// TEMP DDL: changes only this session's objects, so it takes no DDL gate and publishes
  /// nothing. Its row writes (a DROP's deletions, an index's entries) are transactional.
  /// </summary>
  void ExecuteTemporaryDdl(Statement statement, string sql, Interruption interruption = default, ZoneTreeSqlStatement command = null)
  {
    var visible = Catalog;
    // TEMP starts from the shared empty snapshot. Its checks, backfills and
    // cascades bind against TEMP alone but use the database's functions.
    var builder = new CatalogBuilder(temporary, visible.Functions);
    CatalogSnapshot next;
    var changed = new List<TableDef>();
    var autocommit = !explicitActive;
    var tx = autocommit ? new Transaction(Database.Store, false, false, recordUndo: false) : ExplicitTransaction(write: true);
    var mark = autocommit ? default : MarkUndo(tx);
    try
    {
      if (autocommit)
        deferredKeys = null;
      // Reset and Dispose discard the entire TEMP schema. Only an explicit
      // SQL command should run referential actions and their triggers.
      new DdlExecutor(Database, tx, builder, sql, changed, temp: true, visible: visible)
          { Interruption = interruption, Session = command == null ? null : this }.Execute(statement, command);
      next = builder.Build();
      if (autocommit)
      {
        CheckDeferredKeys(tx, tempSchema: next);
        // TEMP cascades can fire triggers that write shared tables.
        var committed = tx.HasWriteDependencies ? CommitWrite(tx, allowDeferredSync: false) : tx.TryCommit(Durable);
        if (!committed)
          throw ZoneTreeSqlException.Conflict();
      }
    }
    catch (ZoneTreeSqlException e) when (!autocommit && e.Resolution == ConflictAction.Rollback)
    {
      Rollback();
      throw;
    }
    catch
    {
      if (autocommit)
        tx.Rollback();
      else
        UndoTo(tx, mark);
      throw;
    }
    finally
    {
      if (!autocommit && !tx.IsEnded && !KeepsUndo)
        tx.ReleaseUndo(mark.Writes);
    }
    foreach (var t in temporary.Tables.Values)
    {
      if (!next.Tables.TryGetValue(t.Name, out var now) || !ReferenceEquals(now, t))
        t.IsCurrent = false;
    }
    temporary = next;
  }

  /// <summary>Drops every TEMP table, when the session closes.</summary>
  void DropTemporary()
  {
    if (!HasTemporary)
      return;
    foreach (var name in temporary.Tables.Keys.ToList())
    {
      try
      {
        ExecuteTemporaryDdl(new DropStatement { Kind = ObjectKind.Table, Name = new ObjectName { Name = name }, IfExists = true }, "");
      }
      catch (ZoneTreeSqlException)
      {
        // Rows left behind are dropped when the database next opens.
      }
    }
    temporary = CatalogSnapshot.Empty;
    mergedShared = mergedTemporary = merged = null;
  }

  internal bool Durable => Synchronous == SynchronousMode.Full;

  Transaction cachedRead;

  long cachedReadStarted;

  /// <summary>
  /// A read-only transaction for an autocommit query. While no commit happened since the
  /// session's previous one began, that one is reused: it reads the same snapshot a new
  /// one would, and beginning a transaction costs about 150 ns of a point read
  /// (docs/perf.md). A snapshot older than a second is not reused, so an idle session
  /// pins old versions only briefly.
  /// </summary>
  internal Transaction AcquireReadTransaction()
  {
    var tree = Database.Store.Tree;
    var cached = cachedRead;
    if (cached != null)
    {
      cachedRead = null;
      if (cached.SnapshotTimestamp == tree.Maintenance.LastCommitTimestamp &&
          Environment.TickCount64 - cachedReadStarted < 1000)
        return cached;
      cached.Rollback();
    }
    cachedReadStarted = Environment.TickCount64;
    return new Transaction(Database.Store, readOnly: true, snapshotIsolation: false, recordUndo: false);
  }

  internal void ReleaseReadTransaction(Transaction tx)
  {
    if (cachedRead == null && !disposed && tx.IsReadOnly && !tx.IsEnded)
    {
      cachedRead = tx;
      return;
    }
    tx.Rollback();
  }

  /// <summary>Ends the cached read snapshot, so the session pins no versions while idle.</summary>
  public void ReleaseCachedSnapshot()
  {
    cachedRead?.Rollback();
    cachedRead = null;
  }

  /// <summary>
  /// Ends a read-only explicit transaction, for COMMIT and ROLLBACK alike, since it wrote nothing; but the
  /// statements still in the middle of an execution that reads in it keep it, each as an autocommit query keeps
  /// its own, and read on to their end, as in SQLite. The last of them ends it.
  /// </summary>
  void EndReadOnly(Transaction tx)
  {
    var kept = false;
    for (var s = running; s != null; s = s.NextRunning)
      kept |= s.KeepTransaction(tx);
    if (!kept)
      tx.Rollback();
  }

  /// <summary>Whether a statement in the middle of an execution keeps a transaction as its own.</summary>
  internal bool KeepsTransaction(Transaction tx)
  {
    for (var s = running; s != null; s = s.NextRunning)
    {
      if (s.Keeps(tx))
        return true;
    }
    return false;
  }

  Statement ParseOne(string sql)
  {
    ObjectDisposedException.ThrowIf(disposed, this);
    var statements = Database.Parse(sql);
    if (statements.Count != 1)
      throw ZoneTreeSqlException.Error(statements.Count == 0 ? "no statement to prepare" : "Prepare takes one statement; use Execute for several");
    return statements[0];
  }

  /// <summary>Prepares one statement.</summary>
  public ZoneTreeSqlStatement Prepare(string sql) => new(this, sql, ParseOne(sql));

  /// <summary>
  /// Borrows one prepared statement from the session's cache. Dispose the lease after use.
  /// Do not dispose or keep the statement itself. Its bindings and timeout are cleared on return.
  /// </summary>
  public StatementLease LeaseStatement(string sql) => new(RentStatement(sql, ParseOne(sql)));

  /// <summary>Exclusive use of a cached statement until the lease is disposed.</summary>
  public readonly struct StatementLease : IDisposable
  {
    readonly ZoneTreeSqlStatement statement;
    readonly long generation;

    internal StatementLease(ZoneTreeSqlStatement statement)
    {
      this.statement = statement;
      generation = ++statement.LeaseGeneration;
    }

    /// <summary>The borrowed statement. Only valid while this lease is active.</summary>
    public ZoneTreeSqlStatement Statement => statement != null && statement.LeaseGeneration == generation
        ? statement : throw new ObjectDisposedException(nameof(StatementLease));

    /// <summary>Resets the statement and returns it to its session.</summary>
    public void Dispose()
    {
      if (statement == null || statement.LeaseGeneration != generation) return;
      ++statement.LeaseGeneration;
      statement.Session.ReturnStatement(statement);
    }
  }

  /// <summary>Prepares every statement of a script, in order. The caller disposes them.</summary>
  public List<ZoneTreeSqlStatement> PrepareScript(string sql)
  {
    ObjectDisposedException.ThrowIf(disposed, this);
    return Database.Parse(sql).Select(s => new ZoneTreeSqlStatement(this, sql, s)).ToList();
  }

  /// <summary>Runs every statement of the text; returns the rows the last DML statement changed.</summary>
  public long Execute(string sql, params object[] parameters)
  {
    ObjectDisposedException.ThrowIf(disposed, this);
    long changes = 0;
    foreach (var statement in Database.Parse(sql))
    {
      var s = RentStatement(sql, statement);
      try
      {
        s.BindAll(parameters);
        var changed = s.Execute();
        if (IsDml(s))
          changes = changed;
      }
      finally
      {
        ReturnStatement(s);
      }
    }
    return changes;
  }

  /// <summary>
  /// Runs every statement of the text as <see cref="Execute(string, object[])"/> does, without holding the
  /// thread while a statement waits for the writer gate or for the sync of a durable commit
  /// (<see cref="ZoneTreeSqlStatement.ExecuteAsync"/>). Each statement's commit is durable and visible
  /// before the next one runs. When nothing waits, it completes synchronously and allocates no task.
  /// </summary>
  public ValueTask<long> ExecuteAsync(string sql, params object[] parameters) => ExecuteAsync(sql, CancellationToken.None, parameters);

  /// <summary>
  /// Runs every statement of the text as <see cref="ExecuteAsync(string, object[])"/> does. A token
  /// cancelled before a statement starts fails it with <see cref="ZoneTreeSqlErrorCode.Interrupt"/>, and one
  /// cancelled while a statement works interrupts it as <see cref="Interrupt"/> does.
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  public async ValueTask<long> ExecuteAsync(string sql, CancellationToken cancellationToken, params object[] parameters)
  {
    ObjectDisposedException.ThrowIf(disposed, this);
    long changes = 0;
    var statements = Database.Parse(sql);
    for (var i = 0; i < statements.Count; ++i)
    {
      var s = RentStatement(sql, statements[i]);
      try
      {
        s.BindAll(parameters);
        var changed = await s.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        if (IsDml(s))
          changes = changed;
      }
      finally
      {
        ReturnStatement(s);
      }
    }
    return changes;
  }

  /// <summary>Whether a statement's changes are what Execute reports: INSERT, UPDATE and DELETE.</summary>
  static bool IsDml(ZoneTreeSqlStatement s) =>
      s.Kind is ZoneTreeSqlStatementKind.Insert or ZoneTreeSqlStatementKind.Update or ZoneTreeSqlStatementKind.Delete;

  /// <summary>Runs a query and returns the first column of the first row, or null.</summary>
  public object ExecuteScalar(string sql, params object[] parameters)
  {
    ThrowIfDisposed();
    object result = null;
    var statements = Database.Parse(sql);
    for (var i = 0; i < statements.Count; ++i)
    {
      var s = RentStatement(sql, statements[i]);
      try
      {
        s.BindAll(parameters);
        if (i == statements.Count - 1)
        {
          if (s.Step() && s.ColumnCount > 0)
            result = s.GetValue(0).ToObject();
          s.Reset();
        }
        else
          s.Execute();
      }
      finally
      {
        ReturnStatement(s);
      }
    }
    return result is DBNull ? null : result;
  }

  /// <summary>A prepared statement for this syntax from the session's cache, or a new one.</summary>
  internal ZoneTreeSqlStatement RentStatement(string sql, Statement statement) =>
      (statement.SkipSessionCache ? null : statementCache.Take(statement)) ?? new ZoneTreeSqlStatement(this, sql, statement);

  /// <summary>Plans left by disposed statements for the next use of the same syntax.</summary>
  readonly IdleCache<ZoneTreeSqlStatement.PlanState> planCache = new(64);

  // A dump writes the same INSERT with different literals for each row. Keep one such plan
  // apart from the cache keyed by syntax. Only a disposed statement gives it up.
  ZoneTreeSqlStatement.PlanState lastInsert;

  internal void DonatePlan(ZoneTreeSqlStatement.PlanState state)
  {
    if (disposed)
      return;
    if (state.Syntax is InsertStatement { IsLiteralRow: true })
    {
      lastInsert = state;
      return;
    }
    planCache.Put(state.Syntax, state);
  }

  /// <summary>A plan a disposed statement left, for the same SQL or another literal row of the same INSERT.</summary>
  internal ZoneTreeSqlStatement.PlanState TakePlan(Statement syntax)
  {
    if (syntax is InsertStatement insert && lastInsert?.Syntax is InsertStatement previous &&
        insert.IsLiteralRow && insert.Values[0].Count == previous.Values[0].Count && insert.SameTarget(previous))
    {
      var state = lastInsert;
      lastInsert = null;
      return state;
    }
    return syntax.SkipSessionCache ? null : planCache.Take(syntax);
  }

  /// <summary>
  /// Takes back a statement of the cache: its next user starts from no bindings and no timeout, as with a new
  /// statement, and the cache holds none of its values.
  /// </summary>
  internal void ReturnStatement(ZoneTreeSqlStatement statement)
  {
    statement.Reset();
    statement.ClearBindings();
    statement.Timeout = TimeSpan.Zero;
    if (disposed || statement.IsBroken || statement.Syntax.SkipSessionCache || statement.Syntax is InsertStatement { IsLiteralRow: true })
      statement.Dispose();
    else
      statementCache.Put(statement.Syntax, statement)?.Dispose();
  }

  // ───────────────────────────── Transactions ─────────────────────────────

  /// <summary>The explicit transaction, started lazily at its first statement; null in autocommit mode.</summary>
  internal Transaction ExplicitTransaction(bool write)
  {
    if (!explicitActive)
      return null;
    if (explicitTx == null)
    {
      if (write && explicitReadOnly)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.ReadOnly, "attempt to write a readonly transaction");
      if (!explicitReadOnly && write && Database.Options.WriteConcurrency == WriteConcurrency.Serialized)
        AcquireWriterGate();
      // The snapshot and the catalog it sees are taken together: a DDL commit and the publication of its
      // catalog happen under the schema lock's write side.
      var lockSchema = !Database.SchemaLock.IsReadLockHeld && !Database.SchemaLock.IsWriteLockHeld;
      if (lockSchema)
        Database.SchemaLock.EnterReadLock();
      try
      {
        explicitTx = new Transaction(Database.Store, explicitReadOnly || ReadOnly, explicitSnapshot, recordUndo: true);
        explicitCatalog = Database.Catalog;
      }
      finally
      {
        if (lockSchema)
          Database.SchemaLock.ExitReadLock();
      }
      if (!explicitTx.IsReadOnly)
        explicitTx.RolledBack = endReads ??= EndReadsOf;
      return explicitTx;
    }
    if (write)
    {
      if (explicitTx.IsReadOnly)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.ReadOnly, "attempt to write a readonly transaction");
      // Returns at once when the gate is held: it claims a gate an async method took ahead.
      if (Database.Options.WriteConcurrency == WriteConcurrency.Serialized)
        AcquireWriterGate();
    }
    return explicitTx;
  }

  void AcquireWriterGate()
  {
    if (holdsWriterGate)
    {
      // Held by the transaction, or taken ahead by an async method for this statement, which claims it.
      writerGateAhead = false;
      return;
    }
    if (!Database.WriterGate.Wait(BusyTimeout))
      throw WriterGateBusy();
    holdsWriterGate = true;
  }

  static ZoneTreeSqlException WriterGateBusy() => new(ZoneTreeSqlErrorCode.Busy, "database is locked");

  void ReleaseWriterGate()
  {
    if (!holdsWriterGate)
      return;
    // A commit whose sync an async method awaits keeps the gate until the commit is visible, as a
    // blocking commit does: a writer that took it earlier would begin before the commit and conflict.
    if (pendingSync != null)
    {
      releaseWriterGateAfterSync = true;
      return;
    }
    holdsWriterGate = false;
    Database.WriterGate.Release();
  }

  void AcquireDdlGate()
  {
    if (holdsDdlGate)
      return;
    if (!Database.DdlGate.Wait(BusyTimeout))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Locked, "database schema is locked");
    holdsDdlGate = true;
  }

  void ReleaseDdlGate()
  {
    if (!holdsDdlGate)
      return;
    holdsDdlGate = false;
    Database.DdlGate.Release();
  }

  Transaction ExplicitDdlTransaction()
  {
    if (holdsDdlGate)
      return ExplicitTransaction(write: true);
    // A previous write or BEGIN IMMEDIATE can already own the writer
    // gate. Always take it first so a waiter cannot block that writer's DDL.
    var takeWriter = !holdsWriterGate && Database.Options.WriteConcurrency == WriteConcurrency.Serialized;
    if (takeWriter)
      AcquireWriterGate();
    try
    {
      AcquireDdlGate();
      return ExplicitTransaction(write: true);
    }
    catch
    {
      ReleaseDdlGate();
      if (takeWriter)
        ReleaseWriterGate();
      throw;
    }
  }

  internal void Begin(BeginStatement statement)
  {
    ThrowIfDisposed();
    if (explicitActive)
      throw ZoneTreeSqlException.Error("cannot start a transaction within a transaction");
    // Block truncate before taking a snapshot. Publish the transaction to
    // the session only after a requested immediate start succeeds.
    Interlocked.Increment(ref Database.OpenTransactions);
    if (statement.Mode != TransactionMode.Deferred && !statement.ReadOnly && !ReadOnly)
    {
      try
      {
        // IMMEDIATE takes the writer gate before the snapshot, so the transaction cannot conflict.
        if (Database.Options.WriteConcurrency == WriteConcurrency.Serialized)
          AcquireWriterGate();
        explicitTx = new Transaction(Database.Store, false, statement.Snapshot, recordUndo: true);
      }
      catch
      {
        Interlocked.Decrement(ref Database.OpenTransactions);
        ReleaseWriterGate();
        throw;
      }
    }
    explicitActive = true;
    ++TransactionVersion;
    temporaryAtBegin = temporary;
    explicitReadOnly = statement.ReadOnly;
    explicitSnapshot = statement.Snapshot;
  }

  /// <summary>
  /// Begins an explicit transaction, as BEGIN does: serializable, and deferred, so it starts at its
  /// first statement. Fails with <see cref="ZoneTreeSqlErrorCode.Error"/> when one is already open.
  /// </summary>
  public void BeginTransaction() => Begin(new BeginStatement());

  // A discarded attempt can change the next attempt's SQL inputs, even
  // the target of an UPDATE using last_insert_rowid(). Ordinary rollback
  // leaves the counters intact and turns off deferred foreign key checks.
  (long Changes, long TotalChanges, long LastInsertRowid, bool DeferForeignKeys) RetryState
  {
    get => (Changes, TotalChanges, LastInsertRowid, DeferForeignKeys);
    set => (Changes, TotalChanges, LastInsertRowid, DeferForeignKeys) = value;
  }

  /// <summary>
  /// Runs a body in a transaction and commits it. On a conflict (<see cref="ZoneTreeSqlErrorCode.Busy"/>,
  /// from a statement or from the commit) the transaction rolls back and the whole body runs
  /// again, up to <paramref name="maxAttempts"/> times, with a short jittered wait from the
  /// second retry. The body must be safe to run again: its database work rolls back with
  /// each failed attempt, but its other side effects do not. Any other error rolls back and
  /// propagates. The result must be synchronous. Use ExecuteAsync for a body that returns a task.
  /// </summary>
  public T Execute<T>(Func<ZoneTreeSqlSession, T> body, int maxAttempts = 10)
  {
    CheckExecute<T>(body, maxAttempts);
    var before = RetryState;
    for (var attempt = 1; ; ++attempt)
    {
      BeginTransaction();
      try
      {
        var result = body(this);
        Commit();
        return result;
      }
      catch (ZoneTreeSqlException e) when (e.Code == ZoneTreeSqlErrorCode.Busy && attempt < maxAttempts)
      {
        if (InTransaction)
          Rollback();
        RetryState = before;
        if (attempt >= 2)
          Thread.Sleep(Random.Shared.Next(0, Math.Min(attempt * 2, 20)));
      }
      catch
      {
        if (InTransaction)
          Rollback();
        throw;
      }
    }
  }

  /// <summary>Runs a body in a transaction and commits it, retrying it on a conflict (see <see cref="Execute{T}"/>).</summary>
  public void Execute(Action<ZoneTreeSqlSession> body, int maxAttempts = 10)
  {
    ArgumentNullException.ThrowIfNull(body);
    Execute<object>(s =>
    {
      body(s);
      return null;
    }, maxAttempts);
  }

  /// <summary>
  /// Runs a body in a transaction and commits it, retrying it on a conflict, as <see cref="Execute{T}"/>
  /// does, without holding the thread while the commit's sync runs (<see cref="CommitAsync"/>) or between
  /// attempts. The body runs synchronously; an async lambda binds to the overload that awaits it
  /// (<see cref="ExecuteAsync{T}(Func{ZoneTreeSqlSession, Task{T}}, int)"/>), and a body typed to return a
  /// task, whose awaits would run after the commit, throws <see cref="ArgumentException"/>. In
  /// serialized-writer mode each attempt awaits the writer gate first and begins as BEGIN IMMEDIATE does,
  /// where <see cref="Execute{T}"/> takes the gate at the body's first write; the attempt then cannot
  /// conflict. When nothing waits, it completes synchronously and allocates no task.
  /// </summary>
  public ValueTask<T> ExecuteAsync<T>(Func<ZoneTreeSqlSession, T> body, int maxAttempts = 10)
  {
    CheckExecute<T>(body, maxAttempts);
    return RunTransactionAsync(body, null, maxAttempts);
  }

  /// <summary>
  /// Runs a body in a transaction and commits it, retrying it on a conflict (see
  /// <see cref="ExecuteAsync{T}(Func{ZoneTreeSqlSession, T}, int)"/>).
  /// </summary>
  public ValueTask ExecuteAsync(Action<ZoneTreeSqlSession> body, int maxAttempts = 10)
  {
    CheckExecute<object>(body, maxAttempts);
    var run = RunTransactionAsync<object>(s =>
    {
      body(s);
      return null;
    }, null, maxAttempts);
    return run.IsCompletedSuccessfully ? default : AwaitTransactionAsync(run);
  }

  /// <summary>
  /// Runs an asynchronous body in a transaction and commits it once the body's task completes, retrying it
  /// on a conflict, as <see cref="ExecuteAsync{T}(Func{ZoneTreeSqlSession, T}, int)"/> does: the body's awaits
  /// run in the transaction, and on a conflict, from a statement or from the commit, the whole body runs
  /// again. An async lambda that returns a value binds to it. The body must not use the session for
  /// anything else while it runs, as for any call on the session.
  /// </summary>
  /// <remarks>An async lambda converts to Task and ValueTask alike: this overload wins.</remarks>
  [OverloadResolutionPriority(1)]
  public ValueTask<T> ExecuteAsync<T>(Func<ZoneTreeSqlSession, Task<T>> body, int maxAttempts = 10)
  {
    CheckExecute<T>(body, maxAttempts);
    return RunTransactionAsync<T>(null, s => new ValueTask<T>(body(s)), maxAttempts);
  }

  /// <summary>
  /// Runs an asynchronous body in a transaction and commits it (see
  /// <see cref="ExecuteAsync{T}(Func{ZoneTreeSqlSession, Task{T}}, int)"/>).
  /// </summary>
  public ValueTask<T> ExecuteAsync<T>(Func<ZoneTreeSqlSession, ValueTask<T>> body, int maxAttempts = 10)
  {
    CheckExecute<T>(body, maxAttempts);
    return RunTransactionAsync(null, body, maxAttempts);
  }

  /// <summary>
  /// Runs an asynchronous body in a transaction and commits it (see
  /// <see cref="ExecuteAsync{T}(Func{ZoneTreeSqlSession, Task{T}}, int)"/>). An async lambda that returns no
  /// value binds to it.
  /// </summary>
  /// <remarks>An async lambda converts to Task and ValueTask alike: this overload wins.</remarks>
  [OverloadResolutionPriority(1)]
  public ValueTask ExecuteAsync(Func<ZoneTreeSqlSession, Task> body, int maxAttempts = 10)
  {
    ArgumentNullException.ThrowIfNull(body);
    return ExecuteAsync((Func<ZoneTreeSqlSession, ValueTask>)(s => new ValueTask(body(s))), maxAttempts);
  }

  /// <summary>
  /// Runs an asynchronous body in a transaction and commits it (see
  /// <see cref="ExecuteAsync{T}(Func{ZoneTreeSqlSession, Task{T}}, int)"/>).
  /// </summary>
  public ValueTask ExecuteAsync(Func<ZoneTreeSqlSession, ValueTask> body, int maxAttempts = 10)
  {
    CheckExecute<object>(body, maxAttempts);
    var run = RunTransactionAsync<object>(null, s => NoResult(body(s)), maxAttempts);
    return run.IsCompletedSuccessfully ? default : AwaitTransactionAsync(run);
  }

  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  static async ValueTask<object> NoResult(ValueTask body)
  {
    await body.ConfigureAwait(false);
    return null;
  }

  /// <summary>Whether a type is a task: a body that returns one is asynchronous.</summary>
  static class Asynchronous<T>
  {
    public static readonly bool Is = typeof(Task).IsAssignableFrom(typeof(T)) || typeof(T) == typeof(ValueTask)
        || (typeof(T).IsGenericType && typeof(T).GetGenericTypeDefinition() == typeof(ValueTask<>));
  }

  void CheckExecute<T>(Delegate body, int maxAttempts)
  {
    ArgumentNullException.ThrowIfNull(body);
    // T is the result after any await. A task left here could run beyond the commit.
    if (Asynchronous<T>.Is)
      throw new ArgumentException("A transaction result cannot be a task. Use ExecuteAsync and await all work inside the body.", nameof(body));
    ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
    ObjectDisposedException.ThrowIf(disposed, this);
    if (InTransaction)
      throw new InvalidOperationException("A transaction is already active.");
  }

  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
  static async ValueTask AwaitTransactionAsync(ValueTask<object> run) => await run.ConfigureAwait(false);

  /// <summary>
  /// The attempts of the retrying ExecuteAsync: of a synchronous body, or else of an asynchronous one, which
  /// each attempt awaits before it commits.
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  async ValueTask<T> RunTransactionAsync<T>(Func<ZoneTreeSqlSession, T> body, Func<ZoneTreeSqlSession, ValueTask<T>> asynchronousBody,
      int maxAttempts)
  {
    var before = RetryState;
    for (var attempt = 1; ; ++attempt)
    {
      try
      {
        await BeginAttemptAsync().ConfigureAwait(false);
        var result = body != null ? body(this) : await asynchronousBody(this).ConfigureAwait(false);
        await CommitAsync().ConfigureAwait(false);
        return result;
      }
      catch (ZoneTreeSqlException e) when (e.Code == ZoneTreeSqlErrorCode.Busy && attempt < maxAttempts)
      {
        if (InTransaction)
          Rollback();
        RetryState = before;
        if (attempt >= 2)
          await Task.Delay(Random.Shared.Next(0, Math.Min(attempt * 2, 20))).ConfigureAwait(false);
      }
      catch
      {
        if (InTransaction)
          Rollback();
        throw;
      }
    }
  }

  /// <summary>
  /// Begins an attempt of the retrying ExecuteAsync: as <see cref="BeginTransaction"/> does, or in
  /// serialized-writer mode, where a synchronous body would block at its first write, as BEGIN
  /// IMMEDIATE does after the gate was awaited. A gate that stays taken fails with
  /// <see cref="ZoneTreeSqlErrorCode.Busy"/>, which retries the attempt, as at a first write.
  /// </summary>
  ValueTask BeginAttemptAsync()
  {
    if (ReadOnly || Database.Options.WriteConcurrency != WriteConcurrency.Serialized)
    {
      BeginTransaction();
      return default;
    }
    return BeginImmediateAsync();
  }

  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
  async ValueTask BeginImmediateAsync()
  {
    await TakeWriterGateAheadAsync(CancellationToken.None).ConfigureAwait(false);
    try
    {
      Begin(new BeginStatement { Mode = TransactionMode.Immediate });
    }
    finally
    {
      // Begin claimed it, unless it failed.
      ReleaseWriterGateAhead();
    }
  }

  /// <summary>
  /// Commits the explicit transaction, as COMMIT does. A conflict fails it with
  /// <see cref="ZoneTreeSqlErrorCode.Busy"/> and rolls it back; a violated deferred foreign key fails
  /// it and leaves it open. Fails with <see cref="ZoneTreeSqlErrorCode.Error"/> when none is open. A query of
  /// the transaction still in its rows reads on when the transaction is read-only, and otherwise has only the
  /// rows it holds (docs/design.md §5.1).
  /// </summary>
  public void Commit()
  {
    if (!explicitActive)
      throw ZoneTreeSqlException.Error("cannot commit - no transaction is active");
    // A violated deferred key fails the COMMIT and leaves the transaction open to fix it.
    if (explicitTx != null)
      CheckDeferredKeys(explicitTx);
    try
    {
      CommitExplicit();
    }
    catch
    {
      RestoreTemporary();
      throw;
    }
    finally
    {
      EndExplicit();
    }
  }

  /// <summary>
  /// Commits the explicit transaction as <see cref="Commit"/> does, without holding the thread while a
  /// durable commit's sync runs (<see cref="Synchronous"/> FULL): it returns once the commit is durable
  /// and visible. When nothing waits, it completes synchronously and allocates no task. A transaction
  /// with DDL commits under the schema lock, and blocks as <see cref="Commit"/> does. A token cancelled
  /// before the call fails it with <see cref="ZoneTreeSqlErrorCode.Interrupt"/> and leaves the transaction
  /// open; a commit, once started, is not abandoned.
  /// </summary>
  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
  public async ValueTask CommitAsync(CancellationToken cancellationToken = default)
  {
    if (cancellationToken.IsCancellationRequested)
      throw ZoneTreeSqlException.Interrupted();
    try
    {
      // A commit has no work to interrupt: the token counts only before it.
      using (EnterAsync(CancellationToken.None))
        Commit();
    }
    finally
    {
      if (pendingSync != null)
        await AwaitSync().ConfigureAwait(false);
    }
  }

  internal void CloseSequenceRestore() => explicitTx?.Sequences?.Close();

  internal long SequenceValue(TableDef table) =>
      Math.Max(Database.Runtime(table).Current(Database, table), explicitTx?.Sequences?.Minimum(table) ?? 0);

  void ApplySequences(Transaction tx)
  {
    try
    {
      tx.Sequences.Apply(Database, pendingSnapshot ?? Database.Catalog);
    }
    catch
    {
      tx.Rollback();
      throw;
    }
  }

  void CommitExplicit()
  {
    var tx = explicitTx;
    if (tx == null)
      return;
    if (tx.IsReadOnly)
    {
      EndReadOnly(tx);
      return;
    }
    if (tx.Failed)
    {
      tx.Rollback();
      throw ZoneTreeSqlException.Conflict();
    }
    bool committed;
    if (pendingCatalog != null)
    {
      Database.SchemaLock.EnterWriteLock();
      try
      {
        // Writes before this transaction's first DDL predate its DDL gate.
        ValidateWriteDependencies(tx);
        if (tx.Sequences != null)
          ApplySequences(tx);
        committed = tx.TryCommit(Durable);
        if (committed)
          Database.Publish(pendingSnapshot, pendingChanged, tx.CommitTimestamp);
      }
      finally
      {
        Database.SchemaLock.ExitWriteLock();
      }
    }
    else
      committed = CommitWrite(tx);
    if (!committed)
      throw ZoneTreeSqlException.Conflict();
  }

  // Called under the schema lock, before applying sequences or publishing any writes.
  static void ValidateWriteDependencies(Transaction tx)
  {
    var stale = tx.StaleWriteDependency();
    if (stale == null)
      return;
    tx.Rollback();
    throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Schema, $"the schema of {stale.Name} changed during the transaction");
  }

  /// <summary>Commits a writing transaction if its schema dependencies are still current.</summary>
  internal bool CommitWrite(Transaction tx, bool allowDeferredSync = true)
  {
    if (tx.IsReadOnly || (!tx.HasWrites && tx.Sequences == null))
      return tx.TryCommit(false);
    Database.SchemaLock.EnterReadLock();
    try
    {
      ValidateWriteDependencies(tx);
      if (tx.Sequences != null)
        ApplySequences(tx);
      if (!allowDeferredSync || !deferSync || pendingSync != null)
        return tx.TryCommit(Durable);
      return TryCommitDeferringSync(tx);
    }
    finally
    {
      Database.SchemaLock.ExitReadLock();
    }
  }

  /// <summary>
  /// Commits for an async method, under the schema lock: a durable commit whose sync has not ended
  /// returns true at once, decided, and leaves the sync for the method to await (<see cref="AwaitSync"/>).
  /// </summary>
  bool TryCommitDeferringSync(Transaction tx)
  {
    if (!tx.TryCommit(Durable, deferSync: true, out var sync))
      return false;
    if (sync != null)
    {
      pendingSync = new DeferredSync(tx, sync);
      // Counted before the commit leaves the lock: a truncate waits until it is visible (TryTruncate).
      Database.BeginDeferredSync();
    }
    return true;
  }

  /// <summary>
  /// Rolls back the explicit transaction, its TEMP DDL included, as ROLLBACK does. Fails with
  /// <see cref="ZoneTreeSqlErrorCode.Error"/> when none is open. A query of the transaction still in its rows
  /// reads on when the transaction is read-only, and otherwise fails at its next step (docs/design.md §5.1).
  /// </summary>
  public void Rollback()
  {
    if (!explicitActive)
      throw ZoneTreeSqlException.Error("cannot rollback - no transaction is active");
    if (explicitTx is { IsReadOnly: true } tx)
      EndReadOnly(tx);
    else
      explicitTx?.Rollback();
    RestoreTemporary();
    EndExplicit();
  }

  /// <summary>A rolled-back transaction's TEMP DDL is undone with it.</summary>
  void RestoreTemporary() => RestoreTemporary(temporaryAtBegin);

  void RestoreTemporary(CatalogSnapshot snapshot)
  {
    if (snapshot == null || ReferenceEquals(snapshot, temporary))
      return;
    foreach (var t in temporary.Tables.Values)
    {
      if (!snapshot.Tables.TryGetValue(t.Name, out var then) || !ReferenceEquals(then, t))
        t.IsCurrent = false;
    }
    foreach (var t in snapshot.Tables.Values)
      t.IsCurrent = true;
    temporary = snapshot;
  }

  void EndExplicit()
  {
    if (explicitActive)
    {
      ++TransactionVersion;
      Interlocked.Decrement(ref Database.OpenTransactions);
    }
    temporaryAtBegin = null;
    EndForeignKeyChecks();
    explicitActive = false;
    explicitTx = null;
    explicitCatalog = null;
    pendingCatalog = null;
    pendingSnapshot = null;
    pendingChanged = null;
    savepoints.Clear();
    ReleaseDdlGate();
    ReleaseWriterGate();
  }

  // Statement rollback and ROLLBACK TO must discard the deferred checks
  // added by the writes they undo, while retaining every earlier check.
  internal UndoPoint MarkUndo(Transaction tx) => new(tx.UndoMark, deferredKeys?.Count ?? 0);

  internal void UndoTo(Transaction tx, UndoPoint mark)
  {
    tx.UndoTo(mark.Writes);
    if (deferredKeys?.Count > mark.Deferred)
      deferredKeys.RemoveRange(mark.Deferred, deferredKeys.Count - mark.Deferred);
  }

  internal void Savepoint(string name)
  {
    var started = !explicitActive;
    if (started)
      Begin(new BeginStatement { Mode = TransactionMode.Immediate });
    var tx = ExplicitTransaction(write: !ReadOnly && !ReadOnlyTransaction);
    savepoints.Add(new(name, MarkUndo(tx), started, tx.Sequences?.Mark,
        pendingSnapshot, pendingChanged?.Count ?? 0, temporary));
  }

  internal void Release(string name)
  {
    var i = savepoints.FindLastIndex(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
    if (i < 0)
      throw ZoneTreeSqlException.Error($"no such savepoint: {name}");
    if (savepoints[i].Started)
      Commit(); // A failed deferred constraint check leaves the transaction and its savepoints open.
    else
      savepoints.RemoveRange(i, savepoints.Count - i);
  }

  internal void RollbackTo(string name)
  {
    var i = savepoints.FindLastIndex(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
    if (i < 0)
      throw ZoneTreeSqlException.Error($"no such savepoint: {name}");
    var point = savepoints[i];
    UndoTo(explicitTx, point.Mark);
    if (point.Readers != null)
    {
      point.Readers.RolledBack = true;
      savepoints[i] = point with { Readers = null };
    }
    // Catalog snapshots share unchanged definitions. Only rebuild a builder if DDL ran.
    if (!ReferenceEquals(pendingSnapshot, point.Pending))
    {
      pendingSnapshot = point.Pending;
      pendingCatalog = point.Pending?.ToBuilder();
      if (pendingCatalog == null)
        pendingChanged = null;
      else
        pendingChanged.RemoveRange(point.Changed, pendingChanged.Count - point.Changed);
    }
    RestoreTemporary(point.Temporary);
    if (explicitTx?.Sequences is { } restore)
    {
      if (point.Sequences is { } sequences)
        restore.UndoTo(sequences);
      else
        explicitTx.Sequences = null;
    }
    savepoints.RemoveRange(i + 1, savepoints.Count - i - 1);
  }

  /// <summary>Statements in an explicit transaction keep their undo entries while a savepoint needs them.</summary>
  internal bool KeepsUndo => savepoints.Count > 0;

  // Only paused multi-statement readers need these markers. RELEASE leaves
  // the parent link intact so an outer rollback still discards their work.
  internal sealed class ReaderScope(ReaderScope parent)
  {
    readonly ReaderScope parentScope = parent;
    public bool RolledBack;

    public bool IsValid()
    {
      for (var scope = this; scope != null; scope = scope.parentScope)
        if (scope.RolledBack)
          return false;
      return true;
    }
  }

  internal ReaderScope CaptureReaderScope()
  {
    ReaderScope scope = null;
    for (var i = 0; i < savepoints.Count; ++i)
    {
      var point = savepoints[i];
      scope = point.Readers ?? new ReaderScope(scope);
      if (point.Readers == null)
        savepoints[i] = point with { Readers = scope };
    }
    return scope;
  }

  // ───────────────────────────── DDL ─────────────────────────────

  /// <summary>Below this many rows, DELETE without a WHERE deletes them one by one.</summary>
  internal const int TruncateMinimumRows = 1024;

  /// <summary>
  /// Runs an autocommit DELETE without a WHERE as SQLite's truncate optimization when it can
  /// (docs/design.md §5.8): no RETURNING, ORDER BY or LIMIT, a stored table without DELETE
  /// triggers, and no enforced foreign key that names it. The table and its indexes get new
  /// storage ids in a DDL transaction, and the old ones go to the background purger.
  /// </summary>
  /// <remarks>
  /// The swap commits under the schema write lock, so no other write commits with it: a
  /// writer that wrote the old definition fails at commit and runs again against the new
  /// one. The deleted rows are counted from a snapshot taken under the same lock, which holds
  /// exactly the rows the swap removed.
  /// </remarks>
  internal bool TryTruncate(DeleteStatement statement, Planning.DeletePlan plan, string sql, out long removed)
  {
    removed = 0;
    var table = plan.Table;
    // A commit of this session awaiting its sync would hold up the count (WaitForDeferredSyncs).
    if (statement.Where != null || statement.Returning != null || statement.OrderBy != null || statement.Limit != null
        || plan.Returning != null || table.View != null || table.Temporary || !table.IsCurrent || pendingSync != null)
      return false;
    var catalog = Catalog;
    if (catalog.TriggersOf(table.ObjectId).Any(t => t.Event == TriggerEvent.Delete))
      return false;
    if (ForeignKeys && ConstraintCatalog(false).Tables.Values.Any(t => t.ForeignKeys.Any(fk => string.Equals(fk.ParentTable, table.Name, StringComparison.OrdinalIgnoreCase))))
      return false;
    // A transaction that already read the table would fail with Schema after the swap,
    // where SQLite's reader keeps its snapshot: with one open, rows are deleted one by one.
    if (Volatile.Read(ref Database.OpenTransactions) > 0)
      return false;
    if (!HoldsTruncateRows(table.StorageId))
      return false;
    AcquireDdlGate();
    try
    {
      var (lower, upper) = StorageRange(SmallestStorage(table));
      var splits = CountSplits(lower, upper);
      var deadline = DateTime.UtcNow + BusyTimeout;
      while (true)
      {
        if (!ReferenceEquals(Database.Catalog.FindTable(table.Name), table))
          throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Schema, $"the schema of table {table.Name} changed");
        var tx = new Transaction(Database.Store, false, false, recordUndo: false);
        Transaction rows = null;
        Transaction[] workers = null;
        TableDef replaced = null;
        var committed = false;
        try
        {
          var builder = Database.Catalog.ToBuilder();
          var changed = new List<TableDef>();
          replaced = new DdlExecutor(Database, tx, builder, sql, changed).Truncate(table);
          var snapshot = builder.Build();
          Database.SchemaLock.EnterWriteLock();
          try
          {
            // The count's snapshot holds every commit that left the lock before its sync, as it would if
            // those commits had blocked under the lock until visible.
            Database.WaitForDeferredSyncs();
            rows = new Transaction(Database.Store, readOnly: true, snapshotIsolation: false, recordUndo: false);
            // The count's workers begin here too: no commit lands while the lock is held, so
            // they read at the snapshot of rows (null if one did, and the count runs serially).
            if (splits.Count > 0)
              workers = ParallelScan.Snapshots(new ExecContext { Database = Database, Transaction = rows }, Math.Min(MaxDegreeOfParallelism, splits.Count + 1));
            // AUTOINCREMENT ids stay above every id the old storage handed out; its mark is
            // reserved ahead of them.
            if (table.AutoIncrement)
            {
              var mark = Database.ReadRowidHighWater(table.StorageId);
              Database.WriteRowidHighWater(replaced.StorageId, mark);
              Database.Runtime(replaced).ContinueFrom(Database.Runtime(table), mark);
            }
            committed = tx.TryCommit(Durable);
            if (committed)
              Database.Publish(snapshot, changed, tx.CommitTimestamp);
          }
          finally
          {
            Database.SchemaLock.ExitWriteLock();
          }
        }
        catch (ZoneTreeSqlException e) when (e.Code == ZoneTreeSqlErrorCode.Busy)
        {
          tx.Rollback();
        }
        catch
        {
          tx.Rollback();
          rows?.Dispose();
          End(workers);
          throw;
        }
        if (committed)
        {
          using (rows)
            removed = CountRows(rows, workers, splits, lower, upper);
          return true;
        }
        rows?.Dispose();
        End(workers);
        if (DateTime.UtcNow > deadline)
          throw ZoneTreeSqlException.Conflict();
        Thread.Sleep(Random.Shared.Next(1, 5));
      }
    }
    finally
    {
      ReleaseDdlGate();
    }
  }

  /// <summary>
  /// The storage holding one entry per row with the narrowest entries, a complete index or the
  /// table, by the widths of their column types: counting it reads and decompresses the fewest bytes.
  /// </summary>
  static int SmallestStorage(TableDef table)
  {
    var storage = table.StorageId;
    var width = 0;
    foreach (var column in table.Columns)
      width += Width(column.Type);
    foreach (var index in table.Indexes)
    {
      if (index.Where != null)
        continue;
      var w = 0;
      foreach (var key in index.Columns)
        w += key.IsExpression ? Width(SqlType.Text) : Width(table, key.Ordinal);
      if (w < width)
      {
        width = w;
        storage = index.StorageId;
      }
    }
    return storage;
  }

  /// <summary>The width of a column; the ordinal past the last column is the rowid.</summary>
  static int Width(TableDef table, int ordinal) =>
      Width(ordinal < table.Columns.Length ? table.Columns[ordinal].Type : SqlType.Integer);

  /// <summary>About the bytes a stored value of a type takes: text and blobs as short strings.</summary>
  static int Width(SqlType type) => type switch
  {
    SqlType.Boolean => 1,
    SqlType.Integer or SqlType.Real or SqlType.Date or SqlType.Time or SqlType.Timestamp => 8,
    SqlType.Decimal or SqlType.Uuid => 16,
    _ => 24,
  };

  /// <summary>
  /// True when a storage holds enough keys for the truncate: by the disk segments' record count,
  /// which costs no read, or else by counting its first keys.
  /// </summary>
  /// <remarks>
  /// The disk count can include versions and tombstones of deleted rows, so a table of few rows
  /// may swap; both ways delete the same rows, and the threshold only weighs their costs.
  /// </remarks>
  bool HoldsTruncateRows(int storageId)
  {
    var (lower, upper) = StorageRange(storageId);
    return Storage.Segments.CountOnDisk(Database.Store, in lower, in upper) >= TruncateMinimumRows
        || CountKeys(storageId, TruncateMinimumRows) >= TruncateMinimumRows;
  }

  /// <summary>The keys of a storage id: [lower, upper).</summary>
  static (Storage.StoreKey Lower, Storage.StoreKey Upper) StorageRange(int storageId)
  {
    var b = new Storage.KeyBuilder();
    b.WriteInt64(storageId);
    var lower = b.ToKey();
    b.AppendPrefixEnd();
    return (lower, b.ToKey());
  }

  /// <summary>Counts the keys of a storage id, up to a limit, in a new read-only transaction.</summary>
  long CountKeys(int storageId, long limit)
  {
    var (lower, upper) = StorageRange(storageId);
    using var tx = new Transaction(Database.Store, readOnly: true, snapshotIsolation: false, recordUndo: false);
    return CountRange(tx, in lower, in upper, limit);
  }

  /// <summary>Counts the keys in [lower, upper), up to a limit, reading them in batches.</summary>
  static long CountRange(Transaction tx, in Storage.StoreKey lower, in Storage.StoreKey upper, long limit)
  {
    // A large count prefetches from the disk segments, as a scan does. It adds nothing to the
    // block cache: the truncate counts storage that is about to be purged.
    using var it = tx.CreateIterator(false, limit > TruncateMinimumRows ? 64 : 0, false);
    it.Seek(in lower, in upper, false);
    var keys = new Storage.StoreKey[(int)Math.Min(limit, DataChunk.DefaultCapacity)];
    var values = new byte[keys.Length][];
    long count = 0;
    while (count < limit)
    {
      var wanted = (int)Math.Min(keys.Length, limit - count);
      var read = it.Read(keys.AsSpan(0, wanted), values.AsSpan(0, wanted));
      count += read;
      // A short read ended the range.
      if (read < wanted)
        break;
    }
    return count;
  }

  /// <summary>
  /// Keys that split [lower, upper) into a partition per worker for a parallel count, as a
  /// parallel scan splits its range; empty when the range is small or parallelism is off.
  /// </summary>
  /// <remarks>
  /// A partition that starts inside a block decompresses all of it: one partition per worker
  /// decompresses fewer blocks twice than the four per worker a scan takes.
  /// </remarks>
  List<Storage.StoreKey> CountSplits(Storage.StoreKey lower, Storage.StoreKey upper)
  {
    var degree = MaxDegreeOfParallelism;
    if (degree <= 1 || ParallelScan.InWorker)
      return [];
    using var probe = new Transaction(Database.Store, readOnly: true, snapshotIsolation: false, recordUndo: false);
    return RangeSplitter.Split(new ExecContext { Database = Database, Transaction = probe }, lower, upper, degree);
  }

  /// <summary>
  /// Counts the keys in [lower, upper) at the snapshot of <paramref name="serial"/>: a partition
  /// between split keys at a time on each worker's transaction, which began at the same
  /// snapshot, or on <paramref name="serial"/> alone when there are none. Ends the workers' transactions.
  /// </summary>
  long CountRows(Transaction serial, Transaction[] workers, List<Storage.StoreKey> splits, Storage.StoreKey lower, Storage.StoreKey upper)
  {
    if (workers == null)
      return CountRange(serial, in lower, in upper, long.MaxValue);
    var bounds = new Storage.StoreKey[splits.Count + 2];
    bounds[0] = lower;
    splits.CopyTo(bounds, 1);
    bounds[^1] = upper;
    var counts = new long[splits.Count + 1];
    ParallelScan.Run(new ExecContext { Database = Database, Transaction = serial }, workers, counts.Length,
        (w, p, worker) => counts[p] = CountRange(worker.Transaction, in bounds[p], in bounds[p + 1], long.MaxValue));
    return counts.Sum();
  }

  static void End(Transaction[] transactions)
  {
    if (transactions == null)
      return;
    foreach (var t in transactions)
      t.Rollback();
  }

  internal void ExecuteDdl(ZoneTreeSqlStatement command, Interruption interruption)
  {
    var statement = command.Syntax;
    var sql = command.Sql;
    EnsureWritable();
    if (IsTemporaryDdl(statement))
    {
      ExecuteTemporaryDdl(statement, sql, interruption, command);
      return;
    }
    if (explicitActive)
    {
      var tx = ExplicitDdlTransaction();
      pendingCatalog ??= Database.Catalog.ToBuilder();
      pendingChanged ??= [];
      var changedBefore = pendingChanged.Count;
      var mark = MarkUndo(tx);
      try
      {
        var renamed = new DdlExecutor(Database, tx, pendingCatalog, sql, pendingChanged)
            { Interruption = interruption, Session = this }.Execute(statement, command);
        pendingSnapshot = pendingCatalog.Build();
        pendingCatalog = pendingSnapshot.ToBuilder();
        temporary = renamed ?? temporary;
      }
      catch (ZoneTreeSqlException e) when (e.Resolution == ConflictAction.Rollback)
      {
        Rollback();
        throw;
      }
      catch
      {
        UndoTo(tx, mark);
        // The transaction's schema is what its earlier DDL made, and without any it has none to publish at COMMIT.
        if (pendingSnapshot == null)
        {
          pendingCatalog = null;
          pendingChanged = null;
        }
        else
        {
          pendingCatalog = pendingSnapshot.ToBuilder();
          pendingChanged.RemoveRange(changedBefore, pendingChanged.Count - changedBefore);
        }
        throw;
      }
      finally
      {
        if (!tx.IsEnded && !KeepsUndo)
          tx.ReleaseUndo(mark.Writes);
      }
      return;
    }
    AcquireDdlGate();
    try
    {
      var deadline = DateTime.UtcNow + BusyTimeout;
      var before = (TotalChanges, LastInsertRowid);
      while (true)
      {
        var tx = new Transaction(Database.Store, false, false, recordUndo: false);
        var committed = false;
        try
        {
          var builder = Database.Catalog.ToBuilder();
          var changed = new List<TableDef>();
          deferredKeys = null;
          var renamed = new DdlExecutor(Database, tx, builder, sql, changed)
              { Interruption = interruption, Session = this }.Execute(statement, command);
          var snapshot = builder.Build();
          CheckDeferredKeys(tx, mainSchema: snapshot);
          Database.SchemaLock.EnterWriteLock();
          try
          {
            committed = tx.TryCommit(Durable);
            if (committed)
            {
              Database.Publish(snapshot, changed, tx.CommitTimestamp);
              temporary = renamed ?? temporary;
            }
          }
          finally
          {
            Database.SchemaLock.ExitWriteLock();
          }
        }
        catch (ZoneTreeSqlException e) when (e.Code == ZoneTreeSqlErrorCode.Busy)
        {
          tx.Rollback();
        }
        catch
        {
          tx.Rollback();
          throw;
        }
        if (committed)
          return;
        // A DROP can run cascading writes and their triggers before a
        // conflict. The next attempt must see the original session values.
        (TotalChanges, LastInsertRowid) = before;
        if (DateTime.UtcNow > deadline)
          throw ZoneTreeSqlException.Conflict();
        Thread.Sleep(Random.Shared.Next(1, 5));
      }
    }
    finally
    {
      ReleaseDdlGate();
    }
  }

  // ───────────────────────────── Autocommit ─────────────────────────────

  /// <summary>
  /// Where an autocommit statement's conflict retries stopped in an async method (<see cref="RunAutocommit"/>):
  /// the attempts so far, when they give up, and the wait before the next, in milliseconds. The method awaits
  /// the wait and runs the statement again with <see cref="Resume"/> set, which goes on with them.
  /// </summary>
  internal struct AutocommitRetries
  {
    public int Attempts;

    public DateTime Deadline;

    public int Wait;

    public bool Resume;

    public bool DeferForeignKeys;

    /// <summary>The retries stopped at a wait, which the async method awaits.</summary>
    public readonly bool Stopped => Deadline != default && !Resume;
  }

  /// <summary>
  /// Runs a writing statement in its own transaction, retrying conflicts with a new
  /// snapshot until the busy timeout passes, with a jittered wait from the third attempt. An
  /// async method does not block its thread in the wait: the retries stop there, leaving
  /// <paramref name="retries"/> for the method to await the wait and run the statement again.
  /// </summary>
  internal DmlResult RunAutocommit(ZoneTreeSqlStatement statement, ref AutocommitRetries retries)
  {
    if (retries.Resume)
      DeferForeignKeys = retries.DeferForeignKeys;
    var deadline = retries.Resume ? retries.Deadline : DateTime.UtcNow + BusyTimeout;
    var attempt = retries.Resume ? retries.Attempts : 0;
    var before = (TotalChanges, LastInsertRowid);
    retries = default;
    while (true)
    {
      var serialized = Database.Options.WriteConcurrency == WriteConcurrency.Serialized;
      if (serialized)
        AcquireWriterGate();
      try
      {
        var tx = statement.SpareAutocommit;
        if (tx == null)
          tx = new Transaction(Database.Store, false, false, recordUndo: false);
        else
        {
          statement.SpareAutocommit = null;
          tx.RestartAutocommit();
        }
        deferredKeys = null;
        try
        {
          try
          {
            var result = statement.RunPlan(tx);
            CheckDeferredKeys(tx);
            if (CommitWrite(tx))
            {
              // An async durable commit still owns its transaction until EndSync.
              if (pendingSync == null && result.Returning == null && tx.TryRecycleAutocommit())
                statement.SpareAutocommit = tx;
              return result;
            }
          }
          catch (ZoneTreeSqlException e) when (e.Resolution == ConflictAction.Fail)
          {
            // Commit the successful prefix before reporting FAIL, even to an
            // async caller. A commit conflict retries the entire attempt.
            CheckDeferredKeys(tx);
            if (CommitWrite(tx, allowDeferredSync: false))
              throw;
          }
        }
        catch (ZoneTreeSqlException e) when (e.Code == ZoneTreeSqlErrorCode.Busy)
        {
          tx.Rollback();
        }
        catch (ZoneTreeSqlException e) when (e.Code == ZoneTreeSqlErrorCode.Schema)
        {
          // The statement retries this attempt after rebuilding its plan.
          tx.Rollback();
          (TotalChanges, LastInsertRowid) = before;
          throw;
        }
        catch
        {
          tx.Rollback();
          throw;
        }
      }
      finally
      {
        if (serialized)
          ReleaseWriterGate();
      }
      // A discarded attempt may already have run triggers and FK actions.
      // Restore their observable state before a synchronous or async retry.
      (TotalChanges, LastInsertRowid) = before;
      if (DateTime.UtcNow > deadline)
        throw ZoneTreeSqlException.Conflict();
      if (++attempt >= 3)
      {
        var wait = Random.Shared.Next(0, Math.Min(attempt, 10));
        if (!deferSync)
          Thread.Sleep(wait);
        else if (wait > 0)
        {
          // An async method's statement: the method awaits the wait, then runs the statement again.
          retries = new AutocommitRetries { Attempts = attempt, Deadline = deadline, Wait = wait, DeferForeignKeys = DeferForeignKeys };
          throw ZoneTreeSqlException.Conflict();
        }
      }
    }
  }

  // ───────────────────────────── Reset ─────────────────────────────

  /// <summary>
  /// The statements of the session in the middle of an execution, a list through their links:
  /// each joins it when an execution starts with rows to come and leaves when the execution ends.
  /// </summary>
  ZoneTreeSqlStatement running;

  Action<Transaction> endReads;

  /// <summary>
  /// A rollback undid what the queries of a read-write transaction read in it: they read no further,
  /// not even the rows they hold, as no committed state ever had them.
  /// </summary>
  void EndReadsOf(Transaction tx)
  {
    for (var s = running; s != null; s = s.NextRunning)
      s.EndAfterRollback(tx);
  }

  /// <summary>Tests: whether the session holds a snapshot, by a statement's execution, its cached read or its transaction.</summary>
  internal bool PinsSnapshot => running != null || cachedRead != null || explicitTx != null;

  internal void Track(ZoneTreeSqlStatement statement)
  {
    statement.Running = true;
    statement.PreviousRunning = null;
    statement.NextRunning = running;
    if (running != null)
      running.PreviousRunning = statement;
    running = statement;
  }

  internal void Untrack(ZoneTreeSqlStatement statement)
  {
    if (!statement.Running)
      return;
    statement.Running = false;
    var previous = statement.PreviousRunning;
    var next = statement.NextRunning;
    if (previous != null)
      previous.NextRunning = next;
    else
      running = next;
    if (next != null)
      next.PreviousRunning = previous;
    statement.PreviousRunning = null;
    statement.NextRunning = null;
  }

  void EndSessionWork()
  {
    // Close iterators before rolling back their transaction.
    while (running is { } statement)
      statement.Reset();
    if (explicitActive)
    {
      explicitTx?.Rollback();
      RestoreTemporary();
      EndExplicit();
    }
    else
      ++TransactionVersion; // Discard pending reader statements even in autocommit.
    ReleaseCachedSnapshot();
    DropTemporary();
    deferredKeys = null;
  }

  /// <summary>
  /// Returns the session to the state of one the database just opened, for a pool that hands it
  /// to its next user. It rolls back the open transaction, savepoints included; resets every
  /// statement of the session in the middle of an execution, as its <see cref="ZoneTreeSqlStatement.Reset"/>
  /// does, so none keeps a snapshot, iterators or spill files; ends the cached read snapshot; drops
  /// the session's TEMP tables, indexes, views and triggers; restores the settings a new session
  /// starts with (<see cref="Synchronous"/>, <see cref="CaseSensitiveLike"/>, <see cref="ForeignKeys"/>,
  /// <see cref="DeferForeignKeys"/>, <see cref="BusyTimeout"/>, <see cref="QueryMemoryLimit"/>,
  /// <see cref="ReadOnly"/> as PRAGMA query_only sets it, <see cref="MaxDegreeOfParallelism"/>, PRAGMA number_type); and
  /// clears <see cref="LastInsertRowid"/>, <see cref="Changes"/> and <see cref="TotalChanges"/>.
  /// </summary>
  /// <remarks>
  /// It keeps what a pool wants to keep: the prepared statements, which stay usable with their
  /// bindings, and the session's cached statements and plans, which hold no bindings (a plan whose
  /// LIKE was bound for the other <see cref="CaseSensitiveLike"/> binds again when it next runs); and
  /// the host's <see cref="Restrictions"/> and <see cref="Administration"/>. Its cost is a few field
  /// writes when the session holds nothing. Dropping a TEMP table deletes its rows, as when the
  /// session closes, so it costs time in proportion to them. An interrupt that came while no statement ran stops nothing, as before.
  /// Call it while no statement of the session runs.
  /// </remarks>
  public void Reset()
  {
    ThrowIfDisposed();
    EndSessionWork();
    Synchronous = Database.Options.Synchronous;
    CaseSensitiveLike = false;
    NumberType = SqlType.Null;
    ForeignKeys = Database.Options.ForeignKeys;
    DeferForeignKeys = false;
    busyTimeout = WithinBusyTimeoutRange(Database.Options.BusyTimeout);
    queryMemoryLimit = Math.Max(0, Database.Options.QueryMemoryLimit);
    readOnly = false;
    maxDegreeOfParallelism = 0;
    LastInsertRowid = 0;
    Changes = 0;
    TotalChanges = 0;
    // Every field, decided. Cleared above: the running list; the transaction's state by the
    // rollback and EndExplicit (explicitActive, explicitTx, pendingCatalog, pendingSnapshot,
    // pendingChanged, savepoints, temporaryAtBegin, the DDL and writer gates; explicitReadOnly and
    // explicitSnapshot are read only while a transaction is open, and BEGIN sets them); cachedRead,
    // whose start time then counts for nothing; the TEMP catalog and its merged views by
    // DropTemporary; deferredKeys, the settings and the counters here.
    // Kept: Database, restrictions and Administration, the host's; the statement and plan caches,
    // which hold prepared work and no state of a user; the interrupt source, which a statement
    // replaces when it starts after an interrupt no statement took, so a stale interrupt stops
    // nothing; and the state of a running async method (deferSync, asyncCancellation, pendingSync, releaseWriterGateAfterSync,
    // writerGateAhead), which belongs to a call in progress and is clear between calls.
  }

  /// <summary>
  /// Ends active statements, rolls back the open transaction, drops TEMP objects and disposes
  /// cached statements. Prepared statements can no longer execute.
  /// </summary>
  public void Dispose()
  {
    if (disposed)
      return;
    disposed = true;
    EndSessionWork();
    statementCache.Clear(static statement => statement.Dispose());
    planCache.Clear();
    lastInsert = null;
  }
}
