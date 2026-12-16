using System.Collections.Concurrent;
using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Transactions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql;

/// <summary>
/// An open database. Thread-safe: sessions on any threads share it.
/// </summary>
public sealed class ZoneTreeSqlDatabase : IDisposable
{
  volatile CatalogSnapshot catalog;

  readonly ConcurrentDictionary<int, TableRuntime> runtimes = new();

  /// <summary>
  /// The parse cache's newer generation, which takes the texts the sessions parse, and its older (<see cref="Parse"/>).
  /// </summary>
  volatile ParseGeneration parsed = new();

  volatile ParseGeneration parsedBefore = new();

  /// <summary>Held by the thread that turns the parse cache's generations (<see cref="TurnParseCache"/>).</summary>
  readonly Lock parseCacheTurn = new();

  readonly ConcurrentDictionary<IndexDef, VExpr> partialIndexPredicates = new();

  long executionId;

  /// <summary>Explicit transactions open in any session (the truncate optimization waits for none).</summary>
  internal int OpenTransactions;

  int disposed;

  internal Store Store { get; }

  internal CatalogSnapshot Catalog => catalog;

  readonly FunctionRegistry functions = new();

  /// <summary>
  /// Registers a scalar function for SQL on this database, in place of a built-in one of
  /// the same name. Its result is converted to <paramref name="returnType"/> losslessly.
  /// A deterministic function may be folded over constants; it may not appear in an
  /// index expression, which must bind without the application.
  /// </summary>
  /// <param name="name">The function's name, matched without regard to case.</param>
  /// <param name="arguments">The number of arguments, or -1 for any.</param>
  /// <param name="returnType">The type of the function's result.</param>
  /// <param name="function">Computes the result from the argument values.</param>
  /// <param name="deterministic">True when the same arguments always give the same result.</param>
  public void CreateFunction(string name, int arguments, SqlType returnType, ZoneTreeSqlFunction function, bool deterministic = true) =>
      functions.AddScalar(name, arguments, returnType, function, deterministic);

  /// <summary>
  /// Registers a collation for every database of the process, for COLLATE clauses, column
  /// collations and indexes. Indexes store keys in its order: a database that uses it must
  /// have it registered, with the same order, before its statements run.
  /// </summary>
  public static void RegisterCollation(string name, ZoneTreeSqlCollation sortKey) => Collations.Register(name, sortKey);

  /// <summary>Registers a collation that orders text as a culture does, through its sort keys.</summary>
  public static void RegisterCollation(string name, System.Globalization.CompareInfo compareInfo, System.Globalization.CompareOptions options = System.Globalization.CompareOptions.None)
  {
    ArgumentNullException.ThrowIfNull(compareInfo);
    Collations.Register(name, utf8 => compareInfo.GetSortKey(System.Text.Encoding.UTF8.GetString(utf8), options).KeyData);
  }

  /// <summary>
  /// Registers an aggregate function, also usable as a window function. Each group's state
  /// starts from <paramref name="seed"/> and folds rows through <paramref name="step"/>,
  /// NULL arguments included; <paramref name="result"/> gives the value. With
  /// <paramref name="merge"/>, which combines the states of disjoint rows, the aggregate
  /// runs in parallel over large tables.
  /// </summary>
  public void CreateAggregate<TState>(string name, int arguments, SqlType returnType, Func<TState> seed, ZoneTreeSqlAggregateStep<TState> step,
      Func<TState, SqlValue> result, Func<TState, TState, TState> merge = null) =>
      functions.AddAggregate(name, arguments, returnType, seed, step, result, merge);

  /// <summary>
  /// Registers a table-valued function for SQL on this database, as json_each and generate_series are:
  /// <c>FROM name(arguments)</c> reads the rows <paramref name="function"/> adds, with the columns given here, and a
  /// query filters, orders, joins and limits them as it does a table's. A host gives SQL its own state this way,
  /// such as a server's sessions. The function runs on the statement's thread when the query first reads its rows,
  /// for the session that runs the query: without arguments, once per execution; with arguments, each time the query
  /// reads them, as for each row of the FROM items before it that its arguments read. Registering a name again
  /// replaces the function; a built-in table-valued function's name is refused.
  /// </summary>
  /// <param name="name">The function's name, matched without regard to case.</param>
  /// <param name="arguments">The number of arguments, or -1 for any.</param>
  /// <param name="columns">The columns of its rows: names, distinct without regard to case, and types.</param>
  /// <param name="function">Adds the rows, for the session that runs the query.</param>
  public void CreateTableFunction(string name, int arguments, IReadOnlyList<(string Name, SqlType Type)> columns, ZoneTreeSqlTableFunction function) =>
      functions.AddTable(name, arguments, columns, function);

