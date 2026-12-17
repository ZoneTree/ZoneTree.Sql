using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>Lookups that add no group, and the hash that picks a group's spill partition.</summary>
internal sealed partial class GroupTable
{
  /// <summary>Fills groups[i] with the group id of each row, or -1 where the table has no such group.</summary>
  public void Find(Vector[] keyVectors, int count, int[] groups)
  {
    if (keyVectors.Length == 0)
    {
      Array.Fill(groups, Count > 0 ? 0 : -1, 0, count);
      return;
    }
    if (singleInt64)
    {
      var v = keyVectors[0];
      for (var i = 0; i < count; ++i)
      {
        if (v.IsNull(i))
          groups[i] = nullGroup;
        else
          groups[i] = slots.Length == 0 ? -1 : slots[FindSlot(v.I64[v.IsConstant ? 0 : i])] - 1;
      }
      return;
    }
    var lookup = byteGroups.GetAlternateLookup<ReadOnlySpan<byte>>();
    for (var i = 0; i < count; ++i)
    {
      EncodeKey(keyVectors, i);
      groups[i] = lookup.TryGetValue(builder.Span, out var g) ? g : -1;
    }
  }

  /// <summary>A 64-bit hash of row i's key: rows of one group hash alike, in every table of the same key types.</summary>
  public ulong Hash(Vector[] keyVectors, int i)
  {
    if (keyVectors.Length == 0)
      return 0;
    if (singleInt64)
    {
      var v = keyVectors[0];
      return v.IsNull(i) ? SpillHash.Null : SpillHash.Mix((ulong)v.I64[v.IsConstant ? 0 : i] + 0x2545F4914F6CDD1DUL);
    }
    EncodeKey(keyVectors, i);
    return SpillHash.Bytes(builder.Span);
  }
}

/// <summary>
/// Groups rows into a table while the budget allows. Past it, the groups in the table keep
/// taking their rows, and the rows of any other group go to partitions on disk by a hash of
/// their key, with the aggregate arguments evaluated and the row's sequence number. A
/// partition is grouped later on its own, and splits again by the next bits of the hash
/// when it is still too large.
/// </summary>
/// <remarks>
/// Every row of a group is aggregated in one place and in input order, so group_concat and
/// the other order-dependent aggregates see their rows as they would in memory. The groups
/// the table holds were all seen before any spilled group, and a partition's groups carry
/// the sequence number of their first row: merged by it, the spilled groups come out in the
/// order an in-memory aggregate gives. DISTINCT and set operations use the same machinery
/// with no aggregates.
/// </remarks>
internal sealed class SpillingAggregator
{
  readonly HashAggregateOp.AggregateSpec[] specs;

  readonly QueryMemory memory;

  readonly int level;

  readonly int keyCount;

  readonly SqlType[] keyTypes;

  readonly SqlType[] spillTypes;

  readonly int[] argumentOffsets;

  readonly int[] maskColumns;

  readonly int sequenceColumn;

  readonly long groupBytes;

  readonly bool keysHaveBytes;

  readonly bool canSpill;

  /// <summary>Rows added at a time while the table grows: under a small budget, few, so the table stops near its limit.</summary>
  readonly int sliceRows;

  readonly List<long> firstSequence;

  public GroupTable Table;

  public AggregateState[] States;

  public SpillPartitions Spill;

  public bool Spilling;

  public int[] Ids = new int[DataChunk.DefaultCapacity];

  long reserved;

  long stateBytes;

  Vector[] spillRow;

  int[] selected = new int[DataChunk.DefaultCapacity];

  int[] selectedGroups = new int[DataChunk.DefaultCapacity];

  readonly Vector[][] expanded;

  readonly Vector[][] filtered;

  readonly Vector[] scratchKeys;

  readonly Vector[][] scratchArguments;

  readonly Vector[] scratchMasks;

  int[] chunkIds = new int[DataChunk.DefaultCapacity];

  int[] range = [];

  Vector[] sliceKeys;

  Vector[][] sliceArguments;

  Vector[] sliceMasks;

  Vector sliceSequence;

  /// <summary>
  /// In a parallel merge: the partition each group's key came from. A group's key is the
  /// value it was first seen with, which may differ from others of the group (by case under
  /// NOCASE, or 1.0 against 1.00): an earlier partition's row replaces it.
  /// </summary>
  List<int> keyOrigins;

  /// <summary>The partition the rows being added come from, for keyOrigins.</summary>
  public int Origin;

  public SpillingAggregator(SqlType[] keyTypes, Collation[] collations, HashAggregateOp.AggregateSpec[] specs, QueryMemory memory, int level,
      bool trackSequence, GroupTable table, AggregateState[] states)
  {
    this.specs = specs;
    this.memory = memory;
    this.level = level;
    this.keyTypes = keyTypes;
    keyCount = keyTypes.Length;
    Table = table ?? new GroupTable(keyTypes, collations);
    States = states ?? [];
    var types = new List<SqlType>(keyTypes);
    argumentOffsets = new int[specs.Length];
    maskColumns = new int[specs.Length];
    for (var a = 0; a < specs.Length; ++a)
    {
      argumentOffsets[a] = types.Count;
      types.AddRange(specs[a].Arguments.Select(x => x.Type));
    }
    for (var a = 0; a < specs.Length; ++a)
    {
      maskColumns[a] = specs[a].Filter == null ? -1 : types.Count;
      if (specs[a].Filter != null)
        types.Add(SqlType.Boolean);
    }
    sequenceColumn = types.Count;
    types.Add(SqlType.Integer);
    spillTypes = [.. types];
    keysHaveBytes = MemoryEstimate.HasBytes(keyTypes);
    groupBytes = GroupWidth(keyTypes, specs.Length);
    canSpill = keyCount > 0 && level <= SpillHash.MaxLevel;
    sliceRows = (int)Math.Clamp(memory.SpillLimit / (8 * groupBytes), 16, DataChunk.DefaultCapacity);
    firstSequence = trackSequence ? [] : null;
    expanded = new Vector[specs.Length][];
    filtered = new Vector[specs.Length][];
    scratchKeys = new Vector[keyCount];
    scratchArguments = specs.Select(s => new Vector[s.Arguments.Length]).ToArray();
    scratchMasks = new Vector[specs.Length];
  }

