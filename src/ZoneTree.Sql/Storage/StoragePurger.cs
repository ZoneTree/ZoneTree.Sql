using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Transactions;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// Deletes the rows and index entries of dropped tables and indexes in the background.
/// </summary>
/// <remarks>
/// DROP TABLE and DROP INDEX only remove the catalog entry and record the storage id as
/// pending, in the same transaction, so the statement takes the same time for any size.
/// Storage ids are never reused and no catalog entry names a dropped one, so its keys are
/// unreachable once the drop commits; snapshots older than the drop still read them,
/// as MVCC requires. The purger deletes them in batches, then the pending record, and
/// resumes after a restart.
/// </remarks>
internal sealed class StoragePurger(Store store) : IDisposable
{
  const int BatchSize = 16_384;

  readonly object gate = new();

  Task running;

  bool again;

  volatile bool stopping;

  /// <summary>Starts purging the pending storage ids, or makes a running purge look again.</summary>
  public void Schedule()
  {
    lock (gate)
    {
      if (stopping)
        return;
      if (running != null && !running.IsCompleted)
      {
        again = true;
        return;
      }
      again = false;
      running = Task.Run(Run);
    }
  }

  /// <summary>Waits until every pending storage id is purged (VACUUM, tests).</summary>
  public void Wait()
  {
    while (true)
    {
      Task task;
      lock (gate)
        task = running;
      if (task == null)
        return;
      task.Wait();
      lock (gate)
      {
        if (running == null || ReferenceEquals(task, running))
          return;
      }
    }
  }

  void Run()
  {
    while (!stopping)
    {
      List<int> pending;
      using (var tx = new Transaction(store, readOnly: true, snapshotIsolation: false, recordUndo: false))
        pending = CatalogStore.ReadPendingDrops(tx);
      foreach (var id in pending)
      {
        if (stopping)
          return;
        Purge(id);
      }
      lock (gate)
      {
        if (!again || stopping)
        {
          // Retire while still holding the gate. Otherwise Schedule can set again
          // after this last check but before the task completes, stranding Wait.
          running = null;
          return;
        }
        again = false;
      }
    }
  }

  /// <summary>Deletes a storage id's keys, its system-tree values, then its pending record.</summary>
  void Purge(int storageId)
  {
    var b = new KeyBuilder();
    b.WriteInt64(storageId);
    var lower = b.ToKey();
    b.AppendPrefixEnd();
    var upper = b.ToKey();
    while (!stopping)
    {
      using var tx = new Transaction(store, readOnly: false, snapshotIsolation: false, recordUndo: false) { AllowWriteBehind = false };
      var keys = new List<StoreKey>();
      using (var it = tx.CreateIterator(false, 0, false))
      {
        it.Seek(in lower, in upper, false);
        while (keys.Count < BatchSize && it.Next())
        {
          var key = it.CurrentKey;
          if (StoreKey.Compare(in key, in upper) >= 0)
            break;
          keys.Add(key);
        }
      }
      foreach (var k in keys)
        tx.Delete(in k, null);
      if (keys.Count == 0)
      {
        CatalogStore.DeletePendingDrop(tx, storageId);
        if (tx.TryCommit(durable: false))
        {
          store.System.TryDelete(SystemKey(1, storageId), out _);
          store.System.TryDelete(SystemKey(2, storageId), out _);
          return;
        }
        continue;
      }
      // Nothing else writes these keys; a failed commit is retried with a new snapshot.
      tx.TryCommit(durable: false);
    }
  }

  /// <summary>The system tree's per-storage keys: AUTOINCREMENT high water (1) and statistics (2).</summary>
  static StoreKey SystemKey(long kind, int storageId)
  {
    var b = new KeyBuilder();
    b.WriteInt64(kind);
    b.WriteInt64(storageId);
    return b.ToKey();
  }

  public void Dispose()
  {
    Task task;
    lock (gate)
    {
      stopping = true;
      task = running;
    }
    try
    {
      task?.Wait();
    }
    catch (AggregateException)
    {
    }
  }
}