  /// <summary>The options the database opened with.</summary>
  public ZoneTreeSqlOptions Options { get; }

  /// <summary>
  /// Opened with <see cref="ZoneTreeSqlOptions.ReadOnly"/>: every session is read-only, and
  /// statements that would change the database fail with <see cref="ZoneTreeSqlErrorCode.ReadOnly"/>.
  /// </summary>
  public bool IsReadOnly { get; }

  internal void EnsureWritable()
  {
    if (IsReadOnly)
      throw ZoneTreeSqlException.ReadOnlyDatabase();
  }

  /// <summary>Serializes DDL transactions.</summary>
  internal SemaphoreSlim DdlGate { get; } = new(1, 1);

  /// <summary>One writer at a time in serialized-writer mode.</summary>
  internal SemaphoreSlim WriterGate { get; } = new(1, 1);

  /// <summary>DML commits hold it shared, DDL commit and publication exclusive.</summary>
  internal ReaderWriterLockSlim SchemaLock { get; } = new(LockRecursionPolicy.NoRecursion);

  /// <summary>
  /// Durable DML commits whose sync an async method awaits. A blocking commit holds the schema lock
  /// until its commit is visible; such a commit leaves it once ZoneTree decided it, before the sync.
  /// </summary>
  int deferredSyncs;

  /// <summary>Counts a commit that leaves the schema lock before its sync; called under the lock.</summary>
  internal void BeginDeferredSync() => Interlocked.Increment(ref deferredSyncs);

  /// <summary>
  /// Uncounts it once its commit is visible. The count never goes below zero, so an end without a
  /// begin cannot make <see cref="WaitForDeferredSyncs"/> wait for good.
  /// </summary>
  internal void EndDeferredSync()
  {
    var count = Volatile.Read(ref deferredSyncs);
    while (count > 0)
    {
      var seen = Interlocked.CompareExchange(ref deferredSyncs, count - 1, count);
      if (seen == count)
        return;
      count = seen;
    }
  }

  /// <summary>Tests: the commits counted by <see cref="BeginDeferredSync"/> and not yet ended.</summary>
  internal int DeferredSyncs => Volatile.Read(ref deferredSyncs);

  /// <summary>
  /// Waits, under the schema lock held exclusive, until the commits that left the lock before their
  /// sync are visible, as if they had held it until then. None can start while the lock is held.
  /// </summary>
  internal void WaitForDeferredSyncs()
  {
    var spin = new SpinWait();
    while (Volatile.Read(ref deferredSyncs) > 0)
      spin.SpinOnce();
  }

  ZoneTreeSqlDatabase(ZoneTreeSqlOptions options)
  {
    Options = options;
    IsReadOnly = options.ReadOnly;
    Store = Store.Open(options);
    TempDirectory = ResolveTempDirectory(options, Store.SingleFile, out var ownsTemp);
    try
    {
      // Spill files a crash left behind; the directory is the database's own.
      if (ownsTemp)
        EmptyTempDirectory(TempDirectory);
      using (var tx = new Transaction(Store, readOnly: true, snapshotIsolation: false, recordUndo: false))
        catalog = CatalogStore.Load(tx, functions);
      // A read-only database leaves what a crash or a drop left: it writes nothing.
      if (!IsReadOnly)
        DropTemporaryData();
      Purger = new StoragePurger(Store);
      // Drops that committed before a restart finish now.
      SchedulePurge();
    }
    catch
    {
      Store.Dispose();
      throw;
    }
  }

  /// <summary>Opens or creates the database in a directory.</summary>
  public static ZoneTreeSqlDatabase Open(string directory) => Open(new ZoneTreeSqlOptions { DataDirectory = directory });