  /// <summary>The bytes the table holds, reserved from the budget.</summary>
  public long Reserved => reserved + stateBytes;

  // A group's key, its hash table entry and id, and its aggregate states.
  public static long GroupWidth(SqlType[] keyTypes, int aggregates) =>
      MemoryEstimate.RowBytes(keyTypes) + 56 + 24L * aggregates;

  /// <summary>Forgets the reservation without returning it: its holder now accounts for it.</summary>
  public void HandOver()
  {
    reserved = 0;
    stateBytes = 0;
  }

  /// <summary>
  /// Adds rows [0, n): their keys, each aggregate's arguments and filter (null when it has
  /// none), and their sequence numbers, which a spill writes. Ids then holds each row's
  /// group, or -1 for a spilled row.
  /// </summary>
  public void Add(Vector[] keys, Vector[][] arguments, Vector[] masks, Vector sequence, int n)
  {
    if (Ids.Length < n)
    {
      Ids = new int[n];
      chunkIds = new int[n];
      selected = new int[n];
      selectedGroups = new int[n];
    }
    if (Spilling || !canSpill || n <= sliceRows)
    {
      AddRows(keys, arguments, masks, sequence, n);
      return;
    }
    // The table grows a slice at a time, so a small budget stops it near its limit.
    if (range.Length < n)
    {
      range = new int[n];
      for (var i = 0; i < n; ++i)
        range[i] = i;
    }
    sliceKeys ??= new Vector[keyCount];
    sliceArguments ??= specs.Select(s => new Vector[s.Arguments.Length]).ToArray();
    sliceMasks ??= new Vector[specs.Length];
    for (var start = 0; start < n; start += sliceRows)
    {
      var count = Math.Min(sliceRows, n - start);
      var rows = range.AsSpan(start, count);
      for (var k = 0; k < keyCount; ++k)
        sliceKeys[k] = Slice(ref scratchKeys[k], keys[k], rows);
      for (var a = 0; a < specs.Length; ++a)
      {
        var args = arguments[a];
        for (var i = 0; i < args.Length; ++i)
          sliceArguments[a][i] = Slice(ref scratchArguments[a][i], args[i], rows);
        sliceMasks[a] = masks?[a] == null ? null : Slice(ref scratchMasks[a], masks[a], rows);
      }
      var slicedSequence = sequence == null ? null : Slice(ref sliceSequence, sequence, rows);
      AddRows(sliceKeys, sliceArguments, sliceMasks, slicedSequence, count);
      Array.Copy(Ids, 0, chunkIds, start, count);
    }
    (Ids, chunkIds) = (chunkIds, Ids);
  }

  /// <summary>Copies the rows of a vector into a scratch vector of its type.</summary>
  static Vector Slice(ref Vector scratch, Vector source, ReadOnlySpan<int> rows)
  {
    if (scratch == null || scratch.Type != source.Type)
      scratch = new Vector(source.Type, DataChunk.DefaultCapacity);
    scratch.Gather(source, rows);
    return scratch;
  }

  /// <summary>Tracks the partition each group's key came from (see keyOrigins).</summary>
  public void TrackKeyOrigins() => keyOrigins = [];

  void FixKeyOrigins(Vector[] keys, int n)
  {
    DataChunk view = null;
    for (var i = 0; i < n; ++i)
    {
      var g = Ids[i];
      if (g < 0)
        continue;
      if (g == keyOrigins.Count)
      {
        keyOrigins.Add(Origin);
        continue;
      }
      if (keyOrigins[g] <= Origin)
        continue;
      view ??= new DataChunk(keys, n);
      Table.Keys.SetRow(g, view, i);
      keyOrigins[g] = Origin;
    }
  }

  void AddRows(Vector[] keys, Vector[][] arguments, Vector[] masks, Vector sequence, int n)
  {
    if (!Spilling)
    {
      var before = Table.Count;
      Table.Assign(keys, n, Ids);
      if (keyOrigins != null)
        FixKeyOrigins(keys, n);
      if (firstSequence != null)
      {
        for (var i = 0; i < n; ++i)
        {
          if (Ids[i] == firstSequence.Count)
            firstSequence.Add(sequence.I64[i]);
        }
      }
      foreach (var s in States)
        s.EnsureGroups(Table.Count);
      Update(arguments, masks, n, true);
      ChargeGroups(before);
    }
    else
    {
      Table.Find(keys, n, Ids);
      if (keyOrigins != null)
        FixKeyOrigins(keys, n);
      Update(arguments, masks, n, false);
      SpillRows(keys, arguments, masks, sequence, n);
    }
    ChargeStates();
  }

  /// <summary>Adds the rows of a block read from a spill of this aggregator's layout.</summary>
  public void AddBlock(DataChunk block)
  {
    var keys = new Vector[keyCount];
    for (var k = 0; k < keyCount; ++k)
      keys[k] = block.Columns[k];
    var arguments = new Vector[specs.Length][];
    var masks = new Vector[specs.Length];
    for (var a = 0; a < specs.Length; ++a)
    {
      var args = arguments[a] = new Vector[specs[a].Arguments.Length];
      for (var i = 0; i < args.Length; ++i)
        args[i] = block.Columns[argumentOffsets[a] + i];
      masks[a] = maskColumns[a] < 0 ? null : block.Columns[maskColumns[a]];
    }
    Add(keys, arguments, masks, block.Columns[sequenceColumn], block.Count);
  }

