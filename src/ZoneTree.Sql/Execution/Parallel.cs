using System.Runtime.ExceptionServices;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Types;
using ZoneTree.Transactional.Versioning;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// Splits a key range into partitions of about equal record counts, for parallel scans.
/// </summary>
/// <remarks>
/// ZoneTree counts the records of the range over every segment and returns split keys that
/// balance them: the disk segments from their sparse arrays, the segments in memory from a walk
/// of their leaves. A table just loaded, whose rows are still in memory, splits as well.
/// </remarks>
internal static class RangeSplitter
{
  /// <summary>Records per partition below which splitting further costs more than it gains.</summary>
  const long MinimumRecordsPerPartition = 16_384;

  /// <summary>Split keys strictly inside (lower, upper), ascending; empty when the range is too small.</summary>
  public static List<StoreKey> Split(ExecContext context, StoreKey lower, StoreKey upper, int maximumPartitions,
      bool filteredResult = false)
  {
    var database = context.Database;
    var forced = database.Options.ForceParallelPartitions;
    if (forced > 1)
      return Sample(context, lower, upper, forced);
    try
    {
      var records = Storage.Segments.Count(database.Store, in lower, in upper);
      if (records < (filteredResult ? database.Options.FilteredScanThreshold : database.Options.ParallelScanThreshold))
        return [];
      // An early filter can discard most of a batch before decoding its keys.
      var minimum = filteredResult ? DataChunk.DefaultCapacity : MinimumRecordsPerPartition;
      var parts = (int)Math.Min(maximumPartitions, records / minimum);
      if (parts < 2)
        return [];
      return Storage.Segments.Split(database.Store, in lower, in upper, parts);
    }
    catch (Exception)
    {
      // The tree was disposed meanwhile: scan serially.
      return [];
    }
  }

  /// <summary>Tests only: split keys chosen from every key of the range.</summary>
  static List<StoreKey> Sample(ExecContext context, StoreKey lower, StoreKey upper, int parts)
  {
    var keys = new List<StoreKey>();
    using (var it = context.Transaction.CreateIterator(false, 0, true))
    {
      it.Seek(in lower);
      while (it.Next())
      {
        var k = it.CurrentKey;
        if (StoreKey.Compare(in k, in upper) >= 0)
          break;
        keys.Add(k);
      }
    }
    var splits = new List<StoreKey>();
    for (var i = 1; i < parts && keys.Count > 1; ++i)
    {
      var k = keys[(int)((long)keys.Count * i / parts)];
      if (StoreKey.Compare(in k, in lower) <= 0 || splits.Count > 0 && StoreKey.Compare(in k, splits[^1]) <= 0)
        continue;
      splits.Add(k);
    }
    return splits;
  }
}

/// <summary>
/// Runs pipelines over the partitions of one table scan on several threads.
/// </summary>
internal static class ParallelScan
{
  /// <summary>
  /// The scan a pipeline of filters, projections and hash-join probes reads, or null when
  /// the pipeline holds anything else: only these run unchanged on another thread.
  /// </summary>
  public static TableScanOp FindScan(Operator root)
  {
    var op = root;
    while (true)
    {
      switch (op)
      {
        case TableScanOp scan:
          return scan;
        case FilterOp or ProjectOp or TrimOp or VirtualColumnOp:
          op = op.Children.Single();
          continue;
        case HashJoinOp { Kind: Parsing.JoinKind.Inner or Parsing.JoinKind.Left } join:
          op = join.Left;
          continue;
        case IndexJoinOp join:
          op = join.Outer;
          continue;
        default:
          return null;
      }
    }
  }

  /// <summary>The hash joins a pipeline probes on its way to its scan, outermost first.</summary>
  static List<HashJoinOp> Joins(Operator root)
  {
    var joins = new List<HashJoinOp>();
    var op = root;
    while (op is not TableScanOp)
    {
      if (op is HashJoinOp join)
      {
        joins.Add(join);
        op = join.Left;
      }
      else
        op = op.Children.Single();
    }
    return joins;
  }

