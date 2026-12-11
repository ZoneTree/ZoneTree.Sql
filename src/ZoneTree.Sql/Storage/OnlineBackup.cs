using ZoneTree.AbstractFileStream;
using ZoneTree.AbstractFileStream.SingleFile;
using ZoneTree.Backup;
using ZoneTree.Segments.Disk;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// Online backup (docs/design.md §1.1): a copy of a database at one commit, made from ZoneTree's live backups of
/// its two trees while sessions go on reading and writing. No row is rewritten: disk segments are copied as
/// files, and only the records of the memory segments are written out.
/// </summary>
/// <remarks>
/// A live backup is a generation in a backup store, not a tree. The generations go to a work directory next to
/// the destination; ZoneTree's restore turns them into the copy's trees, and the finished copy moves to the
/// destination in one rename, so the destination holds a whole database or nothing.
/// </remarks>
internal static class OnlineBackup
{
  /// <summary>
  /// Backs the database up. A cancelled token fails it with <see cref="ZoneTreeSqlErrorCode.Interrupt"/>, as it
  /// fails the async methods of statements, wherever the copying stopped.
  /// </summary>
  public static async Task RunAsync(ZoneTreeSqlDatabase database, string destination, bool? singleFile, CancellationToken cancellationToken)
  {
    try
    {
      await CopyAsync(database, destination, singleFile, cancellationToken).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw ZoneTreeSqlException.Interrupted();
    }
  }

  static async Task CopyAsync(ZoneTreeSqlDatabase database, string destination, bool? singleFile, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var single = singleFile ?? database.Store.SingleFile;
    var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
    if (File.Exists(path) || Directory.Exists(path) && (single || Directory.EnumerateFileSystemEntries(path).Any()))
      throw ZoneTreeSqlException.Error($"backup destination already exists: {destination}");
    var parent = Path.GetDirectoryName(path) ?? throw ZoneTreeSqlException.Error($"backup destination is a root: {destination}");
    // On the destination's file system, so the copy moves into place with a rename.
    var work = $"{path}.{Guid.NewGuid():N}.tmp";
    var copy = Path.Combine(work, "copy");
    try
    {
      await CaptureAsync(database, Path.Combine(work, "data"), Path.Combine(work, "system"), cancellationToken).ConfigureAwait(false);
      cancellationToken.ThrowIfCancellationRequested();
      await RestoreAsync(database.Options, copy, single, Path.Combine(work, "data"), Path.Combine(work, "system"), cancellationToken)
          .ConfigureAwait(false);
      cancellationToken.ThrowIfCancellationRequested();
      if (single)
      {
        File.Move(copy, path);
      }
      else
      {
        // An empty directory may be the destination, as for VACUUM INTO.
        if (Directory.Exists(path))
          Directory.Delete(path);
        Directory.Move(copy, path);
      }
      new LocalFileStreamProvider().SyncDirectory(parent);
    }
    finally
    {
      try
      {
        if (Directory.Exists(work))
          Directory.Delete(work, recursive: true);
      }
      catch (IOException)
      {
      }
      catch (UnauthorizedAccessException)
      {
      }
    }
  }