  /// <summary>
  /// Opens or creates a database with options. A database that is not in memory needs
  /// <see cref="ZoneTreeSqlOptions.DataDirectory"/>.
  /// </summary>
  public static ZoneTreeSqlDatabase Open(ZoneTreeSqlOptions options)
  {
    ArgumentNullException.ThrowIfNull(options);
    if (!options.InMemory && string.IsNullOrEmpty(options.DataDirectory))
      throw new ArgumentException("A data directory is required for a database that is not in memory.", nameof(options));
    if (options.OutOfRowThreshold < 0)
      throw new ArgumentOutOfRangeException(nameof(options), options.OutOfRowThreshold, "OutOfRowThreshold cannot be negative.");
    if (options.PlanBufferLimit < 0)
      throw new ArgumentOutOfRangeException(nameof(options), options.PlanBufferLimit, "PlanBufferLimit cannot be negative; zero keeps every plan.");
    if (options.CheckpointInterval < TimeSpan.Zero || options.CheckpointInterval.TotalMilliseconds > int.MaxValue)
      throw new ArgumentOutOfRangeException(nameof(options), options.CheckpointInterval,
          "CheckpointInterval is from zero, which turns it off, to int.MaxValue milliseconds.");
    return new ZoneTreeSqlDatabase(options);
  }

  /// <summary>Creates a database that lives in memory only.</summary>
  public static ZoneTreeSqlDatabase OpenInMemory() => Open(new ZoneTreeSqlOptions { InMemory = true });

  /// <summary>Opens a session: a connection to this database, for one thread at a time.</summary>
  public ZoneTreeSqlSession OpenSession()
  {
    ObjectDisposedException.ThrowIf(disposed != 0, this);
    return new ZoneTreeSqlSession(this);
  }

  internal long NextExecutionId() => Interlocked.Increment(ref executionId);

  /// <summary>Where statements spill to disk under a memory limit (<see cref="ZoneTreeSqlOptions.TempDirectory"/>).</summary>
  internal string TempDirectory { get; }

  long spillFiles;

  long spilledBytes;

  /// <summary>Spill files statements created since the database opened: tests check that a spill happened.</summary>
  internal long SpillFiles => Interlocked.Read(ref spillFiles);

  /// <summary>Bytes statements wrote to spill files since the database opened.</summary>
  internal long SpilledBytes => Interlocked.Read(ref spilledBytes);

  internal void CountSpillFile() => Interlocked.Increment(ref spillFiles);

  internal void CountSpilledBytes(long bytes) => Interlocked.Add(ref spilledBytes, bytes);

  /// <summary>
  /// The spill directory: the option when set; a directory database's own temp directory,
  /// which ownsTemp marks, so it is emptied at open; else the system's temporary directory.
  /// A read-only database changes nothing in its directory.
  /// </summary>
  static string ResolveTempDirectory(ZoneTreeSqlOptions options, bool singleFile, out bool ownsTemp)
  {
    ownsTemp = false;
    if (!string.IsNullOrEmpty(options.TempDirectory))
      return Path.GetFullPath(options.TempDirectory);
    if (options.InMemory || singleFile || options.ReadOnly)
      return Path.GetTempPath();
    ownsTemp = true;
    return Path.Combine(Path.GetFullPath(options.DataDirectory), "temp");
  }

  static void EmptyTempDirectory(string directory)
  {
    if (!Directory.Exists(directory))
      return;
    foreach (var file in Directory.EnumerateFiles(directory, "*.spill"))
    {
      try
      {
        File.Delete(file);
      }
      catch (IOException)
      {
        // In use or gone: a later open tries again.
      }
      catch (UnauthorizedAccessException)
      {
      }
    }
  }

  /// <summary>
  /// Storage and object ids of TEMP objects start here: their keys sort after every stored
  /// table's, so what a crash left of them is one key range.
  /// </summary>
  internal const int TemporaryIdStart = 1 << 30;

  int temporaryId = TemporaryIdStart;

  internal int NextTemporaryId() => Interlocked.Increment(ref temporaryId);