  /// <summary>
  /// Builds each hash join's table once, at the statement's snapshot, for every pipeline
  /// to probe: workers then read the tables and never write them. Gives the undo; false,
  /// with nothing shared, when a memory limit has no room for a table: the query then runs
  /// serially, where the join spills to disk.
  /// </summary>
  public static bool TryShareJoins(ExecContext context, IReadOnlyList<Operator> pipelines, out Action unshare)
  {
    unshare = static () => { };
    // The pipelines are copies. A plain scan needs no walk of the other copies.
    var first = Joins(pipelines[0]);
    if (first.Count == 0)
      return true;
    var joins = new List<List<HashJoinOp>>(pipelines.Count) { first };
    for (var i = 1; i < pipelines.Count; ++i)
      joins.Add(Joins(pipelines[i]));
    var tables = new List<HashJoinOp.Table>(first.Count);
    var limit = context.Database.Options.PlanBufferLimit;
    void Undo()
    {
      foreach (var list in joins)
      {
        foreach (var join in list)
          join.Unshare();
      }
      var remaining = limit == 0 ? long.MaxValue : limit;
      for (var j = 0; j < tables.Count; ++j)
        first[j].ReturnTable(tables[j], ref remaining);
    }
    try
    {
      foreach (var join in first)
      {
        var table = join.BuildTable(context);
        if (table == null)
        {
          Undo();
          return false;
        }
        tables.Add(table);
      }
    }
    catch
    {
      Undo();
      throw;
    }
    foreach (var list in joins)
      for (var j = 0; j < tables.Count; ++j)
        list[j].Share(tables[j]);
    unshare = Undo;
    return true;
  }

  /// <summary>
  /// The partitions of the scan a pipeline reads, for this execution; null when the query
  /// must run serially: a writing transaction, parallelism off, or a small range.
  /// </summary>
  /// <remarks>
  /// ranges are the key ranges the scan reads in this execution, planned once: each partition's scan
  /// keeps the parts inside its bounds instead of planning them again (<see cref="TableScanOp.Restrict"/>).
  /// </remarks>
  public static List<(StoreKey? Lower, StoreKey? Upper)> Partitions(ExecContext context, Operator pipeline, out int degree,
      out List<(StoreKey Lower, StoreKey Upper)> ranges, bool filteredResult = false)
  {
    degree = Degree(context);
    ranges = null;
    // Inside a worker a query runs serially: its operators were planned for one thread.
    if (degree <= 1 || inWorker || context.Transaction is not { IsReadOnly: true })
      return null;
    var scan = FindScan(pipeline);
    if (scan == null)
      return null;
    ranges = scan.PlanRanges(context);
    if (ranges.Count == 0)
      return null;
    var splits = RangeSplitter.Split(context, ranges[0].Lower, ranges[^1].Upper, degree * 4, filteredResult);
    if (splits.Count == 0)
      return null;
    var partitions = new List<(StoreKey?, StoreKey?)>(splits.Count + 1);
    StoreKey? previous = null;
    foreach (var split in splits)
    {
      partitions.Add((previous, split));
      previous = split;
    }
    partitions.Add((previous, null));
    // Batched range tests can finish a small partition before another worker
    // starts. Leave about two partitions per worker for these selective scans.
    // Keep every split so workers can still share unevenly distributed matches.
    if (filteredResult && scan.CanSelectRange(context.Database.Options.ScanCacheBudget))
      degree = Math.Min(degree, Math.Max(2, (partitions.Count + 1) / 2));
    return partitions;
  }

  /// <summary>
  /// Under EXPLAIN ANALYZE, adds what the workers' copies of a pipeline measured to the serial pipeline
  /// EXPLAIN shows: the copies are built from the same plan, so their trees match node for node.
  /// </summary>
  public static void MergeProfiles(ExecContext context, Operator serial, IEnumerable<Operator> workers)
  {
    if (!context.Profiling)
      return;
    foreach (var worker in workers)
      serial.AddProfile(worker);
  }

  /// <summary>True on a thread while it runs a parallel worker's partitions.</summary>
  [ThreadStatic]
  static bool inWorker;

  public static bool InWorker => inWorker;

  /// <summary>
  /// The threads an execution may run on: its session's degree of parallelism, which follows the
  /// database's option until set; the option for work outside a session. Read per execution, never
  /// kept in a plan.
  /// </summary>
  public static int Degree(ExecContext context) =>
      context.Session?.MaxDegreeOfParallelism ?? context.Database?.Options.DegreeOfParallelism ?? 1;

