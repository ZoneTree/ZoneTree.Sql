using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// The hash join under a memory limit: a build side that outgrows its budget turns the join
/// into a grace hash join, which partitions both sides to disk by a hash of the key.
/// </summary>
/// <remarks>
/// Probing produces at most a chunk of pairs at a time, so a key with millions of matches
/// streams instead of queuing. While the build side fits, the output is the in-memory join's,
/// row for row. After a spill, each partition joins on its own: its build rows are read into
/// a table, then its probe rows stream past it. A partition still too large splits by the
/// next bits of the hash; one that cannot split (a single key) joins block by block: as many
/// build rows as fit, each block against every probe row, with the probe rows' matches kept in
/// a bitmap for outer joins. Rows with a NULL key never match and come out as unmatched for
/// outer joins. Every join kind, and residual conditions, behave as in memory; the order of
/// the output follows the partitions.
/// </remarks>
internal sealed partial class HashJoinOp
{
  // One cursor and one set of scratch buffers serve the in-memory table
  // and every partition or block of a spilled join, one at a time.
  Prober prober;

  GraceJoin grace;

  UnmatchedRows unmatched;

  bool cachedBuild;

  SqlType[] BuildTypes => [.. right.Types, .. rightKeys.Select(k => k.Type)];

  SqlType[] ProbeTypes => [.. left.Types, .. leftKeys.Select(k => k.Type)];

  internal void ReleaseBuild()
  {
    if (owned?.Memory == null)
      return;
    owned.Memory.Release(owned.Charged);
    owned = null;
    cachedBuild = false;
  }

  /// <summary>A hash of row's key that picks its partition, or false when the key holds a NULL and matches nothing.</summary>
  bool KeyHash(Vector[] keys, int row, out ulong hash)
  {
    if (singleInt64)
    {
      var v = keys[0];
      hash = v.IsNull(row) ? 0 : SpillHash.Mix((ulong)v.I64[v.IsConstant ? 0 : row] + 0x2545F4914F6CDD1DUL);
      return !v.IsNull(row);
    }
    if (!EncodeKey(keys, row))
    {
      hash = 0;
      return false;
    }
    hash = SpillHash.Bytes(builder.Span);
    return true;
  }

  /// <summary>Links rows newest first and returns the encoded bytes copied for new dictionary keys.</summary>
  long Chain(Table table, Vector[] keys, int start, int n)
  {
    long encoded = 0;
    if (table.Next.Length < table.Rows.Count)
      Array.Resize(ref table.Next, Math.Max(table.Rows.Count, table.Next.Length * 2));
    var next = table.Next;
    var longHeads = table.LongHeads;
    var lookup = table.ByteHeads.GetAlternateLookup<ReadOnlySpan<byte>>();
    for (var r = 0; r < n; ++r)
    {
      var row = start + r;
      next[row] = -1;
      if (singleInt64)
      {
        var v = keys[0];
        if (v.IsNull(r))
          continue;
        var key = v.I64[v.IsConstant ? 0 : r];
        if (longHeads.TryGetValue(key, out var head))
          next[row] = head;
        longHeads[key] = row;
        continue;
      }
      if (!EncodeKey(keys, r))
        continue;
      if (lookup.TryGetValue(builder.Span, out var h))
        next[row] = h;
      else
        encoded += builder.Length;
      lookup[builder.Span] = row;
    }
    return encoded;
  }

  static Table NewTable(SqlType[] types) => new()
  {
    Rows = new ColumnStore(types),
    LongHeads = [],
    ByteHeads = new(ByteKeyComparer.Instance),
    Next = [],
  };

  /// <summary>
  /// Probes a table with left rows a chunk of pairs at a time: per left chunk, its pairs in
  /// row order and chain order, then its unmatched rows for LEFT and FULL joins.
  /// With a bitmap, matches are marked there by probe row ordinal instead, and
  /// unmatched rows are left to the caller.
  /// </summary>
  sealed class Prober
  {
    readonly HashJoinOp op;

    Table table;

    bool[] rightMatched;

    Func<DataChunk> blocks;

    bool[] bitmap;

    readonly bool outerLeft;

