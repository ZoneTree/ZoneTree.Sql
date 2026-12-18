using System.Runtime.CompilerServices;
using ZoneTree.Segments;
using ZoneTree.Sql.Storage;
using ZoneTree.Transactional;
using ZoneTree.Transactional.Versioning;

namespace ZoneTree.Sql.Transactions;

/// <summary>
/// A SQL transaction over one ZoneTree transaction.
/// </summary>
/// <remarks>
/// ZoneTree stores a transaction's writes as it makes them and has no partial rollback.
/// A failing statement must undo only its own writes, and ROLLBACK TO must undo back to
/// a savepoint, so an explicit transaction records the value each write replaced and
/// writes those values back to undo (docs/design.md §5.2). Before-images are references
/// to stored arrays, which never change, so recording copies nothing. Autocommit
/// statements record nothing: their failure rolls back the ZoneTree transaction.
/// </remarks>
internal sealed class Transaction : IDisposable
{
  readonly record struct UndoEntry(StoreKey Key, byte[] Before);

  readonly ITransactionalZoneTree<StoreKey, byte[]> tree;

  IReadTransaction<StoreKey, byte[]> reader;

  ITransaction<StoreKey, byte[]> writer;

  List<UndoEntry> undo;

  public Execution.SequenceRestore Sequences;

  /// <summary>Writes after this many go to background workers (docs/perf.md).</summary>
  internal const int WriteBehindThreshold = 4096;

  WriteBehind behind;

  InsertFilter filter;

  int directWrites;

  /// <summary>Hands the rest of a large transaction's writes to background workers.</summary>
  public bool AllowWriteBehind { get; set; } = true;

  readonly bool canIngest;

  /// <summary>Keys written after which the transaction's later inserts ingest.</summary>
  readonly int ingestThresholdKeys;

  bool ingesting;

  readonly RowCache cache;

  /// <summary>A reader's snapshot, for the row cache.</summary>
  readonly long snapshot;

  /// <summary>Hashes for cache invalidation, one per write until the whole cache is invalidated.</summary>
  int[] written;

  int writtenCount;

  bool writtenAll;

  public Transaction(
      Store store,
      bool readOnly,
      bool snapshotIsolation,
      bool recordUndo)
  {
    if (!readOnly && store.ReadOnly)
      throw ZoneTreeSqlException.ReadOnlyDatabase();
    tree = store.Tree;
    cache = store.RowCache;
    canIngest = store.IngestLargeTransactions;
    if (canIngest)
    {
      // The switch comes after the transaction wrote this many keys the usual way
      // (Store.IngestThresholdKeys); ZoneTree then ingests the rest at the commit.
      ingestThresholdKeys = Math.Max(store.IngestThresholdKeys, store.IngestMinimumKeys);
    }
    IsReadOnly = readOnly;
    SnapshotIsolation = snapshotIsolation;
    RecordUndo = recordUndo;
    if (readOnly)
    {
      reader = tree.BeginReadOnlyTransaction();
      snapshot = reader.SnapshotTimestamp;
    }
    else
    {
      writer = tree.BeginTransaction(snapshotIsolation ? TransactionIsolationLevel.Snapshot : TransactionIsolationLevel.Serializable);
      reader = writer;
    }
  }

  public bool IsReadOnly { get; }

  // Only an idle statement may keep this wrapper. The underlying transaction
  // has ended and been disposed. Scans can keep their iterator owner's identity,
  // so never recycle a wrapper that handed out an iterator.
  bool openedIterator;

  public bool TryRecycleAutocommit()
  {
    if (!IsEnded || Failed || IsReadOnly || SnapshotIsolation || RecordUndo || openedIterator ||
        behind != null || ingesting || writtenAll || writtenCount > 16 || filter != null ||
        otherDependencies != null || protectedTables != null || Sequences != null)
      return false;
    firstDependency = null;
    reader = writer = null;
    return true;
  }

  public void RestartAutocommit()
  {
    System.Diagnostics.Debug.Assert(IsEnded && writer == null && reader == null);
    writer = tree.BeginTransaction(TransactionIsolationLevel.Serializable);
    reader = writer;
    HasWrites = IsEnded = false;
    WriteVersion = 0;
    directWrites = writtenCount = 0;
  }

  public bool SnapshotIsolation { get; }