  /// <summary>A context for a worker: its own transaction, the statement's parameters and time.</summary>
  public static ExecContext WorkerContext(ExecContext context, Transactions.Transaction transaction, System.Collections.Concurrent.ConcurrentDictionary<object, Lazy<object>> shared) => new()
  {
    Database = context.Database,
    Session = context.Session,
    Transaction = transaction,
    Parameters = context.Parameters,
    Lists = context.Lists,
    ListSets = context.Lists == null ? null : LazyInitializer.EnsureInitialized(ref context.ListSets),
    StatementTime = context.StatementTime,
    Interruption = context.Interruption,
    Memory = context.Memory,
    ExecutionId = context.ExecutionId,
    ReturningExecutionId = context.ReturningExecutionId,
    SharedSubqueries = shared,
    Profiling = context.Profiling,
  };

  /// <summary>
  /// A read-only transaction per worker, at the statement's snapshot; null when one began
  /// at another snapshot (a commit came in between), and the query then runs serially.
  /// </summary>
  /// <remarks>
  /// Workers do not share the statement's transaction: every iterator step of a ZoneTree
  /// transaction counts a running operation on one shared field, and threads stepping
  /// together contend on its cache line until a parallel scan is no faster than a serial
  /// one. Two read-only transactions with one snapshot timestamp see the same versions.
  /// </remarks>
  public static Transactions.Transaction[] Snapshots(ExecContext context, int workers)
  {
    var store = context.Database.Store;
    var snapshot = context.Transaction.SnapshotTimestamp;
    var transactions = new Transactions.Transaction[workers];
    for (var w = 0; w < workers; ++w)
    {
      var t = new Transactions.Transaction(store, readOnly: true, snapshotIsolation: false, recordUndo: false);
      transactions[w] = t;
      if (t.SnapshotTimestamp == snapshot)
        continue;
      for (var i = 0; i <= w; ++i)
        transactions[i].Rollback();
      return null;
    }
    return transactions;
  }

  /// <summary>
  /// Runs work(worker, partition, context) for every partition; worker w uses pipeline w
  /// and transaction w alone. Partitions go to the next free worker; the first failure is
  /// rethrown. Ends the transactions.
  /// </summary>
  public static void Run(ExecContext context, Transactions.Transaction[] transactions, int partitions, Action<int, int, ExecContext> work,
      IReadOnlyList<Expressions.VSubquery> sharedSubqueries = null)
  {
    _ = context.StatementTime;
    var workers = transactions.Length;
    var next = -1;
    Exception failure = null;
    var shared = new System.Collections.Concurrent.ConcurrentDictionary<object, Lazy<object>>();
    // Uncorrelated subqueries run here, once, before the workers: with the statement's
    // context, and with parallel operators of their own.
    if (sharedSubqueries != null)
    {
      try
      {
        foreach (var s in sharedSubqueries)
        {
          var result = s.Compute(context);
          shared[s.ResultKey] = new Lazy<object>(result);
        }
      }
      catch
      {
        foreach (var t in transactions)
          t.Rollback();
        throw;
      }
    }
    try
    {
      Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, (w, loop) =>
      {
        var was = inWorker;
        inWorker = true;
        try
        {
          ExecContext worker = null;
          int p;
          while (Volatile.Read(ref failure) == null && (p = Interlocked.Increment(ref next)) < partitions)
          {
            // Short scans can drain the queue before every worker starts. Once
            // the last partition is claimed, only the running workers are needed.
            if (p == partitions - 1)
              loop.Stop();
            worker ??= WorkerContext(context, transactions[w], shared);
            work(w, p, worker);
          }
        }
        catch (Exception e)
        {
          Interlocked.CompareExchange(ref failure, e, null);
        }
        finally
        {
          inWorker = was;
        }
      });
    }
    finally
    {
      foreach (var t in transactions)
        t.Rollback();
    }
    if (failure != null)
      ExceptionDispatchInfo.Throw(failure);
  }

  /// <summary>Runs work(worker, item) for items on up to workers threads, in no order.</summary>
  public static void ForEach(int workers, int items, Action<int> work)
  {
    Exception failure = null;
    Parallel.For(0, items, new ParallelOptions { MaxDegreeOfParallelism = workers }, i =>
    {
      try
      {
        work(i);
      }
      catch (Exception e)
      {
        Interlocked.CompareExchange(ref failure, e, null);
      }
    });
    if (failure != null)
      ExceptionDispatchInfo.Throw(failure);
  }
}