  /// <summary>As HashAggregateOp's consume: rows with a group id, and that pass their aggregate's filter, update the states.</summary>
  void Update(Vector[][] arguments, Vector[] masks, int n, bool all)
  {
    for (var a = 0; a < specs.Length; ++a)
    {
      var args = arguments[a];
      var mask = masks?[a];
      if (all && mask == null)
      {
        // A constant argument is the expression's own vector: expand a copy.
        for (var i = 0; i < args.Length; ++i)
        {
          var v = args[i];
          if (!v.IsConstant)
            continue;
          var e = (expanded[a] ??= new Vector[args.Length])[i] ??= new Vector(v.Type, DataChunk.DefaultCapacity);
          e.EnsureCapacity(n);
          for (var r = 0; r < n; ++r)
            e.CopyRow(v, 0, r);
          args[i] = e;
        }
        States[a].Update(Ids, args, n);
        continue;
      }
      var count = 0;
      for (var i = 0; i < n; ++i)
      {
        if (Ids[i] < 0)
          continue;
        if (mask != null && (mask.IsNull(i) || mask.I64[mask.IsConstant ? 0 : i] == 0))
          continue;
        selected[count] = i;
        selectedGroups[count] = Ids[i];
        ++count;
      }
      if (count == 0)
        continue;
      var f = filtered[a] ??= args.Select(x => new Vector(x.Type, DataChunk.DefaultCapacity)).ToArray();
      var sel = selected.AsSpan(0, count);
      for (var i = 0; i < args.Length; ++i)
        f[i].Gather(args[i], sel);
      States[a].Update(selectedGroups, f, count);
    }
  }

  void ChargeGroups(int before)
  {
    var added = Table.Count - before;
    if (added <= 0)
      return;
    var bytes = added * groupBytes + (keysHaveBytes ? 2 * MemoryEstimate.VariableBytes(Table.Keys.Columns, before, added) : 0);
    reserved += bytes;
    if (!canSpill)
    {
      memory.ForceReserve(bytes);
      return;
    }
    if (memory.TryReserve(bytes))
      return;
    // The groups are in the table already: they stay, and the rows of new groups spill.
    memory.ForceReserve(bytes);
    Spilling = true;
  }

  /// <summary>
  /// DISTINCT sets and concatenated values grow inside the groups the table holds, which
  /// cannot spill. Their growth counts against the budget, and when it does not fit, new
  /// groups spill; when these states alone pass the limit, the statement fails cleanly.
  /// </summary>
  void ChargeStates()
  {
    if (States.Length == 0)
      return;
    long held = 0;
    foreach (var s in States)
      held += s.HeldBytes;
    if (held <= stateBytes)
      return;
    var growth = held - stateBytes;
    stateBytes = held;
    if (memory.TryReserve(growth))
      return;
    memory.ForceReserve(growth);
    if (canSpill)
      Spilling = true;
    if (memory.Limit > 0 && stateBytes > memory.Limit)
      throw memory.Exceeded();
  }

  public void Finish(ExecContext context)
  {
    foreach (var state in States)
      state.Finish(context);
    ChargeStates();
  }

  void SpillRows(Vector[] keys, Vector[][] arguments, Vector[] masks, Vector sequence, int n)
  {
    Spill ??= new SpillPartitions(memory, spillTypes, SpillHash.Fanout);
    var row = spillRow ??= new Vector[spillTypes.Length];
    Array.Copy(keys, row, keyCount);
    for (var a = 0; a < specs.Length; ++a)
    {
      Array.Copy(arguments[a], 0, row, argumentOffsets[a], arguments[a].Length);
      if (maskColumns[a] >= 0)
        row[maskColumns[a]] = masks[a];
    }
    row[sequenceColumn] = sequence;
    for (var i = 0; i < n; ++i)
    {
      if (Ids[i] >= 0)
        continue;
      Spill.Add(SpillHash.Partition(Table.Hash(keys, i), level), row, i);
    }
  }

  /// <summary>
  /// Puts the keys of groups rows of another table into this table, and gives each one's
  /// group here. They stay in memory: the partial states merged into them do not spill.
  /// </summary>
  public int[] AddKeys(GroupTable source, List<int> rows, int origin)
  {
    var targets = new int[rows.Count];
    if (rows.Count == 0)
      return targets;
    var keys = new DataChunk(keyTypes, DataChunk.DefaultCapacity);
    var ids = new int[DataChunk.DefaultCapacity];
    for (var start = 0; start < rows.Count; start += DataChunk.DefaultCapacity)
    {
      var n = Math.Min(DataChunk.DefaultCapacity, rows.Count - start);
      var sources = rows.GetRange(start, n).ToArray();
      source.Keys.Gather(sources, keys, keyCount);
      var before = Table.Count;
      Table.Assign(keys.Columns, n, ids);
      Array.Copy(ids, 0, targets, start, n);
      if (keyOrigins != null)
      {
        for (var i = 0; i < n; ++i)
        {
          if (ids[i] == keyOrigins.Count)
            keyOrigins.Add(origin);
        }
      }
      var added = Table.Count - before;
      var bytes = added * groupBytes + (keysHaveBytes ? 2 * MemoryEstimate.VariableBytes(Table.Keys.Columns, before, added) : 0);
      reserved += bytes;
      memory.ForceReserve(bytes);
    }
    foreach (var s in States)
      s.EnsureGroups(Table.Count);
    return targets;
  }