  /// <summary>True in explicit transactions: every write records its before-image.</summary>
  public bool RecordUndo { get; set; }

  /// <summary>Set once a conflict was detected: the transaction can only roll back.</summary>
  public bool Failed { get; private set; }

  public bool IsEnded { get; private set; }

  public long SnapshotTimestamp => reader.SnapshotTimestamp;

  public IReadTransaction<StoreKey, byte[]> Reader => reader;

  public ITransaction<StoreKey, byte[]> Writer => writer;

  public bool HasWrites { get; private set; }

  /// <summary>Counts writes and undos: unchanged, what the transaction reads is unchanged.</summary>
  public long WriteVersion { get; private set; }

  /// <summary>The commit timestamp after a successful commit.</summary>
  public long CommitTimestamp => writer?.CommitTimestamp ?? 0;

  // Keep the common single-table transaction free of a dependency set.
  Catalog.RelationDef firstDependency;
  HashSet<Catalog.RelationDef> otherDependencies;

  public bool HasWriteDependencies => firstDependency != null;

  // Serializable conflict detection protects physical keys and ranges.
  // A replacement relation or index can move a later write outside those ranges.
  public void TrackSerializableRead(Catalog.RelationDef relation)
  {
    if (!IsReadOnly && !SnapshotIsolation)
      TrackWriteDependency(relation);
  }

  public void TrackWriteDependency(Catalog.RelationDef relation)
  {
    // Only shared definitions can be replaced by another session. TEMP schema
    // changes are this transaction's own work, including savepoint rollback.
    if (relation.Temporary || relation == firstDependency)
      return;
    if (firstDependency == null)
      firstDependency = relation;
    else
      (otherDependencies ??= []).Add(relation);
  }

  /// <summary>Called under the schema lock before committing writes.</summary>
  public Catalog.RelationDef StaleWriteDependency()
  {
    if (firstDependency == null || !firstDependency.IsCurrent)
      return firstDependency;
    if (otherDependencies != null)
      foreach (var relation in otherDependencies)
        if (!relation.IsCurrent)
          return relation;
    return null;
  }

  HashSet<int> protectedTables;

  // Schema validation and referential actions cannot allow phantoms even
  // under snapshot isolation. Record a scanned table only once per transaction.
  public void ProtectTable(Catalog.TableDef table)
  {
    if (!(protectedTables ??= []).Add(table.StorageId))
      return;
    var prefix = new KeyBuilder();
    prefix.WriteInt64(table.StorageId);
    var lower = prefix.ToKey();
    prefix.AppendPrefixEnd();
    writer.ProtectRange(in lower, prefix.ToKey());
  }

  public int UndoMark => undo?.Count ?? 0;

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool TryGet(in StoreKey key, out byte[] value, RowidProbe probe = null)
  {
    if (writer == null && cache != null)
      return TryGetCached(in key, out value, probe);
    if (behind != null && behind.TryGetPending(in key, out value, out var found))
      return found;
    return reader.TryGet(in key, out value);
  }

  /// <summary>
  /// Reads past the row cache for out-of-row chunks and integrity checks.
  /// </summary>
  public bool TryGetUncached(in StoreKey key, out byte[] value)
  {
    if (behind != null && behind.TryGetPending(in key, out value, out var found))
      return found;
    return reader.TryGet(in key, out value);
  }

  // Only for the target of an unconditional write. The write protects
  // this key against conflicts. An update that decides to skip the write
  // must register the read instead.
  public bool TryGetWriteTarget(in StoreKey key, RowidProbe probe, out byte[] value, out bool fromCheckpoint)
  {
    fromCheckpoint = false;
    if (probe != null && !HasWrites && !RecordUndo && writer != null && cache?.Commits.Settled is { } rows &&
        rows.TryRead(tree, writer.SnapshotTimestamp, probe, in key, out value))
    {
      fromCheckpoint = true;
      return true;
    }
    return TryGet(in key, out value);
  }

  bool TryGetCached(in StoreKey key, out byte[] value, RowidProbe probe)
  {
    var useCache = cache.ShouldUse(out var sample);
    ulong hash = 0;
    if (useCache)
    {
      var hit = cache.TryGet(in key, snapshot, out value, out hash);
      if (sample)
        cache.Record(hit);
      if (hit)
        return true;
    }
    if (!ReadAtSnapshot(in key, probe, out value))
      return false;
    if (useCache)
      cache.Add(in key, value, snapshot, hash);
    return true;
  }

