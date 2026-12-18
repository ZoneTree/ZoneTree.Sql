using ZoneTree.Logging;

namespace ZoneTree.Sql;

/// <summary>
/// How commits wait for the disk. See docs/design.md §5.5.
/// </summary>
public enum SynchronousMode : byte
{
  /// <summary>The WAL is written by a background writer. A process crash can lose the latest commits.</summary>
  Off,
  /// <summary>Every returned commit survives a process crash. A power loss keeps a prefix of commits.</summary>
  Normal,
  /// <summary>Every returned commit survives a power loss. Concurrent commits share disk syncs.</summary>
  Full,
}

/// <summary>
/// How writing transactions run concurrently.
/// </summary>
public enum WriteConcurrency : byte
{
  /// <summary>Writers run in parallel; a conflict is reported as a retryable error.</summary>
  Optimistic,
  /// <summary>One writer at a time, as in SQLite: immediate transactions never conflict.</summary>
  Serialized,
}

/// <summary>
/// The options of a database.
/// </summary>
public sealed class ZoneTreeSqlOptions
{
  /// <summary>
  /// Where the database lives: a directory, or with <see cref="SingleFile"/> one file. Ignored for an in-memory
  /// database.
  /// </summary>
  public string DataDirectory { get; set; }

  /// <summary>
  /// Keeps the whole database in the one file at <see cref="DataDirectory"/>, a ZoneTree single-file container, instead
  /// of a directory of files. An existing database file opens as one even without this option. The file holds
  /// an exclusive lock while the database is open, so another process cannot open it.
  /// </summary>
  public bool SingleFile { get; set; }

  /// <summary>The options of the single-file container: extent and journal sizes and sync tuning.</summary>
  public ZoneTree.AbstractFileStream.SingleFile.SingleFileOptions SingleFileOptions { get; set; }

  /// <summary>Keeps the database in memory only.</summary>
  public bool InMemory { get; set; }

  /// <summary>
  /// Opens an existing database without changing it: statements that write (DML, DDL,
  /// TEMP tables included, ANALYZE, VACUUM) fail with <see cref="ZoneTreeSqlErrorCode.ReadOnly"/>,
  /// a missing database is not created, and dropped tables are not purged. Queries and
  /// VACUUM INTO run. For one read-only session of a writable database, see
  /// <see cref="ZoneTreeSqlSession.ReadOnly"/>.
  /// </summary>
  public bool ReadOnly { get; set; }

  /// <summary>
  /// How commits wait for the disk, <see cref="SynchronousMode.Normal"/> by default. Each session
  /// starts with it (<see cref="ZoneTreeSqlSession.Synchronous"/>); Off takes effect only here,
  /// when the database opens.
  /// </summary>
  public SynchronousMode Synchronous { get; set; } = SynchronousMode.Normal;

  /// <summary>How writing transactions run concurrently, <see cref="WriteConcurrency.Optimistic"/> by default.</summary>
  public WriteConcurrency WriteConcurrency { get; set; } = WriteConcurrency.Optimistic;

  /// <summary>
  /// How long a statement retries conflicts or waits for locks before it fails. Sessions start with it, brought
  /// within zero to <see cref="int.MaxValue"/> milliseconds (<see cref="ZoneTreeSqlSession.BusyTimeout"/>).
  /// </summary>
  public TimeSpan BusyTimeout { get; set; } = TimeSpan.FromSeconds(5);

  /// <summary>Records in the active memory segment before it moves toward disk.</summary>
  public int MutableSegmentMaxItemCount { get; set; } = 1_000_000;

  /// <summary>Periodic WAL syncs, bounding what a power loss can take under Normal. Zero disables them.</summary>
  public TimeSpan AutoSyncInterval { get; set; }

  /// <summary>
  /// How often the records in memory move to disk (a checkpoint, as <see cref="ZoneTreeSqlDatabase.Checkpoint"/> does,
  /// without waiting for it): the active memory segment moves toward disk at
  /// <see cref="MutableSegmentMaxItemCount"/> records, so a database that writes fewer would otherwise keep them in
  /// memory, and in the WAL that an open replays, until it closes. 60 minutes by default; zero turns it off, up to
  /// <see cref="int.MaxValue"/> milliseconds. It runs in the background, and only for a writable database on disk:
  /// a read-only one holds nothing in memory, and an in-memory one has no disk to move to. PRAGMA wal_checkpoint
  /// runs one at once.
  /// </summary>
  public TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromMinutes(60);