  /// <summary>
  /// Writes a generation of each tree: the transactional tree at a commit, then the system tree.
  /// </summary>
  /// <remarks>
  /// The system tree is not transactional (§2.1). Its rowid high-water marks only grow, and each must be at least
  /// every id its table handed out by the copied commit, so it is captured after the transactional tree. Only a
  /// purge deletes a mark, after a DROP or TRUNCATE commits, and statistics belong to a table's storage id, so
  /// no DDL may commit between the two captures: the schema lock, held shared, keeps DDL commits out while DML
  /// commits go on. ZoneTree captures a generation when <c>CreateGenerationAsync</c> is called, and then calls its
  /// store, before the call returns (OnlineBackupTests pins this); the store goes on asynchronously from that
  /// first call (<see cref="GenerationStore"/>), so the lock covers both captures and none of the copying. A
  /// writable system tree moves its memory segment forward to capture it, so writes after the capture stay out.
  /// </remarks>
  static async Task CaptureAsync(ZoneTreeSqlDatabase database, string data, string system, CancellationToken cancellationToken)
  {
    var store = database.Store;
    using var dataBackup = store.Tree.CreateLiveBackup(new LiveBackupOptions
    {
      Store = new GenerationStore(data),
      BackupAfterMerge = false,
    });
    using var systemBackup = store.System.CreateLiveBackup(new LiveBackupOptions
    {
      Store = new GenerationStore(system),
      BackupAfterMerge = false,
      InMemoryMode = store.ReadOnly ? LiveBackupInMemoryMode.Live : LiveBackupInMemoryMode.Snapshot,
    });
    Task copyData, copySystem;
    database.SchemaLock.EnterReadLock();
    try
    {
      copyData = dataBackup.CreateGenerationAsync(cancellationToken);
      copySystem = systemBackup.CreateGenerationAsync(cancellationToken);
    }
    finally
    {
      database.SchemaLock.ExitReadLock();
    }
    await Task.WhenAll(copyData, copySystem).ConfigureAwait(false);
  }

  /// <summary>
  /// Restores the generations into the copy's trees, configured as the source's, in a directory or a new
  /// single-file container. ZoneTree's restore takes no cancellation token, so cancellation is checked between
  /// the trees.
  /// </summary>
  static async Task RestoreAsync(ZoneTreeSqlOptions source, string copy, bool singleFile, string data, string system,
      CancellationToken cancellationToken)
  {
    var options = source.Clone();
    options.DataDirectory = copy;
    options.SingleFile = singleFile;
    options.InMemory = false;
    options.ReadOnly = false;
    SingleFileStreamProvider container = null;
    try
    {
      var root = copy;
      if (singleFile)
      {
        container = SingleFileStreamProvider.Open(copy, options.SingleFileOptions);
        root = "";
      }
      // A restore opens the tree it restores; closing it leaves the files of a closed tree.
      (await Store.DataTreeFactory(container, root, options).RestoreTransactionalFromLatestLiveBackup(data).ConfigureAwait(false)).Dispose();
      cancellationToken.ThrowIfCancellationRequested();
      (await Store.SystemTreeFactory(container, root, options).RestoreFromLatestLiveBackup(system).ConfigureAwait(false)).Dispose();
    }
    finally
    {
      // Closing the container syncs it and records a clean close.
      container?.Dispose();
    }
  }

  /// <summary>
  /// ZoneTree's local backup store, going on asynchronously from its first call. ZoneTree makes that call right
  /// after it captures the tree, and would otherwise go on, on the caller's thread, through the records of the
  /// memory segments up to the first write that does not complete at once: on a large memory segment, tens of
  /// milliseconds under the schema lock.
  /// </summary>
  sealed class GenerationStore(string directory) : ILiveBackupStore
  {
    readonly LocalLiveBackupProvider local = new(directory);

    public async Task<long> GetNextGenerationIdAsync(CancellationToken cancellationToken)
    {
      await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
      return await local.GetNextGenerationIdAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task BeginGenerationAsync(long generationId, DateTime startedAtUtc, LiveBackupTreeKind treeKind, CancellationToken cancellationToken) =>
        local.BeginGenerationAsync(generationId, startedAtUtc, treeKind, cancellationToken);

    public Task<bool> UseSegmentAsync(long generationId, DiskSegmentFile file, CancellationToken cancellationToken) =>
        local.UseSegmentAsync(generationId, file, cancellationToken);

    public Task UploadSegmentFileAsync(long generationId, DiskSegmentFile file, Stream source, CancellationToken cancellationToken) =>
        local.UploadSegmentFileAsync(generationId, file, source, cancellationToken);

    public Task<ILiveBackupRecordWriter> OpenRecordWriterAsync(long generationId, LiveBackupRecordBatch batch, CancellationToken cancellationToken) =>
        local.OpenRecordWriterAsync(generationId, batch, cancellationToken);

    public Task CompleteGenerationAsync(long generationId, long lastOpIndex, string dbVersion, CancellationToken cancellationToken) =>
        local.CompleteGenerationAsync(generationId, lastOpIndex, dbVersion, cancellationToken);
  }
}