  // Like a scan iterator, a dense lookup holds a segment lease for this
  // snapshot. Each session can read without contending on the lease count.
  IDiskSegment<VersionedKey<StoreKey>, VersionedValue<byte[]>> rowidSegment;

  bool checkedRowidSegment;

  bool ReadAtSnapshot(in StoreKey key, RowidProbe probe, out byte[] value)
  {
    if (probe == null || cache.LastBulkCommit is not { } commit)
      return reader.TryGet(in key, out value);
    if (commit.Timestamp != snapshot)
    {
      // A newer snapshot may still use the checkpoint for this key.
      // The write bitmap covers every change since that load, including
      // commits in progress. A possible change requires a normal MVCC read.
      if (cache.Commits.Settled is { } rows && rows.TryRead(tree, snapshot, probe, in key, out value))
        return true;
      return reader.TryGet(in key, out value);
    }
    lock (iteratorGate)
    {
      if (!IsEnded)
      {
        if (!checkedRowidSegment)
        {
          rowidSegment = RowidProbe.TryLease(tree.Maintenance.ZoneTree.Maintenance);
          checkedRowidSegment = true;
        }
        if (rowidSegment != null && probe.TryRead(rowidSegment, commit, in key, out value))
          return true;
      }
    }
    return reader.TryGet(in key, out value);
  }

  void EndReader()
  {
    try
    {
      lock (iteratorGate)
      {
        rowidSegment?.DetachIterator();
        rowidSegment = null;
      }
    }
    finally
    {
      reader.Dispose();
    }
  }

  /// <summary>Records a written key's hash for the commit.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  void Track(in StoreKey key)
  {
    if (cache == null || writtenAll)
      return;
    if (writtenCount == RowCache.MaximumTrackedWrites)
    {
      writtenAll = true;
      return;
    }
    written ??= new int[16];
    if (writtenCount == written.Length)
      Array.Resize(ref written, written.Length * 2);
    written[writtenCount++] = RowCache.WriteHash(in key);
  }

  void ReleaseFilter()
  {
    filter?.Release();
    filter = null;
  }

  void BeginCacheCommit()
  {
    var hashes = new ReadOnlySpan<int>(written, 0, writtenCount);
    cache?.BeginCommit(hashes, writtenAll);
    cache?.Commits.Begin(filter, tree, writer.SnapshotTimestamp, hashes, writtenAll);
  }

  void EndCacheCommit(bool committed)
  {
    var timestamp = committed ? writer.CommitTimestamp : 0;
    cache?.Commits.End(filter, timestamp);
    filter = null;
    cache?.EndCommit(new ReadOnlySpan<int>(written, 0, writtenCount), writtenAll, timestamp, writer.TransactionId);
  }

  /// <summary>
  /// Reads a key and protects it like a written key: a later commit of it by another
  /// transaction makes this transaction conflict, under both isolation levels.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool TryGetForUpdate(in StoreKey key, out byte[] value)
  {
    EnsureWritable();
    // A key this transaction wrote is already protected by the write.
    if (behind != null && behind.TryGetPending(in key, out value, out var found))
      return found;
    return writer.TryGetForUpdate(in key, out value);
  }

  /// <summary>
  /// Reads a key that the caller writes if it is absent: a key with a value is protected like
  /// <see cref="TryGetForUpdate"/> protects it, and an absent one by the caller's write of it.
  /// </summary>
  /// <remarks>
  /// An absent key joins no read set, which saves the bookkeeping of a key the write keeps anyway.
  /// Its absence must decide nothing but that write: a statement that does not write it ends
  /// because of another key, whose value is protected.
  /// </remarks>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool TryGetForInsert(in StoreKey key, out byte[] value)
  {
    EnsureWritable();
    if (behind != null && behind.TryGetPending(in key, out value, out var found))
      return found;
    return writer.TryGetForInsert(in key, out value);
  }

  /// <summary>Checks the last unique key. The caller adds an absent key individually or with the row.</summary>
  public bool ExistsForAdd(int storageId, in StoreKey key, out byte[] existing)
  {
    EnsureWritable();
    if (!HasWrites && !RecordUndo && cache != null && filter == null)
      filter = cache.Commits.Take(tree, writer.SnapshotTimestamp, storageId, in key);
    if (behind is { CheckedFilter: false } && !ingesting && filter == null)
    {
      Drain();
      behind.CheckedFilter = true;
      filter = InsertFilter.Create(tree, storageId);
    }
    existing = null;
    return (filter == null || filter.TestAndRecord(in key)) && TryGetForInsert(in key, out existing);
  }