  /// <summary>Enforce foreign keys.</summary>
  public bool ForeignKeys { get; set; } = true;

  /// <summary>Receives ZoneTree's log messages. Null keeps ZoneTree's default logger.</summary>
  public IZoneTreeLogger Logger { get; set; }

  /// <summary>
  /// Reserved; it has no effect. Plans are cached per statement and per session, which keeps up to 256 statements
  /// (docs/design.md §8.6): no cache is shared by the database's sessions.
  /// </summary>
  public int PlanCacheCapacity { get; set; } = 4096;

  /// <summary>
  /// The most memory, in bytes, the batches of a statement's plan may take and stay with the statement between
  /// executions. A statement keeps its plan, so it runs again without planning and reuses the plan's batches; a
  /// plan estimated past this limit (a batch of 2,048 values for each column of each operator), as a join of
  /// dozens of tables is, goes when an execution ends, and the next execution plans again. The session's caches
  /// and a server keep many statements, so the limit bounds what each holds. 16 MiB by default, which no plan of
  /// a few joins comes near; zero keeps every plan.
  /// </summary>
  public long PlanBufferLimit { get; set; } = 16L << 20;

  /// <summary>Every n-th disk record is kept in memory to narrow searches. Smaller is faster and uses more memory: 64 reads points 20% faster than ZoneTree's default 1024 (docs/perf.md).</summary>
  public int SparseArrayStepSize { get; set; } = 64;

  /// <summary>
  /// Large inserts, such as bulk loads and CREATE INDEX, skip the WAL and memory segments: ZoneTree
  /// merges their rows into the disk segment at the commit, reusing the parts they do not overlap, so
  /// they need no merge afterward and add no segment.
  /// </summary>
  public bool IngestLargeTransactions { get; set; } = true;

  /// <summary>Compresses disk segments with Zstd. Off reads faster and uses more disk.</summary>
  public bool CompressDiskSegments { get; set; } = true;

  /// <summary>The size of a compressed disk block, 1 MiB to 64 MiB.</summary>
  public int CompressionBlockSize { get; set; } = 4 * 1024 * 1024;

  /// <summary>Circular key and value cache slots per disk segment part.</summary>
  public int KeyCacheSize { get; set; } = 1024;

  /// <summary>Circular value cache slots per disk segment part.</summary>
  public int ValueCacheSize { get; set; } = 1024;

  /// <summary>
  /// Rows and index entries that read-only statements fetch by key, kept for the next
  /// read: a hit costs a few nanoseconds where a point read of the tree costs about
  /// 500 ns. Unique text lookups also keep compact rowid hints, growing on demand
  /// to 8 MiB at the default size. Repeated inserts can retain one 2 MiB
  /// uniqueness filter. A checkpoint after a load can retain a 128 KiB
  /// bitmap of changed keys. Repeated short range scans can retain up to
  /// 512 batches of about 8 KiB each at the default size, shared by readers
  /// at the same snapshot. 0 disables these caches.
  /// </summary>
  public int RowCacheSize { get; set; } = 65_536;

  /// <summary>
  /// Bytes a table scan reads through ZoneTree's block cache, which keeps decompressed
  /// blocks until they are idle for a minute. A repeated scan of a cached table costs a
  /// quarter of one that decompresses every block again (docs/perf.md). The default has
  /// no limit: every scan caches what it reads. Past a set budget a scan reads without
  /// caching, which caps what one scan of a huge table adds. 0 never caches scanned blocks.
  /// </summary>
  public long ScanCacheBudget { get; set; } = long.MaxValue;

  /// <summary>
  /// Threads a read-only query may scan with. Selective filters, aggregates and sorts can
  /// split a scan into key ranges read in parallel. 1 turns parallel scans off. It is read as
  /// a degree from 1 to 1,024, the bound a session's degree is set within: a value below
  /// reads as 1, and one above as 1,024.
  /// </summary>
  public int MaxDegreeOfParallelism { get; set; } = Math.Min(Environment.ProcessorCount, 16);