/// <summary>
/// A hash aggregate over a large table scan, computed in parallel: each partition of the
/// scan aggregates into its own groups, then the groups merge.
/// </summary>
/// <remarks>
/// Partials merge in partition order, so a result does not depend on which thread ran
/// which partition. Groups merge in parallel too: each partial's groups are split into
/// buckets by a hash of their keys, and each bucket merges on its own thread. The
/// aggregate states merge exactly (sums with their compensation, DISTINCT values by
/// their sets); group_concat, which depends on input order, is not run this way.
/// </remarks>
internal sealed partial class ParallelAggregateOp : Operator
{
  readonly Func<HashAggregateOp> factory;

  readonly HashAggregateOp serial;

  readonly List<HashAggregateOp> pipelines = [];

  // A worker can process several partitions, all live together until the merge
  // and result reads finish. Only Close makes their buffers available again.
  HashAggregateOp.Partial[] completed;

  HashAggregateOp.Partial[] reusable;

  long reuseLimit;

  // The groups each partition and merge bucket held in the last run. Partials too large to keep
  // between runs start with room for these, so their tables are allocated once instead of doubling.
  int[] partitionGroups;

  int[] bucketGroups;

  bool useSerial;

  List<(GroupTable Groups, AggregateState[] States)> results;

  int[] firstRows;

  int bucket;

  int position;

  DataChunk output;

  readonly List<Expressions.VSubquery> sharedSubqueries;

  public ParallelAggregateOp(Func<HashAggregateOp> factory, List<Expressions.VSubquery> sharedSubqueries)
  {
    this.factory = factory;
    this.sharedSubqueries = sharedSubqueries;
    serial = factory();
    Types = serial.Types;
  }

  public override IEnumerable<Operator> Children => [serial];

  protected override void OpenCore(ExecContext context)
  {
    Close();
    var previous = reusable;
    reusable = null;
    var partitions = ParallelScan.Partitions(context, serial.Input, out var degree, out var ranges);
    useSerial = partitions == null;
    if (useSerial)
    {
      serial.Open(context);
      return;
    }
    var workers = Math.Min(degree, partitions.Count);
    // Operators compile on this thread: the planner is not shared across threads.
    while (pipelines.Count < workers)
      pipelines.Add(factory());
    var used = pipelines.GetRange(0, workers);
    if (!ParallelScan.TryShareJoins(context, used.Select(x => x.Input).ToList(), out var unshare))
    {
      useSerial = true;
      serial.Open(context);
      return;
    }
    var transactions = ParallelScan.Snapshots(context, workers);
    if (transactions == null)
    {
      unshare();
      useSerial = true;
      serial.Open(context);
      return;
    }
    var partials = context.Memory == null && previous?.Length == partitions.Count
        ? previous : new HashAggregateOp.Partial[partitions.Count];
    try
    {
      try
      {
        ParallelScan.Run(context, transactions, partitions.Count, (w, p, worker) =>
        {
          var op = pipelines[w];
          ParallelScan.FindScan(op.Input).Restrict(partitions[p].Lower, partitions[p].Upper, ranges);
          partials[p] = op.AggregatePartial(worker, partials[p], partitionGroups?.Length == partials.Length ? partitionGroups[p] : 0);
        }, sharedSubqueries);
      }
      finally
      {
        unshare();
        ParallelScan.MergeProfiles(context, serial, used);
      }
      if (partitionGroups?.Length != partials.Length)
        partitionGroups = new int[partials.Length];
      for (var p = 0; p < partials.Length; ++p)
        partitionGroups[p] = partials[p].Groups.Count;
      serial.SelectGrouping(context);
      firstRows = null;
      results = serial.Ungrouped ? MergeUngrouped(partials)
          : serial.Ordered ? MergeOrdered(partials)
          : partials.Any(p => p.Spill != null) ? MergeSpilled(context, partials, workers)
          : MergeGrouped(context, partials, workers);
    }
    finally
    {
      if (context.Memory != null)
        ReleasePartials(context.Memory, partials);
    }
    if (context.Memory != null)
      ChargeResults(context.Memory);
    else
    {
      completed = partials;
      reuseLimit = context.Database.Options.PlanBufferLimit;
    }
    bucket = 0;
    position = 0;
  }

  static readonly int[] Zero = [0];

