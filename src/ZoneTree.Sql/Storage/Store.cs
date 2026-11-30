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

  /// <summary>Large inserts ingest their writes into the disk segment (ZoneSqlOptions.IngestLargeTransactions).</summary>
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
      bool inMemory,
      int rowCacheSize)
  {
    Tree = tree;
    System = system;
    RowCache = rowCacheSize > 0 ? new RowCache(rowCacheSize) : null;
    this.lockFile = lockFile;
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
    treeMaintainer.MergeAllBottomSegments();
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
      return new Store(tree, system, lockFile, inMemory, options.RowCacheSize)
      {
        IngestLargeTransactions = options.IngestLargeTransactions && !inMemory && !options.ReadOnly,
        IngestThresholdKeys = (int)Math.Min(int.MaxValue, 16L * options.MutableSegmentMaxItemCount),
      };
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
    // Waits for the bottom segments merges that the merges start too.
    treeMaintainer.WaitForBackgroundThreads();
    systemMaintainer.EvictToDisk();
    systemMaintainer.WaitForBackgroundThreads();
  }
}
