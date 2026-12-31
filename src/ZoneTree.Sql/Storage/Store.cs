using ZoneTree.AbstractFileStream;
using ZoneTree.AbstractFileStream.SingleFile;
using ZoneTree.Options;
using ZoneTree.Serializers;
using ZoneTree.Transactional;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// The two ZoneTree trees of a database and their maintainers.
/// </summary>
/// <remarks>
/// The transactional tree holds the catalog, rows and index entries, so one commit
/// covers every table and index. The system tree holds values that change in nearly
/// every transaction (rowid reservations, statistics): inside the transactional tree
/// they would be conflict hot spots, and they are monotonic or recomputable, so they
/// need no atomicity with user transactions.
/// <para>
/// A database is a directory with the trees' directories <c>data/</c> and <c>system/</c> and a <c>LOCK</c> file
/// held open with <see cref="FileShare.None"/>, or one ZoneTree single-file container that holds both trees under
/// the same names and is itself held with an exclusive lock.
/// </para>
/// </remarks>
internal sealed class Store : IDisposable
{
  readonly FileStream lockFile;

  // The single-file container both trees live in, or null.
  readonly SingleFileStreamProvider container;

  public ITransactionalZoneTree<StoreKey, byte[]> Tree { get; }

  public IZoneTree<StoreKey, byte[]> System { get; }

  readonly IMaintainer treeMaintainer;

  readonly IMaintainer systemMaintainer;

  public bool InMemory { get; }

  /// <summary>Opened with ZoneTreeSqlOptions.ReadOnly: no transaction may write, and ZoneTree refuses writes too.</summary>
  public bool ReadOnly { get; init; }

  /// <summary>Whether a path holds a database: a single-file container, or a directory with its data tree.</summary>
  public static bool Exists(string path) => File.Exists(path) || Directory.Exists(Path.Combine(path, "data"));

  /// <summary>Whether the database is one single-file container.</summary>
  public bool SingleFile => container != null;

  /// <summary>The row cache, or null when it is off.</summary>
  public RowCache RowCache { get; }

  /// <summary>Large inserts ingest their writes into the disk segment (ZoneTreeSqlOptions.IngestLargeTransactions).</summary>
  public bool IngestLargeTransactions { get; init; }

  /// <summary>The fewest keys a commit ingests; ZoneTree writes fewer through the WAL after all.</summary>
  public int IngestMinimumKeys => (Tree as ZoneTree.Transactional.Mvcc.MvccZoneTree<StoreKey, byte[]>)?.MinimumIngestRecordCount ?? int.MaxValue;

  /// <summary>
  /// The keys a transaction writes the usual way before its later writes ingest: 16 memory
  /// segments' worth. Ingest pays at commit for a merge into the disk segment that a load through
  /// the WAL pays in the background, and the rows written before it starts land in every index's
  /// key range. Measured on an idle machine: a 1M-row load with three indexes (4M keys) was slower
  /// with ingest, load and settling together; TPC-H's SF 10 load (tables of 60M rows) took 194 s
  /// with it instead of 275 s. A transaction switches only once it has written this many keys, so
  /// one that ends smaller never pays for a switch.
  /// </summary>
  public int IngestThresholdKeys { get; init; } = int.MaxValue;

  Store(
      ITransactionalZoneTree<StoreKey, byte[]> tree,
      IZoneTree<StoreKey, byte[]> system,
      FileStream lockFile,
      SingleFileStreamProvider container,
      bool inMemory,
      int rowCacheSize)
  {
    Tree = tree;
    System = system;
    RowCache = rowCacheSize > 0 ? new RowCache(rowCacheSize) : null;
    this.lockFile = lockFile;
    this.container = container;
    InMemory = inMemory;
    // ZoneTree's maintainer merges the bottom segments size-tiered (its default), so reads
    // consult few segments.
    treeMaintainer = tree.CreateMaintainer();
    systemMaintainer = system.CreateMaintainer();
  }

  /// <summary>Moves memory segments to disk and merges every bottom segment into one: VACUUM.</summary>
  public void Compact()
  {
    Checkpoint();
    MergeAllBottomSegments();
  }