    readonly int[] pairLeft = new int[DataChunk.DefaultCapacity];

    readonly int[] pairRight = new int[DataChunk.DefaultCapacity];

    readonly Vector[] keys;

    DataChunk chunk;

    int n;

    int probeRow;

    // A nonnegative index resumes a chain that crossed a batch boundary.
    int nextMatch;

    int unmatchedCursor;

    bool[] leftMatched = [];

    long ordinal;

    public Prober(HashJoinOp op)
    {
      this.op = op;
      outerLeft = op.kind is Parsing.JoinKind.Left or Parsing.JoinKind.Full;
      keys = new Vector[op.leftKeys.Length];
    }

    public void Start(Table table, bool[] rightMatched, Func<DataChunk> blocks, bool[] bitmap)
    {
      this.table = table;
      this.rightMatched = rightMatched;
      this.blocks = blocks;
      this.bitmap = bitmap;
      ordinal = 0;
    }

    public void Clear()
    {
      if (table == null)
        return;
      table = null;
      rightMatched = null;
      blocks = null;
      bitmap = null;
      chunk = null;
      Array.Clear(keys);
    }

    int FillPairs(int target)
    {
      var next = table.Next;
      var longKey = op.singleInt64 ? keys[0] : null;
      var heads = table.LongHeads;
      var lookup = longKey == null ? table.ByteHeads.GetAlternateLookup<ReadOnlySpan<byte>>() : default;
      var count = 0;
      var match = nextMatch;
      var rows = n;
      for (var row = probeRow; row < rows; ++row)
      {
        if (match < 0)
        {
          int head;
          if (longKey != null)
          {
            if (longKey.IsNull(row) || !heads.TryGetValue(longKey.I64[longKey.IsConstant ? 0 : row], out head))
              continue;
          }
          else if (!op.EncodeKey(keys, row) || !lookup.TryGetValue(op.builder.Span, out head))
            continue;
          match = head;
        }
        do
        {
          pairLeft[count] = row;
          pairRight[count] = match;
          match = next[match];
          if (++count == target)
          {
            probeRow = match < 0 ? row + 1 : row;
            nextMatch = match;
            return count;
          }
        } while (match >= 0);
      }
      probeRow = rows;
      return count;
    }

    public DataChunk Next(ExecContext context)
    {
      if (table == null)
        return null;
      var target = op.Target;
      while (true)
      {
        if (chunk == null)
        {
          chunk = blocks == null ? op.left.Next(context) : blocks();
          if (chunk == null)
          {
            Clear();
            return null;
          }
          n = chunk.Count;
          if (n == 0)
          {
            chunk = null;
            continue;
          }
          for (var k = 0; k < keys.Length; ++k)
            keys[k] = blocks == null ? op.leftKeys[k].Evaluate(chunk, context) : chunk.Columns[op.leftWidth + k];
          probeRow = 0;
          nextMatch = -1;
          unmatchedCursor = 0;
          if (outerLeft && bitmap == null)
          {
            if (leftMatched.Length < n)
              leftMatched = new bool[Math.Max(n, DataChunk.DefaultCapacity)];
            else
              Array.Clear(leftMatched, 0, n);
          }
        }
        if (probeRow < n)
        {
          var count = FillPairs(target);
          if (count > 0)
          {
            var output = Emit(count, context);
            if (output != null)
              return output;
          }
          continue;
        }
        if (outerLeft && bitmap == null)
        {
          var output = Unmatched();
          if (output != null)
            return output;
        }
        ordinal += n;
        chunk = null;
      }
    }

    void Mark(int p)
    {
      if (outerLeft)
      {
        if (bitmap != null)
          bitmap[ordinal + pairLeft[p]] = true;
        else
          leftMatched[pairLeft[p]] = true;
      }
      if (rightMatched != null)
        rightMatched[pairRight[p]] = true;
    }