  // Partitions are consecutive key ranges. Only their boundary groups can
  // overlap. Fold a group spanning several partitions into its first occurrence.
  List<(GroupTable, AggregateState[])> MergeOrdered(HashAggregateOp.Partial[] partials)
  {
    var merged = new List<(GroupTable, AggregateState[])>(partials.Length);
    firstRows = new int[partials.Length];
    var target = new int[1];
    HashAggregateOp.Partial previous = null;
    foreach (var part in partials)
    {
      if (part.Groups.Count == 0)
        continue;
      if (previous != null && previous.Groups.Keys.Columns[0].I64[previous.Groups.Count - 1] == part.Groups.Keys.Columns[0].I64[0])
      {
        target[0] = previous.Groups.Count - 1;
        for (var a = 0; a < part.States.Length; ++a)
          previous.States[a].Merge(part.States[a], Zero, target, 1);
        if (part.Groups.Count == 1)
          continue;
        firstRows[merged.Count] = 1;
      }
      merged.Add((part.Groups, part.States));
      previous = part;
    }
    return merged;
  }

  static List<(GroupTable, AggregateState[])> MergeUngrouped(HashAggregateOp.Partial[] partials)
  {
    var first = partials[0];
    for (var p = 1; p < partials.Length; ++p)
    {
      for (var a = 0; a < first.States.Length; ++a)
        first.States[a].Merge(partials[p].States[a], Zero, Zero, 1);
    }
    return [(first.Groups, first.States)];
  }

  List<(GroupTable, AggregateState[])> MergeGrouped(ExecContext context, HashAggregateOp.Partial[] partials, int workers)
  {
    var buckets = 1;
    while (buckets < workers)
      buckets <<= 1;
    // members[p][b]: the groups of partial p that fall in bucket b.
    var members = new int[partials.Length][][];
    ParallelScan.ForEach(workers, partials.Length, p =>
        members[p] = partials[p].Groups.ConsumeBuckets(buckets));
    var merged = new (GroupTable, AggregateState[])[buckets];
    var expected = bucketGroups?.Length == buckets ? bucketGroups : new int[buckets];
    var templates = Enumerable.Range(0, buckets).Select(b => serial.NewPartitionTables(expected[b])).ToArray();
    var keyTypes = serial.Types.Take(serial.GroupByCount).ToArray();
    ParallelScan.ForEach(workers, buckets, b =>
    {
      var (table, states) = templates[b];
      // One batch per bucket, sized for its largest input and reused across partitions.
      var capacity = 0;
      foreach (var partition in members)
        capacity = Math.Max(capacity, partition[b].Length);
      capacity = Math.Min(capacity, DataChunk.DefaultCapacity);
      var keys = new DataChunk(keyTypes, capacity);
      int[] batch = null;
      var targets = new int[capacity];
      for (var p = 0; p < partials.Length; ++p)
      {
        var rows = members[p][b];
        var partial = partials[p];
        for (var start = 0; start < rows.Length; start += DataChunk.DefaultCapacity)
        {
          var n = Math.Min(DataChunk.DefaultCapacity, rows.Length - start);
          // Merge reads from index zero. Only later batches need a copy.
          var sources = rows;
          if (start > 0)
          {
            sources = batch ??= new int[capacity];
            Array.Copy(rows, start, sources, 0, n);
          }
          partial.Groups.Keys.Gather(sources.AsSpan(0, n), keys, keyTypes.Length);
          table.Assign(keys.Columns, n, targets);
          for (var a = 0; a < states.Length; ++a)
          {
            states[a].EnsureGroups(table.Count);
            states[a].Merge(partial.States[a], sources, targets, n);
          }
        }
      }
      merged[b] = (table, states);
    });
    bucketGroups = expected;
    for (var b = 0; b < buckets; ++b)
      bucketGroups[b] = merged[b].Item1.Count;
    return [.. merged];
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (useSerial)
      return serial.Next(context);
    while (bucket < results.Count && position >= results[bucket].Groups.Count)
    {
      ++bucket;
      position = firstRows != null && bucket < results.Count ? firstRows[bucket] : 0;
    }
    if (bucket >= results.Count)
      return spilledTail?.Next(context);
    var (groups, states) = results[bucket];
    output ??= NewChunk(Types);
    ResetNulls(output);
    var keyCount = serial.GroupByCount;
    var n = Math.Min(DataChunk.DefaultCapacity, groups.Count - position);
    for (var r = 0; r < n; ++r)
    {
      var g = position + r;
      if (keyCount > 0)
        groups.Keys.CopyRowTo(g, output, r);
      for (var a = 0; a < states.Length; ++a)
      {
        var v = states[a].Result(g);
        output.Columns[keyCount + a].Set(r, in v);
      }
    }
    output.Count = n;
    position += n;
    return output;
  }