  public void AddChecked(in StoreKey key, byte[] value, ulong hint = 0) =>
      PutCore(in key, value, null, trackCache: true, filtered: true, hint);

  /// <summary>
  /// The first write in an autocommit. The row and every index key are
  /// absent. The row cache stores only positive results, so there is no
  /// entry to invalidate. Any previous deletion already invalidated its
  /// older snapshots. A concurrent insert still conflicts in ZoneTree.
  /// </summary>
  public void InsertRow(ReadOnlySpan<StoreKey> keys, ReadOnlySpan<byte[]> values)
  {
    EnsureWritable();
    System.Diagnostics.Debug.Assert(!RecordUndo && !HasWrites && behind == null);
    if (filter != null)
      foreach (ref readonly var key in keys)
        filter.Record(in key);
    HasWrites = true;
    ++WriteVersion;
    writer.UpsertMany(keys, values);
    if (writer.HasConflict)
      FailWithConflict();
  }

  /// <summary>Deletes a row and its indexes in one autocommit write.</summary>
  public void DeleteRow(ReadOnlySpan<StoreKey> keys, uint uniqueIndexes)
  {
    EnsureWritable();
    System.Diagnostics.Debug.Assert(!RecordUndo && !HasWrites && behind == null);
    HasWrites = true;
    ++WriteVersion;
    // Only the row and unique indexes support cached point reads.
    Track(in keys[0]);
    while (uniqueIndexes != 0)
    {
      var index = System.Numerics.BitOperations.TrailingZeroCount(uniqueIndexes);
      Track(in keys[index + 1]);
      uniqueIndexes &= uniqueIndexes - 1;
    }
    writer.DeleteMany(keys);
    if (writer.HasConflict)
      FailWithConflict();
  }

  /// <summary>
  /// Writes keys that were absent, in one batch of the ZoneTree transaction: ascending keys
  /// write whole B+tree leaves at a time, and keep the transaction's written keys ordered.
  /// </summary>
  public void PutMany(ReadOnlySpan<StoreKey> keys, ReadOnlySpan<byte[]> values)
  {
    EnsureWritable();
    if (keys.Length == 0)
      return;
    // A background write of one of the keys would land after the batch.
    Drain();
    // The ordered batch ends the stream of individual writes. Start counting
    // again so a few catalog writes between indexes run directly, without
    // waking workers and immediately waiting for them at the next scan.
    ReleaseFilter();
    behind = null;
    directWrites = 0;
    if (RecordUndo)
    {
      undo ??= [];
      foreach (var key in keys)
        undo.Add(new UndoEntry(key, null));
    }
    HasWrites = true;
    ++WriteVersion;
    foreach (ref readonly var key in keys)
      Track(in key);
    writer.UpsertMany(keys, values);
    if (writer.HasConflict)
      FailWithConflict();
  }

  /// <summary>
  /// Writes a key. before is the value this write replaces, or null if the key was absent.
  /// Skip cache tracking for keys that cannot have a cached value, such as chunks and nonunique entries.
  /// </summary>
  public void Put(in StoreKey key, byte[] value, byte[] before, bool trackCache = true)
  {
    EnsureWritable();
    PutCore(in key, value, before, trackCache, filtered: false, 0);
  }

  void PutCore(in StoreKey key, byte[] value, byte[] before, bool trackCache, bool filtered, ulong hint)
  {
    if (RecordUndo)
      (undo ??= []).Add(new UndoEntry(key, before));
    HasWrites = true;
    ++WriteVersion;
    if (trackCache)
      Track(in key);
    if (!filtered)
      filter?.Record(in key);
    if (behind != null || (AllowWriteBehind && ++directWrites > WriteBehindThreshold && StartWriteBehind()))
      behind.Put(in key, value, hint);
    else
    {
      writer.Upsert(in key, in value);
      if (hint != 0)
        cache?.UniqueRowids.Add(hint);
    }
    if (writer.HasConflict)
      FailWithConflict();
  }