  /// <summary>Deletes the rows of TEMP tables that sessions of a crashed process left.</summary>
  void DropTemporaryData()
  {
    var b = new KeyBuilder();
    b.WriteInt64(TemporaryIdStart);
    var start = b.ToKey();
    // Nearly every open finds none. A write transaction would reserve transaction ids, a
    // write that the close then syncs and records in the metadata.
    using (var probe = new Transaction(Store, readOnly: true, snapshotIsolation: false, recordUndo: false))
    using (var it = probe.CreateIterator(false, 0, false))
    {
      it.Seek(in start);
      if (!it.Next())
        return;
    }
    while (true)
    {
      using var tx = new Transaction(Store, readOnly: false, snapshotIsolation: false, recordUndo: false) { AllowWriteBehind = false };
      var keys = new List<StoreKey>();
      using (var it = tx.CreateIterator(false, 0, false))
      {
        it.Seek(in start);
        while (keys.Count < 10_000 && it.Next())
          keys.Add(it.CurrentKey);
      }
      if (keys.Count == 0)
        return;
      foreach (var k in keys)
        tx.Delete(in k, null);
      tx.TryCommit(durable: false);
    }
  }

  /// <summary>The most texts the parse cache keeps: half in each generation.</summary>
  internal const int ParseCacheTexts = 16_384;

  /// <summary>
  /// The most bytes the texts in the parse cache hold: half in each generation. A text that would hold more than an
  /// eighth of a generation's is not kept.
  /// </summary>
  internal const long ParseCacheBytes = 64L << 20;

  /// <summary>A text's statements in the parse cache, with the bytes they and the text hold.</summary>
  sealed class ParsedText(List<Statement> statements, long bytes) : List<Statement>(statements)
  {
    public readonly long Bytes = bytes;
  }

  /// <summary>A generation of the parse cache: its texts, how many, and the bytes they hold.</summary>
  sealed class ParseGeneration
  {
    public readonly ConcurrentDictionary<string, ParsedText> Texts = new();

    int count;

    long bytes;

    /// <summary>Counts a text it took; true when that fills it.</summary>
    public bool Fills(ParsedText text)
    {
      var texts = Interlocked.Increment(ref count);
      return Interlocked.Add(ref bytes, text.Bytes) >= ParseCacheBytes / 2 || texts >= ParseCacheTexts / 2;
    }
  }

  /// <summary>
  /// The statements of a text, which the sessions share: from the parse cache, or parsed and kept there. A text
  /// counts the bytes parsing it allocated, a bound of what its statements hold, and its own. The cache keeps two
  /// generations: the texts parsed, and those the older generation kept and a session takes, go to the newer. When
  /// the newer is full, the older is dropped and the newer takes its place, so a text stays while sessions take it
  /// once a generation, and a text found in the newer costs one lookup.
  /// </summary>
  internal List<Statement> Parse(string sql)
  {
    var newer = parsed;
    if (newer.Texts.TryGetValue(sql, out var cached))
      return cached;
    if (!parsedBefore.Texts.TryGetValue(sql, out cached))
    {
      var allocated = GC.GetAllocatedBytesForCurrentThread();
      var statements = SqlParser.Parse(sql);
      // The session reuses the plan across literal rows. Caching every row's distinct
      // text and syntax would evict the rest of the database's working set on import.
      if (statements is [InsertStatement { IsLiteralRow: true }])
        return statements;
      var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated + 2L * sql.Length + 24;
      if (bytes > ParseCacheBytes / 16)
      {
        foreach (var statement in statements)
          statement.SkipSessionCache = statement is not InsertStatement { IsLiteralRow: true };
        return statements;
      }
      cached = new ParsedText(statements, bytes);
    }
    if (newer.Texts.TryAdd(sql, cached) && newer.Fills(cached))
      TurnParseCache(newer);
    return cached;
  }

  /// <summary>Drops the parse cache's older generation, and makes a full newer one the older.</summary>
  void TurnParseCache(ParseGeneration full)
  {
    lock (parseCacheTurn)
    {
      // Another thread turned it.
      if (parsed != full)
        return;
      parsedBefore = full;
      parsed = new ParseGeneration();
    }
  }

  internal TableRuntime Runtime(TableDef table) => runtimes.GetOrAdd(table.StorageId, static _ => new TableRuntime());