  public override void Close()
  {
    if (useSerial)
      serial.Close();
    ReleaseResults();
    results = null;
    if (completed != null)
    {
      var partials = completed;
      completed = null;
      if (ResetPartials(partials, reuseLimit))
        reusable = partials;
    }
  }

  static bool ResetPartials(HashAggregateOp.Partial[] partials, long limit)
  {
    long bytes = 0;
    foreach (var partial in partials)
    {
      var keys = partial.Groups.ResetForReuse();
      if (keys < 0)
        return false;
      bytes += keys;
      foreach (var state in partial.States)
      {
        var retained = state.ResetForReuse();
        if (retained < 0)
          return false;
        bytes += retained;
      }
      if (limit > 0 && bytes > limit)
        return false;
    }
    return true;
  }

  public override string Describe() => serial.Describe();
}

/// <summary>
/// A sort, or a top-N, over a large table scan, computed in parallel: each partition of
/// the scan sorts its rows, or keeps its first rows, then the sorted runs merge.
/// </summary>
/// <remarks>
/// The partitions are key ranges in key order and each run is sorted stably, so a merge
/// that breaks ties by run returns exactly the rows of a serial stable sort, in the same
/// order, ties included.
/// </remarks>
internal sealed partial class ParallelSortOp : Operator
{
  readonly Func<SortOp> factory;

  readonly SortOp serial;

  readonly List<SortOp> pipelines = [];

  bool useSerial;

  MergedOutput merge;

  QueryMemory runMemory;
  long reserved;

  readonly List<Expressions.VSubquery> sharedSubqueries;

  public ParallelSortOp(Func<SortOp> factory, List<Expressions.VSubquery> sharedSubqueries)
  {
    this.factory = factory;
    this.sharedSubqueries = sharedSubqueries;
    serial = factory();
    Types = serial.Types;
  }

  public override IEnumerable<Operator> Children => [serial];

  protected override void OpenCore(ExecContext context)
  {
    Close();
    var bounds = serial.Bounds(context);
    var degree = 1;
    List<(StoreKey Lower, StoreKey Upper)> ranges = null;
    var partitions = bounds.Take == 0 ? null : ParallelScan.Partitions(context, serial.Input, out degree, out ranges);
    useSerial = partitions == null;
    if (useSerial)
    {
      serial.OpenWithBounds(context, bounds);
      return;
    }
    var workers = Math.Min(degree, partitions.Count);
    while (pipelines.Count < workers)
      pipelines.Add(factory());
    var used = pipelines.GetRange(0, workers);
    if (!ParallelScan.TryShareJoins(context, used.Select(x => x.Input).ToList(), out var unshare))
    {
      useSerial = true;
      serial.OpenWithBounds(context, bounds);
      return;
    }
    var transactions = ParallelScan.Snapshots(context, workers);
    if (transactions == null)
    {
      unshare();
      useSerial = true;
      serial.OpenWithBounds(context, bounds);
      return;
    }
    var keep = LimitOp.End(bounds.Take, bounds.Skip);
    var runs = new SortOp.Run[partitions.Count];
    try
    {
      try
      {
        ParallelScan.Run(context, transactions, partitions.Count, (w, p, worker) =>
        {
          var op = pipelines[w];
          ParallelScan.FindScan(op.Input).Restrict(partitions[p].Lower, partitions[p].Upper, ranges);
          runs[p] = op.SortRun(worker, keep);
        }, sharedSubqueries);
      }
      finally
      {
        unshare();
        ParallelScan.MergeProfiles(context, serial, used);
      }
      // Merge directly from the runs. In particular a small LIMIT only copies the
      // requested rows, even if every partition filled its own top-N heap.
      merge = MergeRuns(context, runs);
      merge.Bound(bounds.Skip, bounds.Take);
    }
    finally
    {
      // A worker can hand over several runs before another worker fails.
      // On success the merge keeps them all alive until Close.
      if (context.Memory != null)
      {
        runMemory = context.Memory;
        foreach (var run in runs)
        {
          reserved += run.Reserved;
          if (merge == null)
            run.Spill?.Dispose();
        }
        if (merge == null)
          Close();
      }
    }
  }

  protected override DataChunk NextCore(ExecContext context) =>
      useSerial ? serial.Next(context) : merge.Next(context);