    DataChunk Emit(int count, ExecContext context)
    {
      context.CheckCancellation();
      var c = op.PrepareOutput(count);
      GatherMatches(op.left, chunk.Columns, pairLeft.AsSpan(0, count), c, 0);
      GatherMatches(op.right, table.Rows.Columns, pairRight.AsSpan(0, count), c, op.leftWidth, op.buildColumns);
      c.Count = count;
      if (op.residual == null)
      {
        if (outerLeft || rightMatched != null)
          for (var p = 0; p < count; ++p)
            Mark(p);
        return c;
      }
      var mask = op.residual.Evaluate(c, context);
      var kept = 0;
      for (var p = 0; p < count; ++p)
      {
        if (!mask.IsNull(p) && mask.I64[mask.IsConstant ? 0 : p] != 0)
        {
          Mark(p);
          pairLeft[kept++] = p;
        }
      }
      if (kept == 0)
        return null;
      if (kept == count)
        return c;
      // These indices are increasing. Compact into the consumed prefix,
      // reusing the probe positions once their matches have been marked.
      var selection = pairLeft.AsSpan(0, kept);
      foreach (var column in c.Columns)
      {
        var hadNulls = column.HasNulls;
        column.Gather(column, selection);
        if (hadNulls && !column.HasNulls)
          Array.Clear(column.Nulls, kept, count - kept);
      }
      c.Count = kept;
      return c;
    }

    DataChunk Unmatched()
    {
      DataChunk c = null;
      var leftWidth = op.leftWidth;
      var target = Math.Min(op.Target, n - unmatchedCursor);
      var k = 0;
      while (unmatchedCursor < n && k < target)
      {
        var row = unmatchedCursor++;
        if (leftMatched[row])
          continue;
        c ??= op.PrepareOutput(target);
        for (var col = 0; col < leftWidth; ++col)
          c.Columns[col].CopyRow(chunk.Columns[col], row, k);
        for (var col = leftWidth; col < op.Types.Length; ++col)
          c.Columns[col].SetNull(k);
        ++k;
      }
      if (k == 0)
        return null;
      c.Count = k;
      return c;
    }
  }

  /// <summary>Rows of one side with no match, NULL-extended on the other, a chunk at a time.</summary>
  sealed class UnmatchedRows
  {
    readonly HashJoinOp op;

    readonly bool rightSide;

    readonly bool[] matched;

    readonly Func<DataChunk> blocks;

    Vector[] columns;

    int count;

    int cursor;

    long ordinal;

    /// <summary>The unmatched rows of a right table, by matched[row].</summary>
    public UnmatchedRows(HashJoinOp op, ColumnStore rows, bool[] matched)
    {
      this.op = op;
      this.matched = matched;
      rightSide = true;
      columns = rows.Columns;
      count = rows.Count;
    }

    /// <summary>
    /// The unmatched rows of a stream of blocks, left rows when leftSide, else right rows: by
    /// matched[ordinal] over the stream's rows, or every row when matched is null.
    /// </summary>
    public UnmatchedRows(HashJoinOp op, Func<DataChunk> blocks, bool[] matched, bool leftSide)
    {
      this.op = op;
      this.blocks = blocks;
      this.matched = matched;
      rightSide = !leftSide;
    }

    public DataChunk Next()
    {
      DataChunk output = null;
      var target = op.Target;
      var leftWidth = op.leftWidth;
      var rightWidth = op.right.Types.Length;
      var k = 0;
      while (k < target)
      {
        if (cursor >= count)
        {
          if (blocks == null)
            break;
          ordinal += count;
          count = 0;
          cursor = 0;
          var block = blocks();
          if (block == null)
            break;
          columns = block.Columns;
          count = block.Count;
          continue;
        }
        var row = cursor++;
        if (matched != null && matched[ordinal + row])
          continue;
        output ??= op.PrepareOutput(blocks == null ? Math.Min(target, count - row) : target);
        if (rightSide)
        {
          for (var col = 0; col < leftWidth; ++col)
            output.Columns[col].SetNull(k);
          for (var col = 0; col < rightWidth; ++col)
            output.Columns[leftWidth + col].CopyRow(columns[col], row, k);
        }
        else
        {
          for (var col = 0; col < leftWidth; ++col)
            output.Columns[col].CopyRow(columns[col], row, k);
          for (var col = leftWidth; col < op.Types.Length; ++col)
            output.Columns[col].SetNull(k);
        }
        ++k;
      }
      if (k == 0)
        return null;
      output.Count = k;
      return output;
    }
  }