  /// <summary>Merges the states of groups rows of a partial, over disjoint input, into their groups here, as AddKeys gave them.</summary>
  public void MergeStates(AggregateState[] sourceStates, List<int> rows, int[] targets)
  {
    var sources = new int[DataChunk.DefaultCapacity];
    var into = new int[DataChunk.DefaultCapacity];
    for (var start = 0; start < rows.Count; start += DataChunk.DefaultCapacity)
    {
      var n = Math.Min(DataChunk.DefaultCapacity, rows.Count - start);
      rows.CopyTo(start, sources, 0, n);
      Array.Copy(targets, start, into, 0, n);
      for (var a = 0; a < States.Length; ++a)
        States[a].Merge(sourceStates[a], sources, into, n);
    }
  }

  /// <summary>Writes the table's groups as result rows: keys, aggregate results, then each group's first sequence number.</summary>
  public void WriteResults(SpillWriter writer, SpillStream stream, SqlType[] resultTypes)
  {
    var width = resultTypes.Length - 1;
    var chunk = new DataChunk(resultTypes, writer.BlockRows);
    for (var start = 0; start < Table.Count; start += writer.BlockRows)
    {
      var n = Math.Min(writer.BlockRows, Table.Count - start);
      RunMerger.ResetNulls(chunk);
      var sequences = chunk.Columns[width].I64;
      for (var r = 0; r < n; ++r)
      {
        var g = start + r;
        if (keyCount > 0)
          Table.Keys.CopyRowTo(g, chunk, r);
        for (var a = 0; a < States.Length; ++a)
        {
          var v = States[a].Result(g);
          chunk.Columns[keyCount + a].Set(r, in v);
        }
        sequences[r] = firstSequence == null ? 0 : firstSequence[g];
      }
      chunk.Count = n;
      writer.Write(stream, chunk.Columns, null, 0, n);
    }
  }

  /// <summary>Returns the table's reservation and drops it.</summary>
  public void Release()
  {
    memory.Release(reserved + stateBytes);
    reserved = 0;
    stateBytes = 0;
    Table = null;
    States = null;
  }

  /// <summary>
  /// Groups every partition of a spill an aggregator at level wrote, each with a new
  /// aggregator one level deeper, into result runs sorted by first sequence number; a
  /// partition that spills again is drained the same way. Disposes the spill.
  /// </summary>
  public static void Drain(SpillPartitions spill, int level, Func<int, SpillingAggregator> create, SpillWriter results, SqlType[] resultTypes,
      List<SpillStream> streams, ExecContext context)
  {
    try
    {
      spill.Finish();
      for (var p = 0; p < spill.Count; ++p)
      {
        if (spill.Streams[p].Rows == 0)
          continue;
        context.CheckCancellation();
        var aggregator = create(level + 1);
        foreach (var block in spill.Read(p))
          aggregator.AddBlock(block);
        aggregator.Finish(context);
        var stream = results.NewStream();
        aggregator.WriteResults(results, stream, resultTypes);
        streams.Add(stream);
        var sub = aggregator.Spill;
        aggregator.Release();
        if (sub != null)
          Drain(sub, level + 1, create, results, resultTypes, streams, context);
      }
    }
    finally
    {
      spill.Dispose();
    }
  }

  /// <summary>Merges result runs by their first sequence numbers, the last column: the in-memory order of their groups.</summary>
  public static MergedOutput MergeBySequence(SpillWriter writer, List<SpillStream> streams, SqlType[] types, QueryMemory memory, ExecContext context)
  {
    var order = new SequenceOrder(types.Length);
    var sources = streams.Select(s => (MergeSource)new StreamSource(writer, s)).ToList();
    sources = RunMerger.Reduce(sources, order, writer, RunMerger.FanIn(memory, writer), context);
    return new MergedOutput(new RunMerger(sources, order), types.Length, types, writer);
  }

  /// <summary>The distinct rows of a spill, each partition deduplicated, in first-seen order.</summary>
  public static MergedOutput DrainDistinct(SpillPartitions spill, int level, SqlType[] types, Collation[] collations, QueryMemory memory, ExecContext context)
  {
    SqlType[] resultTypes = [.. types, SqlType.Integer];
    var writer = new SpillWriter(memory, resultTypes);
    var streams = new List<SpillStream>();
    Drain(spill, level, l => new SpillingAggregator(types, collations, [], memory, l, true, null, null), writer, resultTypes, streams, context);
    return MergeBySequence(writer, streams, types, memory, context);
  }

  /// <summary>Numbers rows [0, n) from first into a vector, for the spilled rows' sequence.</summary>
  public static Vector Sequence(ref Vector vector, long first, int n)
  {
    vector ??= new Vector(SqlType.Integer, DataChunk.DefaultCapacity);
    vector.EnsureCapacity(n);
    var values = vector.I64;
    for (var i = 0; i < n; ++i)
      values[i] = first + i;
    return vector;
  }
}

/// <summary>Runs written by several writers, returned one after another as chunks of their first columns.</summary>
internal sealed class StreamsOutput(List<(SpillWriter Writer, SpillStream Stream)> streams, int width, IDisposable owned) : IDisposable
{
  int stream;

  int block;

  readonly DataChunk view = new(new Vector[width], 0);

  public DataChunk Next(ExecContext context)
  {
    while (stream < streams.Count)
    {
      var (writer, s) = streams[stream];
      if (block < s.Blocks.Count)
      {
        context.CheckCancellation();
        var chunk = writer.Read(s, block++);
        if (chunk.Count == 0)
          continue;
        Array.Copy(chunk.Columns, view.Columns, width);
        view.Count = chunk.Count;
        return view;
      }
      ++stream;
      block = 0;
    }
    return null;
  }