  int nextTableStorageId;

  // Called under DdlGate. A rollback restores the catalog counter, but the
  // discarded table's rowid allocator and durable reservations survive it.
  internal int AllocateTableStorageId(CatalogStore.DatabaseRecord record, bool autoIncrement)
  {
    var id = Math.Max(record.NextStorageId, nextTableStorageId);
    // On reopen only the reservations survive.
    while (autoIncrement && ReadRowidHighWater(id) > 0)
      ++id;
    nextTableStorageId = record.NextStorageId = id + 1;
    return id;
  }

  static StoreKey HighWaterKey(int storageId)
  {
    var b = new KeyBuilder();
    b.WriteInt64(1);
    b.WriteInt64(storageId);
    return b.ToKey();
  }

  /// <summary>The largest rowid an AUTOINCREMENT table reserved, from the system tree.</summary>
  internal long ReadRowidHighWater(int storageId) =>
      Store.System.TryGet(HighWaterKey(storageId), out var v) && v.Length == 8 ? BitConverter.ToInt64(v) : 0;

  /// <summary>
  /// Reserves rowids up to a high-water mark. The system tree is not transactional: the
  /// mark only grows, so a rolled-back insert leaves a gap and no rowid is ever reused.
  /// </summary>
  internal void WriteRowidHighWater(int storageId, long value)
  {
    EnsureWritable();
    Store.System.Upsert(HighWaterKey(storageId), BitConverter.GetBytes(value));
  }

  readonly ConcurrentDictionary<int, TableStatistics> statistics = new();

  static StoreKey StatisticsKey(int storageId)
  {
    var b = new KeyBuilder();
    b.WriteInt64(2);
    b.WriteInt64(storageId);
    return b.ToKey();
  }

  /// <summary>What the last ANALYZE measured of a table, or null.</summary>
  internal TableStatistics Statistics(TableDef table) =>
      statistics.GetOrAdd(table.StorageId, id => Store.System.TryGet(StatisticsKey(id), out var v) ? TableStatistics.Deserialize(v) : null);

  internal void SaveStatistics(TableDef table, TableStatistics value)
  {
    EnsureWritable();
    Store.System.Upsert(StatisticsKey(table.StorageId), value.Serialize());
    statistics[table.StorageId] = value;
  }

  internal bool PartialIndexMatches(IndexDef index, SqlValue[] row)
  {
    var predicate = partialIndexPredicates.GetOrAdd(index, static (i, database) =>
    {
      var version = database.functions.Version;
      var binder = new Binder(database.catalog, null, null, false);
      var bound = binder.BindPartialIndex(i);
      Interlocked.CompareExchange(ref i.PredicateVersion, version, -1);
      return new ExpressionCompiler(null).Compile(bound);
    }, this);
    // Rebinding alone cannot change membership of rows already indexed.
    // Inspect dependencies only when the function registry changes.
    var previous = Volatile.Read(ref index.PredicateVersion);
    var current = functions.Version;
    if (previous != current)
    {
      foreach (var node in SqlNodes.Descendants(index.Where))
        if (node is FunctionExpr call && functions.ScalarChangedSince(call.Name, previous))
          throw ZoneTreeSqlException.Error($"function {call.Name} changed. Drop and recreate partial index {index.Name}");
      Volatile.Write(ref index.PredicateVersion, current);
    }
    var types = index.Table.Columns.Select(c => c.Type).Append(SqlType.Integer).ToArray();
    var chunk = new DataChunk(types, 1);
    for (var c = 0; c < types.Length && c < row.Length; ++c)
      chunk.Columns[c].Set(0, in row[c]);
    chunk.Count = 1;
    lock (predicate)
    {
      var v = predicate.Evaluate(chunk, new ExecContext { Database = this, StatementTime = DateTime.UtcNow });
      return !v.IsNull(0) && v.I64[0] != 0;
    }
  }