  /// <summary>The grace hash join: both sides in partitions on disk, joined partition by partition.</summary>
  sealed class GraceJoin(HashJoinOp op, QueryMemory memory) : IDisposable
  {
    /// <summary>A pair of partitions to join: the build rows and probe rows that share bits of their key's hash.</summary>
    sealed record Work(SpillPartitions Builds, int Build, SpillPartitions Probes, int Probe, int Level, bool Blocks);

    readonly List<Work> work = [];

    readonly Disposables owned = new();

    readonly bool outerLeft = op.kind is Parsing.JoinKind.Left or Parsing.JoinKind.Full;

    readonly bool outerRight = op.kind is Parsing.JoinKind.Right or Parsing.JoinKind.Full;

    /// <summary>Rows with a NULL key, which match nothing: kept only for outer joins.</summary>
    SpillPartitions nullLefts;

    SpillPartitions nullRights;

    Prober prober;

    UnmatchedRows unmatched;

    Table table;

    long tableReserved;

    bool[] rightMatched;

    /// <summary>The block join of a partition that cannot split: its build blocks, the next to load, and the probe rows' matches.</summary>
    Work blockWork;

    int nextBlock;

    bool[] bitmap;

    long bitmapReserved;

    bool nullsDone;

    SpillPartitions builds;

    /// <summary>Partitions the rows already in the table and the rest of the open build input.</summary>
    public void PartitionBuild(ExecContext context, Table built)
    {
      var rightWidth = op.right.Types.Length;
      var keyCount = op.rightKeys.Length;
      builds = new SpillPartitions(memory, op.BuildTypes, SpillHash.Fanout);
      owned.Add(builds);
      if (outerRight)
      {
        nullRights = new SpillPartitions(memory, op.BuildTypes, 1);
        owned.Add(nullRights);
      }
      var stored = built.Rows;
      var keys = stored.Columns[rightWidth..];
      for (var r = 0; r < stored.Count; ++r)
        AddRight(builds, stored.Columns, keys, r);
      var row = new Vector[rightWidth + keyCount];
      var keyVectors = new Vector[keyCount];
      DataChunk chunk;
      while ((chunk = op.right.Next(context)) != null)
      {
        if (chunk.Count == 0)
          continue;
        for (var k = 0; k < keyCount; ++k)
          keyVectors[k] = op.rightKeys[k].Evaluate(chunk, context);
        Array.Copy(chunk.Columns, row, rightWidth);
        Array.Copy(keyVectors, 0, row, rightWidth, keyCount);
        for (var r = 0; r < chunk.Count; ++r)
          AddRight(builds, row, keyVectors, r);
      }
      builds.Finish();
      nullRights?.Finish();
    }

    public void PartitionProbe(ExecContext context)
    {
      var keyCount = op.leftKeys.Length;
      var keyVectors = new Vector[keyCount];
      var leftWidth = op.leftWidth;
      var probes = new SpillPartitions(memory, op.ProbeTypes, SpillHash.Fanout);
      owned.Add(probes);
      if (outerLeft)
      {
        nullLefts = new SpillPartitions(memory, op.ProbeTypes, 1);
        owned.Add(nullLefts);
      }
      try
      {
        op.left.Open(context);
        DataChunk chunk;
        var probeRow = new Vector[leftWidth + keyCount];
        while ((chunk = op.left.Next(context)) != null)
        {
          if (chunk.Count == 0)
            continue;
          for (var k = 0; k < keyCount; ++k)
            keyVectors[k] = op.leftKeys[k].Evaluate(chunk, context);
          Array.Copy(chunk.Columns, probeRow, leftWidth);
          Array.Copy(keyVectors, 0, probeRow, leftWidth, keyCount);
          for (var r = 0; r < chunk.Count; ++r)
          {
            if (op.KeyHash(keyVectors, r, out var hash))
              probes.Add(SpillHash.Partition(hash, 0), probeRow, r);
            else
              nullLefts?.Add(0, probeRow, r);
          }
        }
      }
      finally
      {
        op.left.Close();
      }
      probes.Finish();
      nullLefts?.Finish();
      for (var p = 0; p < SpillHash.Fanout; ++p)
      {
        if (builds.Streams[p].Rows + probes.Streams[p].Rows > 0)
          work.Add(new Work(builds, p, probes, p, 1, false));
      }
    }