  public void Dispose() => owned?.Dispose();
}

/// <summary>The hash aggregate under a memory limit: groups that do not fit spill by partition.</summary>
internal sealed partial class HashAggregateOp
{
  /// <summary>The rows of groups that did not fit, from the last consume.</summary>
  SpillPartitions spill;

  /// <summary>The spilled groups, aggregated and merged in first-seen order, after the groups in memory.</summary>
  MergedOutput spilledOutput;

  QueryMemory chargedMemory;

  long charged;

  Vector sequenceVector;

  /// <summary>The output row and its first sequence number: the layout of spilled results.</summary>
  public SqlType[] ResultTypes => [.. Types, SqlType.Integer];

  public SpillingAggregator NewAggregator(QueryMemory memory, int level, bool trackSequence, GroupTable table = null, AggregateState[] states = null) =>
      new(groupTypes, groupCollations, aggregates, memory, level, trackSequence, table ?? NewGroupTable(), states ?? NewStates());

  void ResetSpill()
  {
    spilledOutput?.Dispose();
    spilledOutput = null;
    spill?.Dispose();
    spill = null;
    chargedMemory?.Release(charged);
    chargedMemory = null;
    charged = 0;
  }

  /// <summary>Consume under a budget: the groups that fit stay in the table, the rows of the others spill.</summary>
  void ConsumeBudgeted(ExecContext context, QueryMemory memory)
  {
    var aggregator = NewAggregator(memory, 0, false, groups, states);
    try
    {
      AddInput(context, aggregator);
      aggregator.Finish(context);
      aggregator.Spill?.Finish();
    }
    catch
    {
      aggregator.Spill?.Dispose();
      aggregator.Release();
      throw;
    }
    spill = aggregator.Spill;
    chargedMemory = memory;
    charged = aggregator.Reserved;
    aggregator.HandOver();
  }

  void AddInput(ExecContext context, SpillingAggregator aggregator)
  {
    var keyVectors = new Vector[groupBy.Length];
    var argumentVectors = aggregates.Select(a => new Vector[a.Arguments.Length]).ToArray();
    var masks = new Vector[aggregates.Length];
    if (ungrouped)
    {
      groups.Assign(keyVectors, 0, aggregator.Ids);
      foreach (var s in states)
        s.EnsureGroups(1);
    }
    long rows = 0;
    DataChunk chunk;
    while ((chunk = input.Next(context)) != null)
    {
      var n = chunk.Count;
      if (n == 0)
        continue;
      for (var k = 0; k < groupBy.Length; ++k)
        keyVectors[k] = groupBy[k].Evaluate(chunk, context);
      for (var a = 0; a < aggregates.Length; ++a)
      {
        masks[a] = aggregates[a].Evaluate(chunk, context, argumentVectors[a]);
      }
      aggregator.Add(keyVectors, argumentVectors, masks, SpillingAggregator.Sequence(ref sequenceVector, rows, n), n);
      rows += n;
    }
  }

  /// <summary>After the groups in memory: the spilled partitions aggregated one by one, merged in first-seen order.</summary>
  DataChunk NextSpilled(ExecContext context)
  {
    if (spilledOutput == null)
    {
      var memory = context.Memory;
      // The groups in memory are all out: their memory goes to the partitions.
      groups = NewGroupTable();
      states = null;
      position = 0;
      chargedMemory?.Release(charged);
      chargedMemory = null;
      charged = 0;
      var resultTypes = ResultTypes;
      var writer = new SpillWriter(memory, resultTypes);
      var streams = new List<SpillStream>();
      var partitions = spill;
      spill = null;
      SpillingAggregator.Drain(partitions, 0, level => NewAggregator(memory, level, true), writer, resultTypes, streams, context);
      spilledOutput = SpillingAggregator.MergeBySequence(writer, streams, Types, memory, context);
    }
    return spilledOutput.Next(context);
  }
}

/// <summary>Merges parallel partials of which some spilled.</summary>
internal sealed partial class ParallelAggregateOp
{
  StreamsOutput spilledTail;

  QueryMemory resultMemory;
  long resultBytes;

  static void ReleasePartials(QueryMemory memory, HashAggregateOp.Partial[] partials)
  {
    long bytes = 0;
    foreach (var partial in partials)
    {
      if (partial == null)
        continue;
      partial.Spill?.Dispose();
      bytes += partial.Reserved;
    }
    memory.Release(bytes);
  }

  // A key can occur in every partition. Only the merged table survives,
  // including its in-memory floor when the other groups went to disk.
  void ChargeResults(QueryMemory memory)
  {
    long bytes = 0;
    long stateBytes = 0;
    foreach (var (groups, states) in results)
    {
      if (!serial.Ungrouped)
      {
        var keys = groups.Keys;
        bytes += groups.Count * SpillingAggregator.GroupWidth(keys.Types, states.Length);
        if (MemoryEstimate.HasBytes(keys.Types))
          bytes += 2 * MemoryEstimate.VariableBytes(keys.Columns, 0, groups.Count);
      }
      foreach (var state in states)
        stateBytes += state.HeldBytes;
    }
    // Each partition's DISTINCT set may fit while their union does not.
    // As in ChargeStates, the retained states themselves cannot spill.
    if (memory.Limit > 0 && stateBytes > memory.Limit)
    {
      Close();
      throw memory.Exceeded();
    }
    resultMemory = memory;
    resultBytes = bytes + stateBytes;
    memory.ForceReserve(resultBytes);
  }

