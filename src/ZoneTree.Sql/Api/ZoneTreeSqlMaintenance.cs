using ZoneTree.Sql.Storage;

namespace ZoneTree.Sql;

/// <summary>
/// The background work of a database's LSM trees, as ZoneTree's maintainer runs it: the memory segment moves to
/// disk, segments merge, and merges can be waited for or stopped. The operations keep the names and the meaning of
/// ZoneTree's IMaintainer, whose documentation applies.
/// </summary>
/// <remarks>
/// A database has two trees: the data tree, with the tables and indexes, and a small system tree. Eviction, merges,
/// waiting and cancelling act on both; the disk and bottom segments here are the data tree's. The operations that
/// start work return at once, and <see cref="WaitForBackgroundThreads"/> waits for it. A read-only database refuses
/// the operations that write.
/// </remarks>
public sealed class ZoneTreeSqlMaintenance
{
  readonly ZoneTreeSqlDatabase database;

  internal ZoneTreeSqlMaintenance(ZoneTreeSqlDatabase database) => this.database = database;

  Store Store => database.Store;

  /// <summary>
  /// Moves the mutable segment forward and starts the merge of the read-only segments into the disk segment: the
  /// merge that a full memory segment starts. Returns at once; <see cref="ZoneTreeSqlDatabase.Checkpoint"/> also
  /// waits.
  /// </summary>
  public void EvictToDisk()
  {
    EnsureWritable();
    Store.StartCheckpoint();
  }

  /// <summary>
  /// Starts the merge of the read-only segments into the disk segment, without moving the mutable segment forward.
  /// Returns at once; a merge that runs already goes on, and the next one takes what it left.
  /// </summary>
  public void StartMerge()
  {
    EnsureWritable();
    Store.StartMerge();
  }

  /// <summary>
  /// Starts merging the bottom segments from <paramref name="fromIndex"/> to <paramref name="toIndex"/>, both
  /// included, into one. The indexes are those of <see cref="BottomSegmentRecordCounts"/>, newest first, and an
  /// index past the oldest stops at it. Returns at once, and starts nothing while a bottom segments merge runs.
  /// </summary>
  /// <exception cref="ArgumentOutOfRangeException">
  /// <paramref name="fromIndex"/> is negative, or <paramref name="toIndex"/> is not after it: a merge takes two
  /// segments or more.
  /// </exception>
  public void StartBottomSegmentsMerge(int fromIndex = 0, int toIndex = int.MaxValue)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(fromIndex);
    ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(toIndex, fromIndex);
    EnsureWritable();
    Store.StartBottomSegmentsMerge(fromIndex, toIndex);
  }

  /// <summary>
  /// Merges every bottom segment into one, and blocks until it is done. Running merges end first; bottom segments
  /// that a concurrent merge adds meanwhile can remain.
  /// </summary>
  public void MergeAllBottomSegments()
  {
    EnsureWritable();
    Store.MergeAllBottomSegments();
  }

  /// <summary>
  /// Blocks until no merge runs, the merges that the running ones start included. While writes go on, merges
  /// they start meanwhile are waited for too.
  /// </summary>
  public void WaitForBackgroundThreads()
  {
    database.ThrowIfDisposed();
    Store.WaitForMerges();
  }

  /// <summary>Completes when no merge runs, as <see cref="WaitForBackgroundThreads"/> waits.</summary>
  /// <param name="cancellationToken">Stops the wait; the merges go on.</param>
  public Task WaitForBackgroundThreadsAsync(CancellationToken cancellationToken = default)
  {
    database.ThrowIfDisposed();
    return Store.WaitForMergesAsync().WaitAsync(cancellationToken);
  }

  /// <summary>
  /// Asks the running merges to stop at their next check. A stopped merge discards its partial output and changes
  /// no data: the segments it read stay as they were, in memory, across a close and an open too, until the next
  /// merge takes them: a checkpoint (<see cref="ZoneTreeSqlDatabase.Checkpoint"/>, <see cref="EvictToDisk"/>,
  /// <c>PRAGMA wal_checkpoint</c>, or the periodic compaction of <see cref="ZoneTreeSqlOptions.MaintainerOptions"/>), or
  /// the merge that starts when writes fill the memory segment
  /// (<see cref="ZoneTreeSqlOptions.MutableSegmentMaxItemCount"/>). Call it before
  /// <see cref="ZoneTreeSqlDatabase.Dispose"/> to close without waiting for a merge.
  /// </summary>
  public void TryCancelBackgroundThreads()
  {
    database.ThrowIfDisposed();
    Store.CancelMerges();
  }

  /// <summary>
  /// True while a merge runs. <see cref="ZoneTreeSqlDatabase.Dispose"/> waits for a running merge to finish, which
  /// on a large database can take a while; <see cref="TryCancelBackgroundThreads"/> stops it instead.
  /// </summary>
  public bool IsMerging => Store.IsMerging;

  /// <summary>The records in memory segments, mutable and read-only, of both trees: what an eviction moves to disk.</summary>
  public long InMemoryRecordCount => Store.InMemoryRecordCount;

  /// <summary>The read-only memory segments of both trees, which wait for a merge into the disk segment.</summary>
  public int ReadOnlySegmentCount =>
      Store.Tree.Maintenance.ZoneTree.Maintenance.ReadOnlySegmentsCount + Store.System.Maintenance.ReadOnlySegmentsCount;

  /// <summary>The records of the disk segment, which merges take the read-only segments into.</summary>
  public long DiskSegmentRecordCount => Store.Tree.Maintenance.ZoneTree.Maintenance.DiskSegment.Length;

  /// <summary>
  /// The records of each bottom segment, newest first: the indexes that
  /// <see cref="StartBottomSegmentsMerge"/> takes. A merge whose disk segment outgrows ZoneTree's disk segment
  /// limit, 20 million records by default, adds it here.
  /// </summary>
  public IReadOnlyList<long> BottomSegmentRecordCounts
  {
    get
    {
      var segments = Store.Tree.Maintenance.ZoneTree.Maintenance.BottomSegments;
      var counts = new long[segments.Count];
      for (var i = 0; i < counts.Length; ++i)
        counts[i] = segments[i].Length;
      return counts;
    }
  }

  void EnsureWritable()
  {
    database.ThrowIfDisposed();
    database.EnsureWritable();
  }
}