    void AddRight(SpillPartitions builds, Vector[] columns, Vector[] keys, int row)
    {
      if (op.KeyHash(keys, row, out var hash))
        builds.Add(SpillHash.Partition(hash, 0), columns, row);
      else
        nullRights?.Add(0, columns, row);
    }

    static Func<DataChunk> Blocks(SpillPartitions parts, int p, int from = 0)
    {
      var stream = parts.Streams[p];
      var b = from;
      return () => b < stream.Blocks.Count ? parts.Writer.Read(stream, b++) : null;
    }

    void DropTable()
    {
      memory.Release(tableReserved);
      tableReserved = 0;
      table = null;
      rightMatched = null;
    }

    /// <summary>
    /// Reads build blocks from first into a new table while the budget allows; the first
    /// block always, so a block join makes progress. Returns the next block not read.
    /// </summary>
    int Load(Work w, int first, bool all)
    {
      var stream = w.Builds.Streams[w.Build];
      var types = w.Builds.Types;
      var rowBytes = MemoryEstimate.RowBytes(types) + 44;
      var hasBytes = MemoryEstimate.HasBytes(types);
      table = NewTable(types);
      var rightWidth = op.right.Types.Length;
      var keys = new Vector[op.rightKeys.Length];
      var b = first;
      var end = stream.Blocks.Count;
      while (b < end)
      {
        var block = w.Builds.Writer.Read(stream, b);
        var bytes = MemoryEstimate.Rows(block.Columns, 0, block.Count, rowBytes, hasBytes);
        if (b > first && !memory.TryReserve(bytes))
        {
          if (all)
          {
            DropTable();
            return -1;
          }
          break;
        }
        if (b == first)
          memory.ForceReserve(bytes);
        tableReserved += bytes;
        var start = table.Rows.Count;
        table.Rows.Append(block);
        Array.Copy(block.Columns, rightWidth, keys, 0, keys.Length);
        var encoded = op.Chain(table, keys, start, block.Count);
        if (encoded > 0)
        {
          if (b == first)
            memory.ForceReserve(encoded);
          else if (!memory.TryReserve(encoded))
          {
            // Only after chaining do we know which keys were new. Split a
            // partition or reload just the fitting prefix of a block join.
            DropTable();
            if (all)
              return -1;
            end = b;
            b = first;
            table = NewTable(types);
            continue;
          }
          tableReserved += encoded;
        }
        ++b;
      }
      rightMatched = outerRight ? new bool[table.Rows.Count] : null;
      return b;
    }

    /// <summary>Splits a pair of partitions by the next bits of the hash; the parts go first in the work list, in order.</summary>
    void Split(Work w, ExecContext context)
    {
      context.CheckCancellation();
      var builds = new SpillPartitions(memory, op.BuildTypes, SpillHash.Fanout);
      var probes = new SpillPartitions(memory, op.ProbeTypes, SpillHash.Fanout);
      owned.Add(builds);
      owned.Add(probes);
      var rightWidth = op.right.Types.Length;
      var leftWidth = op.leftWidth;
      var keys = new Vector[op.rightKeys.Length];
      foreach (var block in w.Builds.Read(w.Build))
      {
        Array.Copy(block.Columns, rightWidth, keys, 0, keys.Length);
        for (var r = 0; r < block.Count; ++r)
        {
          op.KeyHash(keys, r, out var hash);
          builds.Add(SpillHash.Partition(hash, w.Level), block.Columns, r);
        }
      }
      foreach (var block in w.Probes.Read(w.Probe))
      {
        Array.Copy(block.Columns, leftWidth, keys, 0, keys.Length);
        for (var r = 0; r < block.Count; ++r)
        {
          op.KeyHash(keys, r, out var hash);
          probes.Add(SpillHash.Partition(hash, w.Level), block.Columns, r);
        }
      }
      builds.Finish();
      probes.Finish();
      var total = w.Builds.Streams[w.Build].Rows;
      var parts = new List<Work>();
      for (var q = 0; q < SpillHash.Fanout; ++q)
      {
        if (builds.Streams[q].Rows + probes.Streams[q].Rows == 0)
          continue;
        // A part that holds every build row did not split: its keys are one, so it joins by blocks.
        var stuck = total > 0 && builds.Streams[q].Rows == total || w.Level + 1 > SpillHash.MaxLevel;
        parts.Add(new Work(builds, q, probes, q, w.Level + 1, stuck));
      }
      work.InsertRange(0, parts);
    }

