using ZoneTree.Sql.Storage;

namespace ZoneTree.Sql.Transactions;

/// <summary>
/// Coordinates writer shortcuts across commits. Only one transaction owns
/// the insert filter, which covers its snapshot and its own writes. A settled
/// disk segment is shared by all sessions until its keys change.
/// </summary>
internal sealed class CommitCache
{
  readonly Lock gate = new();
  InsertFilter ready;
  long timestamp;
  int writers;
  InsertFilter pending;
  int storage;
  int attempts;
  const int Warmup = 1024;
  volatile SettledRows settled;

  public SettledRows Settled => settled;

  // Observe the disk segment after the load's last memory segment has
  // drained. The gate excludes new commit starts during registration.
  public void Checkpoint(ITransactionalZoneTree<StoreKey, byte[]> tree, RowCache.BulkCommit commit)
  {
    var maintenance = tree.Maintenance;
    var storage = maintenance.ZoneTree.Maintenance;
    var segment = storage.DiskSegment;
    if (commit == null || segment.Length == 0 || storage.InMemoryRecordCount != 0 ||
        settled?.Matches(commit, segment) == true)
      return;
    lock (gate)
    {
      if (writers == 0 && maintenance.LastCommitTimestamp == commit.Timestamp &&
          ReferenceEquals(segment, storage.DiskSegment))
        settled = new SettledRows(commit, segment);
    }
  }

  public InsertFilter Take(ITransactionalZoneTree<StoreKey, byte[]> tree, long snapshot,
      int storageId, in StoreKey key)
  {
    lock (gate)
    {
      if (ready != null)
      {
        var filter = ready;
        ready = null;
        if (timestamp == snapshot && filter.ContainsPrefix(in key))
          return filter;
        filter.Release();
      }
      // Wait for a stream of individual inserts before paying for the scan.
      // Try only once per run on this prefix, especially if it is already large.
      if (storage != storageId)
      {
        storage = storageId;
        attempts = 0;
      }
      if (writers != 0 || attempts >= Warmup || ++attempts < Warmup)
        return null;
    }
    return InsertFilter.Create(tree, storageId);
  }

  // Every writing commit passes through here, including durable commits
  // waiting for sync. Another writer in the interval can add unseen keys.
  // Discard the candidate on any overlap, even when both commits succeed.
  public void Begin(InsertFilter filter, ITransactionalZoneTree<StoreKey, byte[]> tree, long snapshot,
      ReadOnlySpan<int> written = default, bool all = false)
  {
    lock (gate)
    {
      if (all)
        settled = null;
      else
        settled?.Mark(written);
      pending = ++writers == 1 && filter != null && tree.Maintenance.LastCommitTimestamp == snapshot
          ? filter : null;
    }
  }

  public void End(InsertFilter filter, long commit)
  {
    lock (gate)
    {
      --writers;
      if (commit != 0)
      {
        ready?.Release();
        ready = pending;
        timestamp = commit;
        if (ready != null)
          filter = null;
      }
      pending = null;
    }
    filter?.Release();
  }

  public void Clear()
  {
    lock (gate)
    {
      ready?.Release();
      ready = null;
      settled = null;
    }
  }
}