  /// <summary>
  /// Publishes a catalog after the DDL transaction that made it committed. Called under
  /// the schema lock held exclusive.
  /// </summary>
  internal void Publish(CatalogSnapshot snapshot, List<TableDef> changed, long commitTimestamp)
  {
    var previous = catalog;
    foreach (var t in changed)
      t.Version = commitTimestamp;
    // Every definition the new snapshot no longer holds is stale.
    foreach (var t in previous.Tables.Values)
    {
      if (!snapshot.Tables.TryGetValue(t.Name, out var current) || !ReferenceEquals(current, t))
        t.IsCurrent = false;
    }
    foreach (var t in snapshot.Tables.Values)
      t.IsCurrent = true;
    partialIndexPredicates.Clear();
    catalog = snapshot;
    SchedulePurge();
  }

  void SchedulePurge()
  {
    if (Options.PurgeDroppedStorage && !IsReadOnly)
      Purger.Schedule();
  }

  /// <summary>Deletes the keys of dropped tables and indexes in the background.</summary>
  internal StoragePurger Purger { get; private set; }

  /// <summary>Moves memory segments to disk and waits for the merges. A read-only database refuses it.</summary>
  public void Checkpoint()
  {
    EnsureWritable();
    Store.Checkpoint();
  }

  /// <summary>
  /// Backs the database up into a new database while sessions go on reading and writing: ZoneTree's live backup
  /// copies its disk segments as files and writes out its memory segments, so no row is rewritten. The copy
  /// opens with <see cref="Open(ZoneTreeSqlOptions)"/> as any database, and holds the database at one commit:
  /// every commit that returned before the call, no commit that began after the call returned, and each
  /// transaction whole or not at all. See docs/design.md §1.1.
  /// </summary>
  /// <param name="destination">
  /// A path where nothing is, or an empty directory for a directory copy. The copy appears there only when it is
  /// complete. Until then it is built in a work directory beside the destination, which needs up to twice the
  /// database's size.
  /// </param>
  /// <param name="singleFile">
  /// True for a single-file copy (§2.7), false for a directory; null, the default, takes the database's layout.
  /// An in-memory database backs up to either.
  /// </param>
  /// <param name="cancellationToken">
  /// Stops the backup, which then leaves nothing behind and fails with <see cref="ZoneTreeSqlErrorCode.Interrupt"/>,
  /// as the async methods of statements do. It is checked throughout the copying of the database's files, and
  /// between the restores that turn them into the copy's two trees.
  /// </param>
  /// <exception cref="ZoneTreeSqlException">
  /// The destination already exists (<see cref="ZoneTreeSqlErrorCode.Error"/>), or the token was cancelled
  /// (<see cref="ZoneTreeSqlErrorCode.Interrupt"/>).
  /// </exception>
  public ValueTask BackupAsync(string destination, bool? singleFile = null, CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(destination);
    ObjectDisposedException.ThrowIf(disposed != 0, this);
    return new ValueTask(OnlineBackup.RunAsync(this, destination, singleFile, cancellationToken));
  }

  /// <summary>Backs the database up into a new database, as <see cref="BackupAsync"/> does, and blocks until it is done.</summary>
  public void Backup(string destination, bool? singleFile = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(destination);
    ObjectDisposedException.ThrowIf(disposed != 0, this);
    // Off the caller's synchronization context, which ZoneTree's restore would otherwise resume on.
    Task.Run(() => OnlineBackup.RunAsync(this, destination, singleFile, CancellationToken.None)).GetAwaiter().GetResult();
  }

  /// <summary>
  /// True while the database merges segments in the background. <see cref="Dispose"/> waits for a running merge
  /// to finish, which on a large database can take a while; <see cref="CancelMerges"/> stops it instead.
  /// </summary>
  public bool IsMerging => Store.IsMerging;

  /// <summary>
  /// Asks the running background merges to stop at their next check. A stopped merge discards its partial output
  /// and changes no data: the segments it read stay as they were, and it runs again later, after the next open at
  /// the latest. Call it before <see cref="Dispose"/> to close without waiting for a merge.
  /// </summary>
  public void CancelMerges() => Store.CancelMerges();

  /// <summary>Closes the database. A merge that is running finishes first, unless <see cref="CancelMerges"/> stopped it.</summary>
  public void Dispose()
  {
    if (Interlocked.Exchange(ref disposed, 1) != 0)
      return;
    Purger?.Dispose();
    Store.Dispose();
    SchemaLock.Dispose();
  }
}