    /// <summary>Starts the next pair of partitions; false when none is left.</summary>
    bool Start(ExecContext context)
    {
      while (work.Count > 0)
      {
        var w = work[0];
        work.RemoveAt(0);
        if (w.Blocks && w.Builds.Streams[w.Build].Rows > 0)
        {
          StartBlocks(w, context);
          return true;
        }
        if (Load(w, 0, true) < 0)
        {
          Split(w, context);
          continue;
        }
        prober = op.StartProbe(table, rightMatched, Blocks(w.Probes, w.Probe), null);
        unmatched = null;
        return true;
      }
      return false;
    }

    void StartBlocks(Work w, ExecContext context)
    {
      blockWork = w;
      nextBlock = 0;
      var probeRows = w.Probes.Streams[w.Probe].Rows;
      bitmap = outerLeft ? new bool[probeRows] : null;
      bitmapReserved = outerLeft ? probeRows : 0;
      memory.ForceReserve(bitmapReserved);
      NextBlocks(context);
    }

    /// <summary>Loads the block join's next build blocks and probes every probe row against them; false when all were joined.</summary>
    bool NextBlocks(ExecContext context)
    {
      var stream = blockWork.Builds.Streams[blockWork.Build];
      if (nextBlock >= stream.Blocks.Count)
        return false;
      context.CheckCancellation();
      DropTable();
      nextBlock = Load(blockWork, nextBlock, false);
      prober = op.StartProbe(table, rightMatched, Blocks(blockWork.Probes, blockWork.Probe), bitmap);
      unmatched = null;
      return true;
    }

    public DataChunk Next(ExecContext context)
    {
      while (true)
      {
        if (prober != null)
        {
          var chunk = prober.Next(context);
          if (chunk != null)
            return chunk;
          prober = null;
          if (rightMatched != null)
            unmatched = new UnmatchedRows(op, table.Rows, rightMatched);
        }
        if (unmatched != null)
        {
          var chunk = unmatched.Next();
          if (chunk != null)
            return chunk;
          unmatched = null;
          // A block join still needs its probe bitmap while emitting
          // unmatched left rows, even after the last build table is gone.
          if (blockWork == null && bitmapReserved != 0)
          {
            memory.Release(bitmapReserved);
            bitmapReserved = 0;
          }
        }
        if (blockWork != null)
        {
          if (NextBlocks(context))
            continue;
          // Every block joined: the probe rows that matched none of them.
          DropTable();
          var w = blockWork;
          blockWork = null;
          if (bitmap != null)
          {
            unmatched = new UnmatchedRows(op, Blocks(w.Probes, w.Probe), bitmap, true);
            bitmap = null;
          }
          continue;
        }
        DropTable();
        if (Start(context))
          continue;
        if (!nullsDone)
        {
          // Last, the rows whose key holds a NULL: unmatched by definition, for outer joins.
          nullsDone = true;
          if (nullLefts != null)
            nulls.Enqueue(new UnmatchedRows(op, Blocks(nullLefts, 0), null, true));
          if (nullRights != null)
            nulls.Enqueue(new UnmatchedRows(op, Blocks(nullRights, 0), null, false));
        }
        if (nulls.Count > 0)
        {
          unmatched = nulls.Dequeue();
          continue;
        }
        return null;
      }
    }

    readonly Queue<UnmatchedRows> nulls = new();

    public void Dispose()
    {
      DropTable();
      memory.Release(bitmapReserved);
      bitmapReserved = 0;
      owned.Dispose();
    }
  }
}