  void ReleaseResults()
  {
    spilledTail?.Dispose();
    spilledTail = null;
    resultMemory?.Release(resultBytes);
    resultMemory = null;
    resultBytes = 0;
  }

  /// <summary>
  /// Merges partials of which some spilled rows to disk. The spills' partitions are the
  /// merge's buckets. A bucket first puts every group the partials hold in its table, so a
  /// group's in-memory states and spilled rows meet there; then it takes each partition's
  /// part in partition order, its states, then its spilled rows, so each group combines its
  /// input in the order of the scan. Groups only spilled rows hold may spill again when the
  /// bucket has no room, and come out after the buckets' tables.
  /// </summary>
  List<(GroupTable, AggregateState[])> MergeSpilled(ExecContext context, HashAggregateOp.Partial[] partials, int workers)
  {
    var memory = context.Memory;
    const int buckets = SpillHash.Fanout;
    var members = new List<int>[partials.Length][];
    ParallelScan.ForEach(workers, partials.Length, p =>
    {
      var groups = partials[p].Groups;
      var lists = new List<int>[buckets];
      for (var b = 0; b < buckets; ++b)
        lists[b] = [];
      var keys = groups.Keys.Columns;
      for (var g = 0; g < groups.Count; ++g)
        lists[SpillHash.Partition(groups.Hash(keys, g), 0)].Add(g);
      members[p] = lists;
    });
    // Aggregators are made on this thread, as the serial merge makes its tables.
    var aggregators = Enumerable.Range(0, buckets).Select(_ => serial.NewAggregator(memory, 1, false)).ToArray();
    var resultTypes = serial.ResultTypes;
    var writers = new SpillWriter[buckets];
    var streams = new List<SpillStream>[buckets];
    try
    {
      ParallelScan.ForEach(workers, buckets, b =>
      {
        var aggregator = aggregators[b];
        aggregator.TrackKeyOrigins();
        var targets = new int[partials.Length][];
        for (var p = 0; p < partials.Length; ++p)
          targets[p] = aggregator.AddKeys(partials[p].Groups, members[p][b], p);
        for (var p = 0; p < partials.Length; ++p)
        {
          aggregator.MergeStates(partials[p].States, members[p][b], targets[p]);
          if (partials[p].Spill == null)
            continue;
          aggregator.Origin = p;
          foreach (var block in partials[p].Spill.Read(b))
            aggregator.AddBlock(block);
        }
        if (aggregator.Spill == null)
          return;
        var sub = aggregator.Spill;
        aggregator.Spill = null;
        writers[b] = new SpillWriter(memory, resultTypes);
        streams[b] = [];
        SpillingAggregator.Drain(sub, 1, level => serial.NewAggregator(memory, level, true), writers[b], resultTypes, streams[b], context);
      });
      var tail = new List<(SpillWriter, SpillStream)>();
      var owned = new Disposables();
      for (var b = 0; b < buckets; ++b)
      {
        if (writers[b] == null)
          continue;
        owned.Add(writers[b]);
        foreach (var s in streams[b])
          tail.Add((writers[b], s));
      }
      if (tail.Count > 0)
        spilledTail = new StreamsOutput(tail, serial.Types.Length, owned);
      else
        owned.Dispose();
      return aggregators.Select(a => (a.Table, a.States)).ToList();
    }
    catch
    {
      foreach (var writer in writers)
        writer?.Dispose();
      throw;
    }
    finally
    {
      foreach (var aggregator in aggregators)
      {
        aggregator.Spill?.Dispose();
        aggregator.Release();
      }
    }
  }
}

/// <summary>DISTINCT under a memory limit.</summary>
internal sealed partial class DistinctOp
{
  SpillingAggregator distinct;

  MergedOutput spilledOutput;

  Vector sequenceVector;

  long sequence;

  void ResetSpill()
  {
    spilledOutput?.Dispose();
    spilledOutput = null;
    if (distinct != null)
    {
      distinct.Spill?.Dispose();
      distinct.Release();
      distinct = null;
    }
    sequence = 0;
  }

  /// <summary>
  /// Next under a budget: first occurrences stream out while the seen rows fit; past the
  /// budget, rows the table has not seen spill with their sequence numbers, and after the
  /// input their partitions are deduplicated and merged back in first-seen order.
  /// </summary>
  DataChunk NextBudgeted(ExecContext context, QueryMemory memory)
  {
    if (spilledOutput != null)
      return spilledOutput.Next(context);
    distinct ??= new SpillingAggregator(Types, collations, [], memory, 0, false, seen, []);
    while (true)
    {
      var chunk = input.Next(context);
      if (chunk == null)
      {
        if (distinct.Spill == null)
          return null;
        var partitions = distinct.Spill;
        distinct.Spill = null;
        // All resident keys have been emitted. The remaining partitions
        // contain only new keys and can use the input and table's budget.
        Close();
        spilledOutput = SpillingAggregator.DrainDistinct(partitions, 0, Types, collations, memory, context);
        return spilledOutput.Next(context);
      }
      var n = chunk.Count;
      if (n == 0)
        continue;
      if (distinct.Spilling)
      {
        distinct.Add(chunk.Columns, [], null, SpillingAggregator.Sequence(ref sequenceVector, sequence, n), n);
        sequence += n;
        continue;
      }
      var before = seen.Count;
      distinct.Add(chunk.Columns, [], null, SpillingAggregator.Sequence(ref sequenceVector, sequence, n), n);
      sequence += n;
      if (seen.Count == before)
        continue;
      return FirstOccurrences(chunk, distinct.Ids, before);
    }
  }
}