  public override void Close()
  {
    if (useSerial)
      serial.Close();
    merge?.Dispose();
    merge = null;
    runMemory?.Release(reserved);
    runMemory = null;
    reserved = 0;
  }

  public override string Describe() => serial.Describe();
}

/// <summary>Sorts part of an array of row numbers on several threads.</summary>
internal static class ParallelSort
{
  const int ChunkRows = 32_768;

  /// <summary>
  /// Sorts items[start, start + length) by compare, a total order: the result does not
  /// depend on the number of threads. Large ranges sort in chunks that then merge.
  /// </summary>
  public static void Sort(int[] items, int start, int length, Comparison<int> compare, int degree)
  {
    var chunks = Math.Min(degree, length / ChunkRows);
    if (chunks < 2)
    {
      items.AsSpan(start, length).Sort(compare);
      return;
    }
    var bounds = new int[chunks + 1];
    for (var c = 0; c <= chunks; ++c)
      bounds[c] = start + (int)((long)length * c / chunks);
    ParallelScan.ForEach(degree, chunks, c => items.AsSpan(bounds[c], bounds[c + 1] - bounds[c]).Sort(compare));
    // Merge the sorted chunks through a min-heap of their heads.
    var merged = new int[length];
    var heads = bounds[..chunks].ToArray();
    var heap = Enumerable.Range(0, chunks).ToArray();
    var size = chunks;
    bool Less(int a, int b) => compare(items[heads[a]], items[heads[b]]) < 0;
    void Down(int i)
    {
      while (true)
      {
        var l = 2 * i + 1;
        if (l >= size)
          return;
        var m = l + 1 < size && Less(heap[l + 1], heap[l]) ? l + 1 : l;
        if (!Less(heap[m], heap[i]))
          return;
        (heap[i], heap[m]) = (heap[m], heap[i]);
        i = m;
      }
    }
    for (var i = size / 2 - 1; i >= 0; --i)
      Down(i);
    for (var k = 0; k < length; ++k)
    {
      var c = heap[0];
      merged[k] = items[heads[c]++];
      if (heads[c] == bounds[c + 1])
        heap[0] = heap[--size];
      Down(0);
    }
    Array.Copy(merged, 0, items, start, length);
  }
}

/// <summary>
/// The rows of a pipeline over a large table scan, read in parallel and returned in the
/// serial order: partitions are key ranges in key order, and their rows come out
/// partition by partition. Used for a hash join's build side and for selective query results.
/// </summary>
/// <remarks>
/// Copies of the pipeline are planned on first parallel use. That happens only outside
/// a parallel worker, on the thread that plans; inside a worker the gather runs serially.
/// </remarks>
internal sealed class ParallelGatherOp : Operator
{
  // Bound the rows held before the first Step even when the session has no memory limit.
  internal const long MaxResultBytes = 1L << 20;

  readonly bool filteredResult;

  /// <summary>Copies of the result pipeline retained by this plan, including the serial one.</summary>
  public int PipelineCount => 1 + pipelines.Count;

  readonly Func<Operator> factory;

  readonly Operator serial;

  readonly List<Operator> pipelines = [];

  readonly List<Expressions.VSubquery> sharedSubqueries;

  bool useSerial;

  RowBlocks[] results;

  // Only selective results without a query memory budget may keep their empty buffers.
  RowBlocks[] reusable;

  /// <summary>The rows the partitions hold after a parallel open; null when the pipeline runs serially.</summary>
  public long? BufferedRows => useSerial || results == null ? null : results.Sum(r => (long)(r?.Count ?? 0));

  /// <summary>What each partition's rows reserved, returned as the consumer reads past them.</summary>
  long[] charges;

  QueryMemory chargedMemory;

  int part;

  // The next block of the current partition.
  int block;

  public ParallelGatherOp(Operator serial, Func<Operator> factory, List<Expressions.VSubquery> sharedSubqueries,
      bool filteredResult = false)
  {
    this.serial = serial;
    this.factory = factory;
    this.sharedSubqueries = sharedSubqueries;
    this.filteredResult = filteredResult;
    Types = serial.Types;
  }

  public override IEnumerable<Operator> Children => [serial];