  /// <summary>
  /// The error for a database file or LOCK file that did not open: Busy when another process, or another open in
  /// this one, holds its lock, which is worth another try, and CantOpen for anything else.
  /// </summary>
  static ZoneTreeSqlException OpenFailure(string path, IOException e) => IsHeld(e)
      ? new(ZoneTreeSqlErrorCode.Busy, $"database is locked: '{path}' is already open, most likely in another process", e)
      : new(ZoneTreeSqlErrorCode.CantOpen, $"unable to open database '{path}': {e.Message}", e);

  // Windows reports a sharing or lock violation. Elsewhere .NET takes the lock with
  // flock and reports its error number, EWOULDBLOCK, whose value depends on the system.
  static bool IsHeld(IOException e) => OperatingSystem.IsWindows()
      ? e.HResult is unchecked((int)0x8007_0020) or unchecked((int)0x8007_0021)
      : e.HResult == (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? 11 : 35);

  public static Store Open(ZoneTreeSqlOptions options)
  {
    var inMemory = options.InMemory;
    FileStream lockFile = null;
    SingleFileStreamProvider container = null;
    IFileStreamProvider provider = null;
    string root;
    if (inMemory)
    {
      provider = new InMemoryFileStreamProvider();
      root = "memory";
    }
    else if (options.SingleFile || File.Exists(options.DataDirectory))
    {
      var path = Path.GetFullPath(options.DataDirectory);
      if (Directory.Exists(path))
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.CantOpen, $"unable to open database file '{path}': it is a directory.");
      // A read-only open creates nothing, and opens the container read-only: it writes nothing to it, not even
      // the recovery of a crashed session, and shares it with other read-only opens but not with a writer. The
      // trees open on a copy-on-write view of it, because loading a tree that a crash left behind writes (the
      // operation index, the logs): those writes stay in memory, as the directory layout's would reach its files.
      if (options.ReadOnly && !File.Exists(path))
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.CantOpen, $"There is no database at '{path}' to open read-only.");
      try
      {
        // The container's lock takes the place of the LOCK file.
        container = options.ReadOnly
            ? SingleFileStreamProvider.OpenReadOnly(path, options.SingleFileOptions)
            : SingleFileStreamProvider.Open(path, options.SingleFileOptions);
      }
      catch (IOException e)
      {
        throw OpenFailure(path, e);
      }
      provider = options.ReadOnly ? new CopyOnWriteFileStreamProvider(container) : container;
      // The trees' directories are names inside the container.
      root = "";
    }
    else
    {
      root = Path.GetFullPath(options.DataDirectory);
      // A read-only open creates nothing: no directory, lock file or tree.
      if (options.ReadOnly && !Exists(root))
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.CantOpen, $"There is no database at '{root}' to open read-only.");
      Directory.CreateDirectory(root);
      try
      {
        lockFile = new FileStream(Path.Combine(root, "LOCK"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
      }
      catch (IOException e)
      {
        throw OpenFailure(root, e);
      }
    }
    ITransactionalZoneTree<StoreKey, byte[]> tree = null;
    try
    {
      var factory = DataTreeFactory(provider, root, options);
      // An in-memory database opened read-only is a new, empty one.
      tree = options.ReadOnly && !inMemory ? factory.OpenTransactional() : factory.OpenOrCreateTransactional();
      if (options.AutoSyncInterval > TimeSpan.Zero)
        tree.AutoSyncInterval = options.AutoSyncInterval;

      var systemFactory = SystemTreeFactory(provider, root, options);
      var system = options.ReadOnly && !inMemory ? systemFactory.Open() : systemFactory.OpenOrCreate();
      if (options.ReadOnly)
      {
        // ZoneTree refuses writing transactions and writes too: a guard below the SQL layer's.
        tree.IsReadOnly = true;
        system.IsReadOnly = true;
      }
      var store = new Store(tree, system, lockFile, container, inMemory, options.RowCacheSize)
      {
        ReadOnly = options.ReadOnly,
        IngestLargeTransactions = options.IngestLargeTransactions && !inMemory && !options.ReadOnly,
        IngestThresholdKeys = (int)Math.Min(int.MaxValue, 16L * options.MutableSegmentMaxItemCount),
      };
      // Periodic compaction moves records in memory to disk: a writable database on disk has some.
      store.Configure(options.MaintainerOptions, periodicCompaction: !options.ReadOnly && !inMemory);
      return store;
    }
    catch (ZoneTree.Exceptions.DatabaseNotFoundException e)
    {
      var location = container?.ContainerPath ?? root;
      tree?.Dispose();
      lockFile?.Dispose();
      container?.Dispose();
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.CantOpen, $"There is no database at '{location}' to open read-only.", e);
    }
    catch
    {
      tree?.Dispose();
      lockFile?.Dispose();
      container?.Dispose();
      throw;
    }
  }

  /// <summary>
  /// The factory of the transactional tree of the database at <paramref name="root"/> on <paramref name="provider"/>:
  /// opening uses it, and a backup restores its copy with it (<see cref="OnlineBackup"/>).
  /// </summary>
  internal static ZoneTreeFactory<StoreKey, byte[]> DataTreeFactory(IFileStreamProvider provider, string root, ZoneTreeSqlOptions options)
  {
    var walMode = options.InMemory
        ? WriteAheadLogMode.None
        : options.Synchronous == SynchronousMode.Off ? WriteAheadLogMode.AsyncShared : WriteAheadLogMode.Shared;
    var factory = new ZoneTreeFactory<StoreKey, byte[]>(provider)
        .SetDataDirectory(Path.Combine(root, "data"))
        .SetComparer(StoreKeyComparer.Instance)
        .SetKeyPrefixProvider(StoreKeyPrefixProvider.Instance)
        .SetKeySerializer(new StoreKeySerializer())
        .SetValueSerializer(new BytesSerializer())
        .SetKeyHasher(new StoreKeyHasher())
        .SetMutableSegmentMaxItemCount(options.MutableSegmentMaxItemCount)
        .ConfigureWriteAheadLogOptions(x =>
        {
          x.Mode = walMode;
          x.CompressionMethod = CompressionMethod.None;
        })
        .SetDiskSegmentMaxItemCount(options.DiskSegmentMaxItemCount);
    // A copy: changes to the caller's options after the open do not reach the tree.
    factory.Options.DiskSegmentOptions = ZoneTreeSqlOptions.CopyOf(options.DiskSegmentOptions);
    factory.Options.AllowUnsafeOptionValues = options.AllowUnsafeOptionValues;
    if (options.Logger != null)
      factory.SetLogger(options.Logger);
    return factory;
  }

  /// <summary>The factory of the system tree of the database at <paramref name="root"/> on <paramref name="provider"/>.</summary>
  internal static ZoneTreeFactory<StoreKey, byte[]> SystemTreeFactory(IFileStreamProvider provider, string root, ZoneTreeSqlOptions options) =>
      new ZoneTreeFactory<StoreKey, byte[]>(provider)
          .SetDataDirectory(Path.Combine(root, "system"))
          .SetComparer(StoreKeyComparer.Instance)
          .SetKeySerializer(new StoreKeySerializer())
          .SetValueSerializer(new BytesSerializer())
          .SetKeyHasher(new StoreKeyHasher())
          .SetMutableSegmentMaxItemCount(100_000)
          .ConfigureWriteAheadLogOptions(x =>
          {
            x.Mode = options.InMemory ? WriteAheadLogMode.None : WriteAheadLogMode.Private;
            x.CompressionMethod = CompressionMethod.None;
          });

  public void Dispose()
  {
    RowCache?.Commits.Clear();
    treeMaintainer.Dispose();
    systemMaintainer.Dispose();
    Tree.Dispose();
    System.Dispose();
    lockFile?.Dispose();
    // Closing the container syncs what the trees left unsynced and records a clean close.
    container?.Dispose();
  }

  /// <summary>True while either tree merges segments in the background: closing waits for the running merges.</summary>
  public bool IsMerging
  {
    get
    {
      var tree = Tree.Maintenance.ZoneTree.Maintenance;
      var system = System.Maintenance;
      return tree.IsMerging || tree.IsBottomSegmentsMerging || system.IsMerging || system.IsBottomSegmentsMerging;
    }
  }

  /// <summary>Asks the running merges of both trees to stop at their next check; later merges run as usual.</summary>
  public void CancelMerges()
  {
    treeMaintainer.TryCancelBackgroundThreads();
    systemMaintainer.TryCancelBackgroundThreads();
  }

  /// <summary>Starts both trees' merges of their read-only segments, and returns without waiting for them.</summary>
  public void StartMerge()
  {
    treeMaintainer.StartMerge();
    systemMaintainer.StartMerge();
  }

  /// <summary>Starts merging the data tree's bottom segments from one index to another, newest first.</summary>
  public void StartBottomSegmentsMerge(int fromIndex, int toIndex) => treeMaintainer.StartBottomSegmentsMerge(fromIndex, toIndex);

  /// <summary>Merges the data tree's bottom segments into one, and waits for it.</summary>
  public void MergeAllBottomSegments() => treeMaintainer.MergeAllBottomSegments();

  /// <summary>Waits until neither tree merges, the merges that the running ones start included.</summary>
  public void WaitForMerges()
  {
    treeMaintainer.WaitForBackgroundThreads();
    systemMaintainer.WaitForBackgroundThreads();
  }

  /// <summary>Completes when neither tree merges, as <see cref="WaitForMerges"/> waits.</summary>
  public Task WaitForMergesAsync() =>
      Task.WhenAll(treeMaintainer.WaitForBackgroundThreadsAsync(), systemMaintainer.WaitForBackgroundThreadsAsync());

  /// <summary>
  /// Applies ZoneTree's maintainer settings to both trees' maintainers. The timers read their intervals when they
  /// start, so the cache cleanup, which a maintainer starts at once, starts again when its interval changes here.
  /// </summary>
  void Configure(ZoneTreeSqlMaintainerOptions options, bool periodicCompaction)
  {
    foreach (var maintainer in new[] { treeMaintainer, systemMaintainer })
    {
      maintainer.MergeThreshold = options.MergeThreshold;
      maintainer.MaximumReadOnlySegmentCount = options.MaximumReadOnlySegmentCount;
      maintainer.MinimumBottomSegmentsToMerge = options.MinimumBottomSegmentsToMerge;
      maintainer.BottomSegmentsSizeRatio = options.BottomSegmentsSizeRatio;
      maintainer.BlockCacheLifetime = options.BlockCacheLifetime;
      if (maintainer.InactiveBlockCacheCleanupInterval != options.InactiveBlockCacheCleanupInterval)
      {
        maintainer.InactiveBlockCacheCleanupInterval = options.InactiveBlockCacheCleanupInterval;
        maintainer.EnableInactiveCacheCleanup = false;
      }
      maintainer.EnableInactiveCacheCleanup = options.EnableInactiveCacheCleanup;
      maintainer.PeriodicCompactionInterval = options.PeriodicCompactionInterval;
      maintainer.EnablePeriodicCompaction = periodicCompaction && options.EnablePeriodicCompaction;
    }
  }

  /// <summary>Tests: the data tree's maintainer.</summary>
  internal IMaintainer DataMaintainer => treeMaintainer;

  /// <summary>Tests: the system tree's maintainer.</summary>
  internal IMaintainer SystemMaintainer => systemMaintainer;

  /// <summary>Records both trees hold in memory segments, which a checkpoint moves to disk.</summary>
  public long InMemoryRecordCount => Tree.Maintenance.ZoneTree.Maintenance.InMemoryRecordCount + System.Maintenance.InMemoryRecordCount;

  /// <summary>Starts moving both trees' memory segments to disk, and returns without waiting for the merges.</summary>
  public void StartCheckpoint()
  {
    treeMaintainer.EvictToDisk();
    systemMaintainer.EvictToDisk();
  }

  /// <summary>Moves memory segments to disk and waits for the merges (tests, VACUUM).</summary>
  public void Checkpoint()
  {
    Settle(treeMaintainer, Tree.Maintenance.ZoneTree.Maintenance);
    Settle(systemMaintainer, System.Maintenance);
    RowCache?.Commits.Checkpoint(Tree, RowCache.LastBulkCommit);
  }

  /// <summary>
  /// Moves a tree's memory segments to disk and waits for its merges, the bottom segments' merges they start
  /// included; again while read-only segments are left. A merge that was running when this began, or that
  /// CancelMerges stopped, refuses the merge asked for here and can end without merging them, and nothing
  /// starts another. A tree whose merges keep failing is left after a bounded number of rounds.
  /// </summary>
  static void Settle<TKey, TValue>(IMaintainer maintainer, IZoneTreeMaintenance<TKey, TValue> maintenance)
  {
    for (var round = 0; round < 100; ++round)
    {
      maintainer.EvictToDisk();
      maintainer.WaitForBackgroundThreads();
      if (maintenance.ReadOnlySegments.Count == 0)
        return;
    }
  }
}