/// <summary>UNION, INTERSECT and EXCEPT under a memory limit.</summary>
internal sealed partial class SetOperationOp
{
  SpillingAggregator distinct;

  /// <summary>The right side of INTERSECT or EXCEPT, partitioned on disk when it did not fit.</summary>
  SpillPartitions rightSpill;

  MergedOutput spilledOutput;

  QueryMemory rightMemory;

  long rightReserved;

  Vector sequenceVector;

  long sequence;

  DataChunk filteredRows;

  GroupTable hasher;

  SqlType[] LeftSpillTypes => [.. Types, SqlType.Integer];

  bool Membership => op is Parsing.CompoundOperator.Intersect or Parsing.CompoundOperator.Except;

  void ResetSpill()
  {
    spilledOutput?.Dispose();
    spilledOutput = null;
    rightSpill?.Dispose();
    rightSpill = null;
    rightMemory?.Release(rightReserved);
    rightMemory = null;
    rightReserved = 0;
    if (distinct != null)
    {
      distinct.Spill?.Dispose();
      distinct.Release();
      distinct = null;
    }
    sequence = 0;
  }

  long SetBytes(GroupTable table, int before) =>
      (table.Count - before) * (MemoryEstimate.RowBytes(Types) + 56) +
      2 * MemoryEstimate.VariableBytes(table.Keys.Columns, before, table.Count - before);

  /// <summary>
  /// Open under a budget. The right side of INTERSECT or EXCEPT is read into a set while it
  /// fits; past the budget, it goes to partitions on disk, and the left side follows it in Next.
  /// </summary>
  void OpenBudgeted(ExecContext context, QueryMemory memory)
  {
    distinct = new SpillingAggregator(Types, collations, [], memory, 0, false, seen, []);
    hasher ??= new GroupTable(Types, collations);
    if (!Membership)
      return;
    rightRows ??= new GroupTable(Types, collations);
    rightRows.Clear();
    rightMemory = memory;
    OpenRight(context);
    DataChunk chunk;
    while ((chunk = right.Next(context)) != null)
    {
      var n = chunk.Count;
      if (n == 0)
        continue;
      if (rightSpill != null)
      {
        for (var i = 0; i < n; ++i)
          rightSpill.Add(SpillHash.Partition(hasher.Hash(chunk.Columns, i), 0), chunk.Columns, i);
        continue;
      }
      if (groups.Length < n)
        groups = new int[n];
      var before = rightRows.Count;
      rightRows.Assign(chunk.Columns, n, groups);
      var bytes = SetBytes(rightRows, before);
      if (memory.TryReserve(bytes))
      {
        rightReserved += bytes;
        continue;
      }
      // The right side does not fit: its distinct rows so far, and the rest, go to partitions.
      rightSpill = new SpillPartitions(memory, Types, SpillHash.Fanout);
      var keys = rightRows.Keys.Columns;
      for (var g = 0; g < rightRows.Count; ++g)
        rightSpill.Add(SpillHash.Partition(hasher.Hash(keys, g), 0), keys, g);
      rightRows = new GroupTable(Types, collations);
      memory.Release(rightReserved);
      rightReserved = 0;
    }
    CloseRight();
    rightSpill?.Finish();
  }

  void ProbeRight(GroupTable set, Vector[] columns, int n)
  {
    if (membership.Length < n)
      membership = new int[Math.Max(n, DataChunk.DefaultCapacity)];
    set.Find(columns, n, membership);
  }

  /// <summary>Keeps the rows that pass the membership test, with their sequence numbers; returns their count.</summary>
  int Qualifying(GroupTable set, Vector[] columns, Vector sequences, long firstSequence, int n)
  {
    ProbeRight(set, columns, n);
    var keep = op == Parsing.CompoundOperator.Intersect;
    var count = 0;
    for (var i = 0; i < n; ++i)
      if ((membership[i] >= 0) == keep)
        membership[count++] = i;
    if (count == 0)
      return 0;
    filteredRows ??= new DataChunk(LeftSpillTypes);
    var sel = membership.AsSpan(0, count);
    for (var c = 0; c < Types.Length; ++c)
      filteredRows.Columns[c].Gather(columns[c], sel);
    var target = filteredRows.Columns[Types.Length];
    target.EnsureCapacity(sel.Length);
    for (var j = 0; j < sel.Length; ++j)
      target.I64[j] = sequences != null ? sequences.I64[sel[j]] : firstSequence + sel[j];
    filteredRows.Count = sel.Length;
    return sel.Length;
  }

  DataChunk NextBudgeted(ExecContext context, QueryMemory memory)
  {
    if (spilledOutput != null)
      return spilledOutput.Next(context);
    if (rightSpill != null)
    {
      spilledOutput = Grace(context, memory);
      return spilledOutput.Next(context);
    }
    while (true)
    {
      var chunk = NextInput(context);
      if (chunk == null)
      {
        if (distinct.Spill == null)
          return null;
        var partitions = distinct.Spill;
        distinct.Spill = null;
        spilledOutput = SpillingAggregator.DrainDistinct(partitions, 0, Types, collations, memory, context);
        return spilledOutput.Next(context);
      }
      var n = chunk.Count;
      if (n == 0)
        continue;
      // INTERSECT and EXCEPT keep only the rows that pass, before deduplicating: whether a row
      // passes depends on its value alone, so this keeps the first occurrence of each, and the
      // rows that spill pass already.
      var columns = chunk.Columns;
      var count = n;
      Vector sequences;
      if (Membership)
      {
        count = Qualifying(rightRows, chunk.Columns, null, sequence, n);
        sequence += n;
        if (count == 0)
          continue;
        columns = filteredRows.Columns[..Types.Length];
        sequences = filteredRows.Columns[Types.Length];
      }
      else
      {
        sequences = SpillingAggregator.Sequence(ref sequenceVector, sequence, n);
        sequence += n;
      }
      if (distinct.Spilling)
      {
        distinct.Add(columns, [], null, sequences, count);
        continue;
      }
      var before = seen.Count;
      distinct.Add(columns, [], null, sequences, count);
      if (seen.Count == before)
        continue;
      var ids = distinct.Ids;
      var selection = new List<int>();
      var nextNew = before;
      for (var i = 0; i < count; ++i)
      {
        if (ids[i] != nextNew)
          continue;
        ++nextNew;
        selection.Add(i);
      }
      output ??= NewChunk(Types);
      var sel = selection.ToArray();
      for (var c = 0; c < Types.Length; ++c)
        output.Columns[c].Gather(columns[c], sel);
      output.Count = sel.Length;
      return output;
    }
  }