  /// <summary>
  /// The largest degree of parallelism: more threads than any machine has processors, as
  /// PostgreSQL bounds its parallel workers.
  /// </summary>
  internal const int DegreeOfParallelismLimit = 1024;

  /// <summary><see cref="MaxDegreeOfParallelism"/> as it is read: from 1 to <see cref="DegreeOfParallelismLimit"/>.</summary>
  internal int DegreeOfParallelism => Math.Clamp(MaxDegreeOfParallelism, 1, DegreeOfParallelismLimit);

  long? parallelScanThreshold;

  /// <summary>
  /// Stored records a scan must span before it runs in parallel. The default is 100_000,
  /// or 8_192 for selective filters returning plain columns. Setting this overrides both.
  /// </summary>
  public long ParallelScanThreshold
  {
    get => parallelScanThreshold ?? 100_000;
    set => parallelScanThreshold = value;
  }

  internal long FilteredScanThreshold => parallelScanThreshold ?? 8_192;

  /// <summary>
  /// The longest TEXT or BLOB value, in bytes, that a row holds inline. A longer value is stored
  /// out of row, in 64 KiB chunks next to the table, so scans and point reads of other columns,
  /// the row cache and updates of other columns do not carry it (docs/design.md §3.1). The default,
  /// 4096, is about where SQLite moves a value to overflow pages with its default 4 KB page.
  /// <see cref="int.MaxValue"/> keeps every value in its row. Each stored value records where it
  /// is, so a database opens with any threshold: it applies to the values written from then on.
  /// </summary>
  public int OutOfRowThreshold { get; set; } = 4096;

  /// <summary>
  /// The memory one statement execution may use for the rows it holds, in bytes, shared by its
  /// operators and parallel workers; each session starts with it (<see cref="ZoneTreeSqlSession.QueryMemoryLimit"/>,
  /// PRAGMA query_memory_limit). Past it, sorts, hash aggregates, hash joins, DISTINCT and set
  /// operations spill to files in <see cref="TempDirectory"/>, with the same results, and
  /// anything else that holds rows fails the statement with <see cref="ZoneTreeSqlErrorCode.NoMem"/>.
  /// 0, the default, sets no limit: nothing is counted, and memory is not a limit to plan for.
  /// </summary>
  public long QueryMemoryLimit { get; set; }

  /// <summary>
  /// Where statements spill to disk under <see cref="QueryMemoryLimit"/>. By default, the
  /// <c>temp</c> directory inside a directory database, on the same disk, created on the first
  /// spill and emptied when the database opens; for a single-file, in-memory or read-only
  /// database, the system's temporary directory. Spill files are deleted when their
  /// statement ends.
  /// </summary>
  public string TempDirectory { get; set; }

  /// <summary>For tests: splits every eligible scan into this many partitions by sampling its keys.</summary>
  internal int ForceParallelPartitions { get; set; }

  /// <summary>
  /// For tests: the memory limit, in bytes, that operators able to spill see in every statement,
  /// so even tiny inputs spill to disk; operators that cannot spill are held to
  /// <see cref="QueryMemoryLimit"/> alone. 0 turns it off.
  /// </summary>
  internal long ForceQueryMemoryLimit { get; set; }

  /// <summary>For measurements: adjusts the data tree's disk segment options last.</summary>
  internal Action<ZoneTree.Options.DiskSegmentOptions> TuneDiskSegments { get; set; }

  /// <summary>Tests: false leaves dropped tables' keys for a later open to purge.</summary>
  internal bool PurgeDroppedStorage { get; set; } = true;

  /// <summary>Tests: ZoneTree's disk segment limit, past which segments join the bottom layer; 0 keeps its default.</summary>
  internal int DiskSegmentMaxItemCount { get; set; }

  /// <summary>Tests: lets the data tree take ZoneTree option values below its safe minimums, as small segments.</summary>
  internal bool AllowUnsafeOptionValues { get; set; }

  /// <summary>A copy of these options, for a database made from this one (a backup's copy).</summary>
  internal ZoneTreeSqlOptions Clone() => (ZoneTreeSqlOptions)MemberwiseClone();
}