  bool StartWriteBehind()
  {
    behind = new WriteBehind(writer, cache?.UniqueRowids);
    return true;
  }

  /// <summary>
  /// Called for each inserted row: once the transaction has written Store.IngestThresholdKeys keys, its
  /// later writes go to ZoneTree's ingest segment: no WAL, no memory segment, and a merge into the disk
  /// segment at the commit that reuses the parts it does not overlap. Inserts call it because their
  /// keys are new, which the ingest needs; updates of stored rows would make the commit write the
  /// ingested records through the WAL after all.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public void RequestIngest()
  {
    if (canIngest && !ingesting && WriteVersion >= ingestThresholdKeys)
      EnableIngest();
  }

  /// <summary>The fewest keys a commit ingests.</summary>
  public int IngestMinimumKeys => canIngest ? ingestThresholdKeys : int.MaxValue;

  /// <summary>Makes the writes from now on go to ZoneTree's ingest segment, when the store allows it.</summary>
  public void EnableIngest()
  {
    if (!canIngest || ingesting || writer == null)
      return;
    // Writes handed to the workers before must land first: the switch applies to later writes only.
    Drain();
    ingesting = writer.EnableIngest();
  }

  /// <summary>Waits for the background writes; rethrows their failure.</summary>
  void Drain()
  {
    if (behind == null)
      return;
    try
    {
      behind.Drain();
    }
    catch
    {
      Failed = true;
      throw;
    }
  }

  /// <summary>Deletes a key. before is its current value; trackCache as for <see cref="Put"/>.</summary>
  public void Delete(in StoreKey key, byte[] before, bool trackCache = true)
  {
    EnsureWritable();
    if (RecordUndo)
      (undo ??= []).Add(new UndoEntry(key, before));
    HasWrites = true;
    ++WriteVersion;
    if (trackCache)
      Track(in key);
    if (behind != null)
      behind.Put(in key, null);
    else
      writer.Delete(in key);
    if (writer.HasConflict)
      FailWithConflict();
  }

  void FailWithConflict()
  {
    Failed = true;
    throw ZoneTreeSqlException.Conflict();
  }

