using ZoneTree.AbstractFileStream;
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
/// </remarks>
internal sealed class Store : IDisposable
{
  readonly FileStream lockFile;

  public ITransactionalZoneTree<StoreKey, byte[]> Tree { get; }

  public IZoneTree<StoreKey, byte[]> System { get; }

  readonly IMaintainer treeMaintainer;

  readonly IMaintainer systemMaintainer;

  public bool InMemory { get; }

  /// <summary>The row cache, or null when it is off.</summary>
  public RowCache RowCache { get; }

  Store(
      ITransactionalZoneTree<StoreKey, byte[]> tree,
      IZoneTree<StoreKey, byte[]> system,
      FileStream lockFile,
      bool inMemory,
      int rowCacheSize)
  {
    Tree = tree;
    System = system;
    RowCache = rowCacheSize > 0 ? new RowCache(rowCacheSize) : null;
    this.lockFile = lockFile;
    InMemory = inMemory;
    treeMaintainer = tree.CreateMaintainer();
    systemMaintainer = system.CreateMaintainer();
    tree.Maintenance.ZoneTree.Maintenance.OnMergeOperationEnded += (_, _) => MergeBottomSegments();
  }

  /// <summary>Bottom segments at which their merge starts.</summary>
  const int BottomSegmentsToMerge = 4;

  /// <summary>
  /// Merges bottom segments, size-tiered, so reads consult few segments: from the newest,
  /// each older segment joins while it holds at most twice the records gathered so far,
  /// and the merge starts once four or more have joined. Every record is rewritten a
  /// logarithmic number of times.
  /// </summary>
  void MergeBottomSegments()
  {
    try
    {
      var maintenance = Tree.Maintenance.ZoneTree.Maintenance;
      if (maintenance.IsBottomSegmentsMerging)
        return;
      var bottoms = maintenance.BottomSegments;
      if (bottoms.Count < BottomSegmentsToMerge)
        return;
      long gathered = bottoms[0].Length;
      var to = 0;
      for (var i = 1; i < bottoms.Count && bottoms[i].Length <= 2 * gathered; ++i)
      {
        gathered += bottoms[i].Length;
        to = i;
      }
      if (to + 1 >= BottomSegmentsToMerge)
        treeMaintainer.StartBottomSegmentsMerge(0, to);
    }
    catch (ObjectDisposedException)
    {
    }
  }

  /// <summary>Moves memory segments to disk and merges every bottom segment into one: VACUUM.</summary>
  public void Compact()
  {
    Checkpoint();
    if (Tree.Maintenance.ZoneTree.Maintenance.BottomSegments.Count > 1)
    {
      treeMaintainer.StartBottomSegmentsMerge(0, int.MaxValue);
      treeMaintainer.WaitForBackgroundThreads();
    }
  }

  public static Store Open(ZoneSqlOptions options)
  {
    var inMemory = options.InMemory;
    FileStream lockFile = null;
    IFileStreamProvider provider = null;
    string root;
    if (inMemory)
    {
      provider = new InMemoryFileStreamProvider();
      root = "memory";
    }
    else
    {
      root = Path.GetFullPath(options.DataDirectory);
      Directory.CreateDirectory(root);
      try
      {
        lockFile = new FileStream(Path.Combine(root, "LOCK"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
      }
      catch (IOException e)
      {
        throw new ZoneSqlException(ZoneSqlErrorCode.CantOpen, $"The database at '{root}' is open in another process.", e);
      }
    }
    try
    {
      var walMode = inMemory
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
          .ConfigureDiskSegmentOptions(x =>
          {
            x.DefaultSparseArrayStepSize = options.SparseArrayStepSize;
            x.CompressionMethod = options.CompressDiskSegments ? CompressionMethod.Zstd : CompressionMethod.None;
            x.CompressionBlockSize = options.CompressionBlockSize;
            x.KeyCacheSize = options.KeyCacheSize;
            x.ValueCacheSize = options.ValueCacheSize;
            options.TuneDiskSegments?.Invoke(x);
          });
      if (options.DiskSegmentMaxItemCount > 0)
        factory.SetDiskSegmentMaxItemCount(options.DiskSegmentMaxItemCount);
      if (options.Logger != null)
        factory.SetLogger(options.Logger);
      var tree = options.ReadOnly ? factory.OpenTransactional() : factory.OpenOrCreateTransactional();
      if (options.AutoSyncInterval > TimeSpan.Zero)
        tree.AutoSyncInterval = options.AutoSyncInterval;

      var systemFactory = new ZoneTreeFactory<StoreKey, byte[]>(provider)
          .SetDataDirectory(Path.Combine(root, "system"))
          .SetComparer(StoreKeyComparer.Instance)
          .SetKeySerializer(new StoreKeySerializer())
          .SetValueSerializer(new BytesSerializer())
          .SetKeyHasher(new StoreKeyHasher())
          .SetMutableSegmentMaxItemCount(100_000)
          .ConfigureWriteAheadLogOptions(x =>
          {
            x.Mode = inMemory ? WriteAheadLogMode.None : WriteAheadLogMode.Private;
            x.CompressionMethod = CompressionMethod.None;
          });
      var system = systemFactory.OpenOrCreate();
      return new Store(tree, system, lockFile, inMemory, options.RowCacheSize);
    }
    catch
    {
      lockFile?.Dispose();
      throw;
    }
  }

  public void Dispose()
  {
    treeMaintainer.Dispose();
    systemMaintainer.Dispose();
    Tree.Dispose();
    System.Dispose();
    lockFile?.Dispose();
  }

  /// <summary>Moves memory segments to disk and waits for the merges (tests, VACUUM).</summary>
  public void Checkpoint()
  {
    treeMaintainer.EvictToDisk();
    treeMaintainer.WaitForBackgroundThreads();
    // A merge that ended may have started a bottom merge.
    treeMaintainer.WaitForBackgroundThreads();
    systemMaintainer.EvictToDisk();
    systemMaintainer.WaitForBackgroundThreads();
  }
}