  /// <summary>
  /// INTERSECT or EXCEPT whose right side spilled: the left rows follow it into partitions
  /// with their sequence numbers; each partition then reads its right rows into a set and
  /// keeps the distinct left rows that pass, and the partitions' rows merge back in
  /// first-seen order.
  /// </summary>
  MergedOutput Grace(ExecContext context, QueryMemory memory)
  {
    var leftTypes = LeftSpillTypes;
    var leftSpill = new SpillPartitions(memory, leftTypes, SpillHash.Fanout);
    var resultTypes = leftTypes;
    var writer = new SpillWriter(memory, resultTypes);
    var streams = new List<SpillStream>();
    try
    {
      var row = new Vector[leftTypes.Length];
      DataChunk chunk;
      while ((chunk = left.Next(context)) != null)
      {
        var n = chunk.Count;
        if (n == 0)
          continue;
        Array.Copy(chunk.Columns, row, Types.Length);
        row[Types.Length] = SpillingAggregator.Sequence(ref sequenceVector, sequence, n);
        for (var i = 0; i < n; ++i)
          leftSpill.Add(SpillHash.Partition(hasher.Hash(chunk.Columns, i), 0), row, i);
        sequence += n;
      }
      CloseLeft();
      leftSpill.Finish();
      for (var p = 0; p < leftSpill.Count; ++p)
      {
        if (leftSpill.Streams[p].Rows > 0)
          GracePartition(rightSpill, p, leftSpill, p, 1, writer, streams, memory, context);
      }
    }
    finally
    {
      leftSpill.Dispose();
      rightSpill.Dispose();
      rightSpill = null;
    }
    return SpillingAggregator.MergeBySequence(writer, streams, Types, memory, context);
  }

  void GracePartition(SpillPartitions rights, int rp, SpillPartitions lefts, int lp, int level, SpillWriter writer, List<SpillStream> streams,
      QueryMemory memory, ExecContext context)
  {
    context.CheckCancellation();
    var set = new GroupTable(Types, collations);
    long reserved = 0;
    var fits = true;
    var ids = new int[DataChunk.DefaultCapacity];
    if (rights.Streams[rp].Rows > 0)
    {
      foreach (var block in rights.Read(rp))
      {
        var n = block.Count;
        if (ids.Length < n)
          ids = new int[n];
        var before = set.Count;
        set.Assign(block.Columns, n, ids);
        var bytes = SetBytes(set, before);
        if (level > SpillHash.MaxLevel)
          memory.ForceReserve(bytes);
        else if (!memory.TryReserve(bytes))
        {
          fits = false;
          break;
        }
        reserved += bytes;
      }
    }
    if (!fits)
    {
      // This partition's right rows do not fit: split both sides by the next bits.
      memory.Release(reserved);
      var subRights = new SpillPartitions(memory, Types, SpillHash.Fanout);
      var subLefts = new SpillPartitions(memory, lefts.Types, SpillHash.Fanout);
      try
      {
        foreach (var block in rights.Read(rp))
        {
          for (var i = 0; i < block.Count; ++i)
            subRights.Add(SpillHash.Partition(hasher.Hash(block.Columns, i), level), block.Columns, i);
        }
        foreach (var block in lefts.Read(lp))
        {
          var keys = block.Columns[..Types.Length];
          for (var i = 0; i < block.Count; ++i)
            subLefts.Add(SpillHash.Partition(hasher.Hash(keys, i), level), block.Columns, i);
        }
        subRights.Finish();
        subLefts.Finish();
        for (var q = 0; q < SpillHash.Fanout; ++q)
        {
          if (subLefts.Streams[q].Rows > 0)
            GracePartition(subRights, q, subLefts, q, level + 1, writer, streams, memory, context);
        }
      }
      finally
      {
        subRights.Dispose();
        subLefts.Dispose();
      }
      return;
    }
    // The distinct left rows that pass, by first-seen sequence; they may spill again.
    var aggregator = new SpillingAggregator(Types, collations, [], memory, level, true, null, null);
    foreach (var block in lefts.Read(lp))
    {
      var columns = block.Columns[..Types.Length];
      var count = Qualifying(set, columns, block.Columns[Types.Length], 0, block.Count);
      if (count > 0)
        aggregator.Add(filteredRows.Columns[..Types.Length], [], null, filteredRows.Columns[Types.Length], count);
    }
    memory.Release(reserved);
    var stream = writer.NewStream();
    aggregator.WriteResults(writer, stream, LeftSpillTypes);
    streams.Add(stream);
    var sub = aggregator.Spill;
    aggregator.Release();
    if (sub != null)
      SpillingAggregator.Drain(sub, level, l => new SpillingAggregator(Types, collations, [], memory, l, true, null, null), writer, LeftSpillTypes, streams, context);
  }
}