  void EnsureWritable()
  {
    if (writer == null)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.ReadOnly, "Cannot write in a read-only transaction.");
    if (Failed)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Busy, "The transaction was aborted by a conflict. Roll it back.");
  }

  /// <summary>
  /// Writes the before-images recorded after the mark back, newest first.
  /// </summary>
  public void UndoTo(int mark)
  {
    if (undo == null || Failed)
      return;
    Drain();
    ++WriteVersion;
    for (var i = undo.Count - 1; i >= mark; --i)
    {
      var entry = undo[i];
      var key = entry.Key;
      var before = entry.Before;
      if (before == null)
        writer.Delete(in key);
      else
      {
        filter?.Record(in key);
        writer.Upsert(in key, in before);
      }
    }
    undo.RemoveRange(mark, undo.Count - mark);
    if (writer.HasConflict)
      Failed = true;
  }

  /// <summary>Forgets the undo entries after the mark: the statement completed.</summary>
  public void ReleaseUndo(int mark)
  {
    if (undo == null || undo.Count == mark)
      return;
    undo.RemoveRange(mark, undo.Count - mark);
  }

  /// <summary>A read-only transaction's idle iterators, by their options.</summary>
  List<(ITransactionIterator<StoreKey, byte[]> Iterator, int Options)> idleIterators;

  readonly Lock iteratorGate = new();

  static int IteratorOptions(bool reverse, int prefetch, bool contributeToCache) =>
      prefetch << 2 | (reverse ? 2 : 0) | (contributeToCache ? 1 : 0);

  /// <summary>
  /// An iterator for a scan: a read-only transaction reuses one a finished scan
  /// returned, which saves creating its segment iterators (docs/perf.md).
  /// </summary>
  public ITransactionIterator<StoreKey, byte[]> RentIterator(bool reverse, int prefetch, bool contributeToCache)
  {
    // Parallel scans rent from several threads.
    lock (iteratorGate)
    {
      var idle = idleIterators;
      if (idle != null && writer == null)
      {
        var options = IteratorOptions(reverse, prefetch, contributeToCache);
        for (var i = idle.Count - 1; i >= 0; --i)
        {
          if (idle[i].Options != options)
            continue;
          var iterator = idle[i].Iterator;
          idle.RemoveAt(i);
          return iterator;
        }
      }
    }
    return CreateIterator(reverse, prefetch, contributeToCache);
  }

  /// <summary>Takes back a rented iterator; ending the transaction disposes the idle ones.</summary>
  public void ReturnIterator(ITransactionIterator<StoreKey, byte[]> iterator, bool reverse, int prefetch, bool contributeToCache)
  {
    lock (iteratorGate)
    {
      if (writer == null && !IsEnded && (idleIterators ??= []).Count < 32)
      {
        idleIterators.Add((iterator, IteratorOptions(reverse, prefetch, contributeToCache)));
        return;
      }
    }
    iterator.Dispose();
  }

  public ITransactionIterator<StoreKey, byte[]> CreateIterator(bool reverse, int prefetch, bool contributeToCache)
  {
    if (!IsReadOnly)
      openedIterator = true;
    // An iterator reads the tree: the background writes must be in it.
    Drain();
    var options = new TransactionIteratorOptions
    {
      DiskSegmentPrefetchSize = prefetch,
      ContributeToTheBlockCache = contributeToCache,
    };
    return reverse ? reader.CreateReverseIterator(options) : reader.CreateIterator(options);
  }

  /// <summary>
  /// Commits. Returns false on a conflict; the transaction is then rolled back.
  /// </summary>
  public bool TryCommit(bool durable) => TryCommit(durable, deferSync: false, out _);

  /// <summary>
  /// Commits as <see cref="TryCommit(bool)"/> does. With <paramref name="deferSync"/>, a durable commit
  /// whose sync has not ended returns true at once and hands the sync back in <paramref name="sync"/>:
  /// ZoneTree decides a commit before it starts the sync ("a commit that did not end at once never
  /// reports a conflict"), so it stands, and becomes visible when the sync ends. The caller awaits the
  /// sync and then calls <see cref="EndSync"/>. Otherwise <paramref name="sync"/> is null.
  /// </summary>
  public bool TryCommit(bool durable, bool deferSync, out Task<bool> sync)
  {
    sync = null;
    if (IsEnded)
      return true;
    IsEnded = true;
    idleIterators = null;
    if (writer == null)
    {
      EndReader();
      return true;
    }
    if (behind != null)
    {
      try
      {
        behind.Drain();
      }
      catch
      {
        Failed = true;
      }
      if (writer.HasConflict)
        Failed = true;
    }
    if (Failed || !HasWrites || cache == null)
      ReleaseFilter();
    if (Failed)
    {
      writer.Rollback();
      writer.Dispose();
      return false;
    }
    // A deferred sync leaves the row cache's commit and the ZoneTree transaction open for EndSync.
    var deferred = false;
    try
    {
      if (!HasWrites)
      {
        writer.Rollback();
        return true;
      }
      BeginCacheCommit();
      var committed = false;
      try
      {
        if (!durable)
          committed = writer.TryCommit();
        else
        {
          var commit = writer.TryCommitDurableAsync();
          if (deferSync && !commit.IsCompleted)
          {
            sync = commit;
            deferred = true;
            return true;
          }
          committed = commit.GetAwaiter().GetResult();
        }
      }
      finally
      {
        if (!deferred)
          EndCacheCommit(committed);
      }
      return committed;
    }
    finally
    {
      if (!deferred)
        writer.Dispose();
    }
  }

  /// <summary>
  /// Finishes a commit whose sync <see cref="TryCommit(bool, bool, out Task{bool})"/> deferred, once the
  /// sync ended: committed is its result, false when it failed.
  /// </summary>
  public void EndSync(bool committed)
  {
    try
    {
      EndCacheCommit(committed);
    }
    finally
    {
      writer.Dispose();
    }
  }

  /// <summary>Called once a rollback ended the transaction: its session ends the queries that read in it.</summary>
  internal Action<Transaction> RolledBack;

  public void Rollback()
  {
    if (IsEnded)
      return;
    IsEnded = true;
    idleIterators = null;
    ReleaseFilter();
    if (behind != null)
    {
      // No background write may land after the rollback.
      try
      {
        behind.Drain();
      }
      catch
      {
      }
    }
    if (writer != null)
    {
      writer.Rollback();
      writer.Dispose();
    }
    else
      EndReader();
    RolledBack?.Invoke(this);
  }

  public void Dispose() => Rollback();
}