  protected override void OpenCore(ExecContext context)
  {
    var partitions = ParallelScan.Partitions(context, serial, out var degree, out var ranges, filteredResult);
    useSerial = partitions == null;
    if (useSerial)
    {
      serial.Open(context);
      return;
    }
    var workers = Math.Min(degree, partitions.Count);
    while (pipelines.Count < workers)
      pipelines.Add(factory());
    var used = pipelines.Count == workers ? pipelines : pipelines.GetRange(0, workers);
    if (!ParallelScan.TryShareJoins(context, used, out var unshare))
    {
      useSerial = true;
      serial.Open(context);
      return;
    }
    var transactions = ParallelScan.Snapshots(context, workers);
    if (transactions == null)
    {
      unshare();
      useSerial = true;
      serial.Open(context);
      return;
    }
    var memory = context.Memory;
    results = memory == null && reusable?.Length == partitions.Count
        ? reusable : new RowBlocks[partitions.Count];
    reusable = null;
    var rowBytes = MemoryEstimate.RowBytes(Types);
    var hasBytes = MemoryEstimate.HasBytes(Types);
    var remaining = MaxResultBytes;
    var reserved = memory == null ? null : new long[partitions.Count];
    charges = reserved;
    chargedMemory = memory;
    var overBudget = false;
    try
    {
      ParallelScan.Run(context, transactions, partitions.Count, (w, p, worker) =>
      {
        if (Volatile.Read(ref overBudget))
          return;
        var op = used[w];
        ParallelScan.FindScan(op).Restrict(partitions[p].Lower, partitions[p].Upper, ranges);
        var rows = results[p];
        op.Open(worker);
        try
        {
          DataChunk chunk;
          while (!Volatile.Read(ref overBudget) && (chunk = op.Next(worker)) != null)
          {
            if (chunk.Count == 0)
              continue;
            if (filteredResult || memory != null)
            {
              // Rows held for the consumer: past the budget the gather gives way to a serial read.
              var bytes = MemoryEstimate.Rows(chunk.Columns, 0, chunk.Count, rowBytes, hasBytes);
              if ((filteredResult && Interlocked.Add(ref remaining, -bytes) < 0) ||
                  (memory != null && !memory.TryReserve(bytes)))
              {
                Volatile.Write(ref overBudget, true);
                return;
              }
              if (reserved != null)
                reserved[p] += bytes;
            }
            rows ??= new RowBlocks(Types);
            rows.Append(chunk);
          }
        }
        finally
        {
          op.Close();
        }
        results[p] = rows;
      }, sharedSubqueries);
    }
    finally
    {
      unshare();
      ParallelScan.MergeProfiles(context, serial, used);
    }
    if (overBudget)
    {
      // The serial pipeline streams its rows instead of holding them.
      ReleaseResults();
      useSerial = true;
      serial.Open(context);
      return;
    }
    part = 0;
    block = 0;
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (useSerial)
      return serial.Next(context);
    if (filteredResult)
      context.CheckCancellation();
    while (part < results.Length && (results[part] == null || block >= results[part].BlockCount))
    {
      if (!filteredResult || charges != null)
        results[part] = null;
      if (charges != null)
      {
        chargedMemory.Release(charges[part]);
        charges[part] = 0;
      }
      ++part;
      block = 0;
    }
    if (part >= results.Length)
      return null;
    // The partition owns these vectors until the next call. Hand a block straight to the reader.
    var rows = results[part].Block(block++);
    return new DataChunk(rows.Columns, rows.Count);
  }

  public override void Close()
  {
    if (useSerial)
      serial.Close();
    ReleaseResults();
  }

  void ReleaseResults()
  {
    // A caller can reset or dispose a reader before it reaches the last partition.
    if (charges != null)
      chargedMemory.Release(charges.Sum());
    else if (filteredResult && results != null && Types.Length != 0)
    {
      // The plan budgets one batch per pipeline. Keep at most that much
      // vector space, even if a skewed partition grew past a batch.
      var width = MemoryEstimate.RowBytes(Types);
      var remaining = Math.Min(MaxResultBytes, width * DataChunk.DefaultCapacity * pipelines.Count);
      foreach (var rows in results)
      {
        if (rows == null)
          continue;
        remaining -= width * rows.Capacity;
        if (remaining < 0)
          break;
        rows.Clear(clearReferences: true);
      }
      if (remaining >= 0)
        reusable = results;
    }
    charges = null;
    chargedMemory = null;
    results = null;
  }

  public override string Describe() => filteredResult ? (useSerial ? "GATHER (serial)" : "GATHER") : serial.Describe();
}
