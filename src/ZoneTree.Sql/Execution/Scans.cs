using System.Runtime.CompilerServices;
using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Types;
using ZoneTree.Transactional;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// One column of a seek: an equality value or IN list, or the range on the column after the equalities.
/// </summary>
internal sealed class SeekColumn
{
  public SqlType Type;

  public bool Descending;

  public Collation Collation;

  /// <summary>Equality: one value, or several for IN.</summary>
  public VExpr[] Values;

  /// <summary>IS NULL.</summary>
  public bool IsNull;

  public VExpr Low;

  public bool LowInclusive;

  public VExpr High;

  public bool HighInclusive;

  /// <summary>Equality with the values of an uncorrelated IN subquery, run when the scan opens.</summary>
  public VSubquery ValuesFrom;

  /// <summary>One-based IN parameter, or zero.</summary>
  public int ListIndex;

  public bool IsRange => Values == null && ValuesFrom == null && ListIndex == 0 && !IsNull;
}

/// <summary>
/// How a scan seeks: a storage id, the equality columns of a key prefix, and an
/// optional range on the next column. Ranges are half-open byte intervals [lower, upper).
/// </summary>
internal sealed class SeekSpec(int storageId, List<SeekColumn> columns, bool multiple, int listColumn)
{
  public readonly int StorageId = storageId;

  public readonly List<SeekColumn> Columns = columns;

  readonly int equalities = columns.Count > 0 && columns[^1].IsRange ? columns.Count - 1 : columns.Count;

  public bool IsFullScan => Columns.Count == 0;

  byte[] storagePrefix;

  /// <summary>True when every seek column is one equality value: the seek is one exact key.</summary>
  public bool IsSingleKey => !multiple && equalities > 0 && equalities == Columns.Count;

  /// <summary>
  /// Builds the exact key of a single-key seek. Returns false when a value is NULL, which
  /// matches no row.
  /// </summary>
  public bool TryBuildKey(ExecContext context, TableCodec codec, KeyBuilder builder, out StoreKey key)
  {
    if (storagePrefix == null)
    {
      builder.Clear();
      builder.WriteInt64(StorageId);
      storagePrefix = builder.ToArray();
    }
    builder.Clear();
    builder.AppendRaw(storagePrefix);
    if (!WriteEqualities(context, codec, builder, 0, equalities))
    {
      key = default;
      return false;
    }
    key = builder.ToKey();
    return true;
  }

  /// <summary>
  /// Builds the byte ranges for this execution's parameter values, in key order, into
  /// ranges. One equality value per column, with an optional range last, is the common
  /// case and allocates nothing.
  /// </summary>
  public List<(StoreKey Lower, StoreKey Upper)> Ranges(ExecContext context, TableCodec codec, KeyBuilder builder, List<(StoreKey Lower, StoreKey Upper)> ranges, bool points = false)
  {
    ranges.Clear();
    if (multiple)
    {
      if (listColumn < 0)
        return MultipleRanges(context, codec, builder, ranges);
      ListRanges(context, codec, builder, ranges, points);
      return ranges;
    }
    builder.Clear();
    builder.WriteInt64(StorageId);
    if (equalities > 0 && !WriteEqualities(context, codec, builder, 0, equalities))
      return ranges;
    if (equalities < Columns.Count)
    {
      var column = Columns[equalities];
      if (Bounds(column, context, out var low, out var high))
        AddRange(codec, builder, builder.Length, column, in low, in high, ranges);
      return ranges;
    }
    var lower = builder.ToKey();
    builder.AppendPrefixEnd();
    ranges.Add((lower, builder.ToKey()));
    return ranges;
  }

  // The planner allows one collection in a seek. Encode the fixed parts of
  // a composite key just once, then vary only the collection element.
  void ListRanges(ExecContext context, TableCodec codec, KeyBuilder builder,
      List<(StoreKey Lower, StoreKey Upper)> ranges, bool points)
  {
    var column = Columns[listColumn];
    var list = context.Lists[column.ListIndex - 1].Value;
    if (list.Count == 0)
      return;
    builder.Clear();
    builder.WriteInt64(StorageId);
    if (listColumn > 0 && !WriteEqualities(context, codec, builder, 0, listColumn))
      return;
    var prefix = builder.Length;
    var range = equalities < Columns.Count ? Columns[equalities] : null;
    scoped Span<byte> suffix = default;
    if (listColumn + 1 < equalities)
    {
      if (!WriteEqualities(context, codec, builder, listColumn + 1, equalities))
        return;
      var length = builder.Length - prefix;
      suffix = length <= 128 ? stackalloc byte[length] : new byte[length];
      builder.Span[prefix..].CopyTo(suffix);
    }
    SqlValue low = default, high = default;
    if (range != null && !Bounds(range, context, out low, out high))
      return;
    ranges.EnsureCapacity(list.Count);
    var ordered = true;
    for (var i = 0; i < list.Count; ++i)
    {
      var value = list.Get(i);
      if (value.IsNull)
        continue;
      builder.Truncate(prefix);
      codec.WriteKeyValue(builder, in value, column.Type, column.Descending, column.Collation);
      if (!suffix.IsEmpty)
        builder.AppendRaw(suffix);
      if (range != null)
      {
        AddRange(codec, builder, builder.Length, range, in low, in high, ranges);
        if (ordered && ranges.Count > 1)
          ordered = StoreKey.Compare(ranges[^2].Lower, ranges[^1].Lower) < 0;
        continue;
      }
      var lower = builder.ToKey();
      if (ordered && ranges.Count != 0)
        ordered = StoreKey.Compare(ranges[^1].Lower, lower) < 0;
      if (!points)
        builder.AppendPrefixEnd();
      ranges.Add((lower, points ? default : builder.ToKey()));
    }
    if (ordered)
      return;
    ranges.Sort(static (a, b) => StoreKey.Compare(a.Lower, b.Lower));
    var distinct = 1;
    for (var i = 1; i < ranges.Count; ++i)
      if (StoreKey.Compare(ranges[distinct - 1].Lower, ranges[i].Lower) != 0)
        ranges[distinct++] = ranges[i];
    ranges.RemoveRange(distinct, ranges.Count - distinct);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  bool WriteEqualities(ExecContext context, TableCodec codec, KeyBuilder builder, int start, int end)
  {
    for (var i = start; i < end; ++i)
    {
      var column = Columns[i];
      if (column.IsNull)
        builder.WriteNull(column.Descending);
      else
      {
        var value = column.Values[0].EvaluateRow(DataChunk.OneRow, 0, context);
        if (value.IsNull)
          return false;
        codec.WriteKeyValue(builder, in value, column.Type, column.Descending, column.Collation);
      }
    }
    return true;
  }

  static bool Bounds(SeekColumn column, ExecContext context, out SqlValue low, out SqlValue high)
  {
    low = default;
    high = default;
    if (column.Low != null)
    {
      low = column.Low.Evaluate(DataChunk.OneRow, context).Get(0);
      if (low.IsNull)
        return false;
    }
    if (column.High != null)
    {
      high = column.High.Evaluate(DataChunk.OneRow, context).Get(0);
      if (high.IsNull)
        return false;
    }
    return true;
  }

  /// <summary>Adds the range of the last seek column after the prefix the builder holds.</summary>
  static void AddRange(TableCodec codec, KeyBuilder builder, int prefixLength, SeekColumn column, in SqlValue low, in SqlValue high, List<(StoreKey Lower, StoreKey Upper)> ranges)
  {
    var hasLow = column.Low != null;
    var hasHigh = column.High != null;
    // In value order: [low, high]. A descending column reverses the bytes.
    StoreKey lower, upper;
    if (!column.Descending)
    {
      builder.Truncate(prefixLength);
      if (hasLow)
      {
        codec.WriteKeyValue(builder, in low, column.Type, false, column.Collation);
        if (!column.LowInclusive)
          builder.AppendPrefixEnd();
      }
      else
        builder.AppendRaw([KeyTags.Bytes]);
      lower = builder.ToKey();
      builder.Truncate(prefixLength);
      if (hasHigh)
      {
        codec.WriteKeyValue(builder, in high, column.Type, false, column.Collation);
        if (column.HighInclusive)
          builder.AppendPrefixEnd();
      }
      else
        builder.AppendPrefixEnd();
      upper = builder.ToKey();
    }
    else
    {
      builder.Truncate(prefixLength);
      if (hasHigh)
      {
        codec.WriteKeyValue(builder, in high, column.Type, true, column.Collation);
        if (!column.HighInclusive)
          builder.AppendPrefixEnd();
      }
      lower = builder.ToKey();
      builder.Truncate(prefixLength);
      if (hasLow)
      {
        codec.WriteKeyValue(builder, in low, column.Type, true, column.Collation);
        if (column.LowInclusive)
          builder.AppendPrefixEnd();
      }
      else
        builder.AppendRaw([unchecked((byte)~KeyTags.Null)]);
      upper = builder.ToKey();
    }
    if (StoreKey.Compare(in lower, in upper) < 0)
      ranges.Add((lower, upper));
  }

  /// <summary>Ranges for IN lists: the cross product of the values, in key order.</summary>
  List<(StoreKey Lower, StoreKey Upper)> MultipleRanges(ExecContext context, TableCodec codec, KeyBuilder builder, List<(StoreKey Lower, StoreKey Upper)> ranges)
  {
    builder.Clear();
    builder.WriteInt64(StorageId);
    var prefixes = new List<byte[]> { builder.ToArray() };
    foreach (var column in Columns)
    {
      if (column.IsNull)
      {
        for (var p = 0; p < prefixes.Count; ++p)
        {
          builder.Clear();
          builder.AppendRaw(prefixes[p]);
          builder.WriteNull(column.Descending);
          prefixes[p] = builder.ToArray();
        }
        continue;
      }
      if (column.Values != null || column.ValuesFrom != null)
      {
        List<SqlValue> values;
        if (column.ValuesFrom != null)
          values = column.ValuesFrom.InValues(context, column.Type);
        else
        {
          values = new List<SqlValue>(column.Values.Length);
          foreach (var e in column.Values)
          {
            var v = e.Evaluate(DataChunk.OneRow, context).Get(0);
            if (!v.IsNull)
              values.Add(v);
          }
        }
        var count = values.Count;
        if (count == 0)
          return ranges;
        var next = new List<byte[]>(count);
        foreach (var prefix in prefixes)
        {
          for (var i = 0; i < count; ++i)
          {
            var v = values[i];
            if (v.IsNull)
              continue;
            builder.Clear();
            builder.AppendRaw(prefix);
            codec.WriteKeyValue(builder, in v, column.Type, column.Descending, column.Collation);
            next.Add(builder.ToArray());
          }
        }
        // Keep the ranges in key order and without duplicates.
        next.Sort((a, b) => a.AsSpan().SequenceCompareTo(b));
        prefixes = next.Where((x, i) => i == 0 || !x.AsSpan().SequenceEqual(next[i - 1])).ToList();
        continue;
      }
      if (!Bounds(column, context, out var low, out var high))
        return ranges;
      foreach (var prefix in prefixes)
      {
        builder.Clear();
        builder.AppendRaw(prefix);
        AddRange(codec, builder, prefix.Length, column, in low, in high, ranges);
      }
      return ranges;
    }
    foreach (var prefix in prefixes)
    {
      builder.Clear();
      builder.AppendRaw(prefix);
      var lower = builder.ToKey();
      builder.AppendPrefixEnd();
      ranges.Add((lower, builder.ToKey()));
    }
    return ranges;
  }
}

/// <summary>
/// The columns whose out-of-row values a scan leaves as references to their chunks instead of
/// reading them (Storage/Overflow.cs): the planner chooses the columns no operator reads.
/// </summary>
/// <remarks>
/// An UPDATE keeps an unchanged reference's chunks, and a DELETE deletes them by the stored row:
/// neither reads them. A query's results resolve a reference when the API reads the value, in
/// the statement's transaction, which must not write meanwhile: such references apply in a
/// read-only transaction only, and a read-write one reads every value in the scan.
/// </remarks>
internal sealed class OutOfRowReferences(bool[] columns, bool readOnlyOnly)
{
  public readonly bool[] Columns = columns;

  /// <summary>The columns for a run in a transaction, or null when the scan reads every value.</summary>
  public bool[] For(Transactions.Transaction tx) => readOnlyOnly && !tx.IsReadOnly ? null : Columns;
}

/// <summary>
/// Storage and decoded rows of one scan batch. Short ranges and small LIMITs need only
/// their first batch. A larger batch replaces the old one after its consumer is done.
/// </summary>
internal struct ScanBuffer
{
  public StoreKey[] Keys;
  public byte[][] Values;
  public DataChunk Output;

  public int Capacity => Keys?.Length ?? 0;

  RangeCache cache;
  RangeCache.Key pageKey;
  int bucket;
  StoreKey afterPage;

  public void ResetPage()
  {
    cache = null;
    pageKey = default;
    afterPage = default;
  }

  public bool TryReadPage(ExecContext context, TableDef table, bool[] needed, bool reverse,
      (StoreKey Lower, StoreKey Upper) range, int count, ref int rangeIndex)
  {
    if (!afterPage.IsDefault || !context.Transaction.IsReadOnly || context.Memory != null ||
        context.Profiling || table.Temporary || table.HasVirtualColumns || needed.Length > 64 ||
        context.Database.Store.RowCache?.Ranges is not { } pages)
      return false;
    ulong mask = 0;
    for (var i = 0; i < needed.Length; ++i)
      if (needed[i])
        mask |= 1UL << i;
    pageKey = new RangeCache.Key(context.Transaction.SnapshotTimestamp, table.Layout, reverse, range, mask);
    if (pages.TryRead(in pageKey, count, Output, out afterPage, out bucket))
    {
      if (afterPage.IsDefault)
        ++rangeIndex;
      return true;
    }
    if (bucket >= 0)
      cache = pages;
    return false;
  }

  public void SavePage(int count, int read, bool ended)
  {
    if (cache == null || count == 0)
      return;
    Output.Count = count;
    cache.Add(bucket, in pageKey, Output, ended ? default : Keys[read - 1]);
    cache = null;
  }

  // A hint is not a hard LIMIT. A consumer such as a filter may need
  // more rows. Resume after the last visible storage key in the batch.
  public bool Position(ITransactionIterator<StoreKey, byte[]> iterator, bool reverse,
      in StoreKey lower, in StoreKey upper)
  {
    if (!afterPage.IsDefault)
    {
      TableScanOp.Position(iterator, reverse, in afterPage, in lower, in upper);
      iterator.Next();
      afterPage = default;
      return false;
    }
    TableScanOp.Position(iterator, reverse, reverse ? upper : lower, in lower, in upper);
    return reverse;
  }

  public void EnsureCapacity(int rows, SqlType[] types, bool emitRowRefs)
  {
    if (rows <= Capacity)
      return;
    var size = Math.Max(rows, Math.Min(Capacity * 2, DataChunk.DefaultCapacity));
    Keys = new StoreKey[size];
    Values = new byte[size][];
    Output = new DataChunk(types, size);
    if (emitRowRefs)
    {
      Output.RowKeys = new StoreKey[size];
      Output.RowValues = new byte[size][];
    }
  }
}

/// <summary>
/// Scans a table's rows in key order over seek ranges, decoding the needed columns.
/// </summary>
internal sealed class TableScanOp : Operator
{
  readonly TableDef table;

  readonly SeekSpec seek;

  readonly bool reverse;

  bool[] needed;

  bool anyStoredNeeded;

  readonly bool emitRowRefs;

  readonly bool expectLarge;

  (int Ordinal, int Slot)[] inlineColumns;

  // The inline columns' slots, and their output vectors for a batch of fixed-size columns.
  int[] inlineSlots;

  Vector[] inlineVectors;

  bool readsVariable;

  int leadingInteger;

  /// <summary>
  /// Columns whose out-of-row values the scan may leave as references (Storage/Overflow.cs),
  /// or null; <see cref="OutOfRowReferences"/> says when.
  /// </summary>
  readonly OutOfRowReferences references;

  /// <summary>The references for this run: null when the scan reads every out-of-row value.</summary>
  bool[] activeReferences;

  TableCodec codec;

  List<(StoreKey Lower, StoreKey Upper)> ranges;

  readonly KeyBuilder rangeBuilder = new();

  int rangeIndex;

  ITransactionIterator<StoreKey, byte[]> iterator;

  Transactions.Transaction iteratorOwner;

  bool positioned;

  /// <summary>True until a reverse scan reads the first key of a range.</summary>
  bool checksUpper;

  ScanBuffer buffer;

  long limitHint = long.MaxValue;

  int batch;

  public override void SetLimitHint(long rows) => limitHint = rows;

  public TableScanOp(TableDef table, SeekSpec seek, bool reverse, bool[] needed, bool emitRowRefs, bool expectLarge, OutOfRowReferences references = null)
  {
    this.table = table;
    this.seek = seek;
    this.reverse = reverse;
    this.emitRowRefs = emitRowRefs;
    this.expectLarge = expectLarge;
    this.references = references;
    var types = table.Columns.Select(c => c.Type).ToList();
    if (table.IsRowidTable)
      types.Add(SqlType.Integer);
    Types = [.. types];
    SetColumns(needed);
  }

  public void SetColumns(bool[] needed)
  {
    this.needed = needed;
    leadingInteger = -1;
    inlineColumns = null;
    readsVariable = false;
    anyStoredNeeded = emitRowRefs || table.StoredOrdinals.Any(o => needed[o]) || table.Columns.Any(c => needed[c.Ordinal] && table.KeyPositionOfOrdinal[c.Ordinal] >= 0 && table.LayoutPositionOfOrdinal[c.Ordinal] >= 0);
    // Resolve stored fields once, optionally alongside a leading integer key.
    if (!emitRowRefs)
    {
      var first = table.Key[0];
      if (first.Ordinal >= 0 && needed[first.Ordinal] && first.Collation == Collation.Binary &&
          Types[first.Ordinal] == SqlType.Integer && (anyStoredNeeded || needed.Count(n => n) == 1))
        leadingInteger = first.Ordinal;
      if (anyStoredNeeded)
      {
        inlineColumns = InlineColumns();
        readsVariable = inlineColumns != null && inlineColumns.Any(c => Types[c.Ordinal].IsVariableWidth());
        inlineSlots = inlineColumns?.Select(c => c.Slot).ToArray();
        inlineVectors = inlineColumns == null ? null : new Vector[inlineColumns.Length];
      }
    }
  }

  (int Ordinal, int Slot)[] InlineColumns()
  {
    var columns = new List<(int, int)>();
    for (var i = 0; i < needed.Length; ++i)
    {
      if (!needed[i] || i == leadingInteger)
        continue;
      // Rowids and other key components need the full decoder.
      if (i >= table.Columns.Length || table.LayoutPositionOfOrdinal[i] < 0)
        return null;
      columns.Add((i, table.LayoutPositionOfOrdinal[i]));
    }
    return columns.Count == 0 ? null : [.. columns];
  }

  public override bool[] Needed => needed;

  public TableDef Table => table;

  public bool Forward => !reverse;

  public SeekSpec Seek => seek;

  // Only test predicates early when that can save decoding a key. Writes
  // that need the original row keep the normal scan path.
  public bool CanFilterBeforeKey => !emitRowRefs && (table.IsRowidTable
      ? needed[table.Columns.Length] || table.RowidColumn >= 0 && needed[table.RowidColumn]
      : table.Key.Any(k => needed[k.Ordinal]));

  /// <summary>A comparison on a stored column, tested before decoding the key.</summary>
  internal struct StoredComparison(int slot, BinaryOp op, VExpr operand)
  {
    public readonly int Slot = slot;
    public readonly bool IsRangeBound => op != BinaryOp.NotEqual;

    long bound;
    bool isNull;

    public void Bind(ExecContext context)
    {
      var value = operand.EvaluateRow(DataChunk.OneRow, 0, context);
      bound = value.Int64;
      isNull = value.IsNull;
    }

    public readonly bool Matches(in RowReader row) => !isNull && !row.IsNull(Slot) && Matches(row.GetInt64(Slot));

    public readonly bool Matches(in SqlValue value) => !isNull && !value.IsNull && Matches(value.Int64);

    readonly bool Matches(long value)
    {
      return op switch
      {
        BinaryOp.Equal => value == bound,
        BinaryOp.NotEqual => value != bound,
        BinaryOp.Less => value < bound,
        BinaryOp.LessOrEqual => value <= bound,
        BinaryOp.Greater => value > bound,
        BinaryOp.GreaterOrEqual => value >= bound,
        _ => throw new InvalidOperationException(),
      };
    }

    // Intersect comparisons once per execution. Strict bounds at the extremes
    // describe an empty range and must never wrap around.
    public readonly void Intersect(ref long low, ref long high)
    {
      if (isNull || op == BinaryOp.Greater && bound == long.MaxValue ||
          op == BinaryOp.Less && bound == long.MinValue)
      {
        low = 1;
        high = 0;
        return;
      }
      switch (op)
      {
        case BinaryOp.Greater: low = Math.Max(low, bound + 1); break;
        case BinaryOp.GreaterOrEqual: low = Math.Max(low, bound); break;
        case BinaryOp.Less: high = Math.Min(high, bound - 1); break;
        case BinaryOp.LessOrEqual: high = Math.Min(high, bound); break;
        case BinaryOp.Equal:
          low = Math.Max(low, bound);
          high = Math.Min(high, bound);
          break;
        default: throw new InvalidOperationException();
      }
    }
  }

  public StoredComparison[] Comparisons { get; private set; }

  int rangeSlot = -1;
  long rangeLow, rangeHigh;

  bool CanSelectInt64(int slot) => table.Layout.HasShortHeader &&
      table.Layout.Types[slot] is SqlType.Integer or SqlType.Time or SqlType.Timestamp;

  public void SetComparisons(StoredComparison[] tests)
  {
    Comparisons = tests;
    rangeSlot = -1;
    var slot = tests[0].Slot;
    if (!CanSelectInt64(slot))
      return;
    foreach (ref readonly var test in tests.AsSpan())
      if (test.Slot != slot || !test.IsRangeBound)
        return;
    rangeSlot = slot;
  }

  public bool CanSelectRange(long budget) => rangeSlot >= 0 && budget is 0 or long.MaxValue;

  int topSlot;

  long topBound;

  bool topDescending;

  /// <summary>The worst first key retained by a full top-N heap. It can only improve.</summary>
  public void SetTopBound(int slot, long bound, bool descending)
  {
    topSlot = slot;
    topBound = bound;
    topDescending = descending;
  }

  [MethodImpl(MethodImplOptions.NoInlining)]
  bool SkipOlderRow(byte[] value)
  {
    // Older rows can have different slots or use an added column's default.
    if (Comparisons != null)
      foreach (ref readonly var comparison in Comparisons.AsSpan())
        if (!comparison.Matches(codec.ReadOlderFixedColumn(value, comparison.Slot)))
          return true;
    return false;
  }

  bool SkipRow(byte[] value)
  {
    var layout = table.Layout;
    if (RowLayout.ReadVersion(value, out var header) != layout.Version)
      return SkipOlderRow(value);
    var row = new RowReader(value, layout, header);
    if (Comparisons != null)
      foreach (ref readonly var comparison in Comparisons.AsSpan())
        if (!comparison.Matches(in row))
          return true;
    if (topSlot < 0 || row.IsNull(topSlot))
      return false;
    var key = row.GetInt64(topSlot);
    return topDescending ? key < topBound : key > topBound;
  }

  bool hasRestrictLower, hasRestrictUpper;

  StoreKey restrictLower, restrictUpper;

  // The ranges of the whole scan, planned once for every partition of the execution. Read only.
  List<(StoreKey Lower, StoreKey Upper)> plannedRanges;

  /// <summary>
  /// Limits later scans to [lower, upper); null leaves a side open. A parallel scan's partition, which
  /// reads its part of planned, the ranges the whole scan reads in this execution.
  /// </summary>
  public void Restrict(StoreKey? lower, StoreKey? upper, List<(StoreKey Lower, StoreKey Upper)> planned)
  {
    hasRestrictLower = lower.HasValue;
    restrictLower = lower.GetValueOrDefault();
    hasRestrictUpper = upper.HasValue;
    restrictUpper = upper.GetValueOrDefault();
    plannedRanges = planned;
  }

  /// <summary>The key ranges a scan would read for this execution's parameters.</summary>
  public List<(StoreKey Lower, StoreKey Upper)> PlanRanges(ExecContext context)
  {
    codec ??= new TableCodec(table);
    return seek.Ranges(context, codec, new KeyBuilder(), []);
  }

  protected override void OpenCore(ExecContext context)
  {
    context.Transaction.TrackSerializableRead(table);
    topSlot = -1;
    if (Comparisons != null)
    {
      rangeLow = long.MinValue;
      rangeHigh = long.MaxValue;
      foreach (ref var comparison in Comparisons.AsSpan())
      {
        comparison.Bind(context);
        if (rangeSlot >= 0)
          comparison.Intersect(ref rangeLow, ref rangeHigh);
      }
    }
    codec ??= new TableCodec(table);
    activeReferences = references?.For(context.Transaction);
    // A partition takes its part of the ranges planned for the whole scan.
    var all = plannedRanges;
    ranges ??= [];
    if (all == null)
      all = ranges = seek.Ranges(context, codec, rangeBuilder, ranges);
    if (hasRestrictLower || hasRestrictUpper || !ReferenceEquals(all, ranges))
    {
      var kept = 0;
      for (var i = 0; i < all.Count; ++i)
      {
        var (lower, upper) = all[i];
        if (hasRestrictLower && StoreKey.Compare(in lower, in restrictLower) < 0)
          lower = restrictLower;
        if (hasRestrictUpper && StoreKey.Compare(in upper, in restrictUpper) > 0)
          upper = restrictUpper;
        if (StoreKey.Compare(in lower, in upper) >= 0)
          continue;
        if (kept < ranges.Count)
          ranges[kept] = (lower, upper);
        else
          ranges.Add((lower, upper));
        ++kept;
      }
      ranges.RemoveRange(kept, ranges.Count - kept);
    }
    rangeIndex = 0;
    var prefetch = expectLarge && limitHint > 4096 ? 64 : 0;
    cacheBudget = context.Database?.Options.ScanCacheBudget ?? 0;
    buffer.ResetPage();
    cachedBytes = 0;
    var contribute = cacheBudget > 0;
    if (!ReferenceEquals(iteratorOwner, context.Transaction) || prefetch != iteratorPrefetch || contribute != iteratorContributes)
    {
      ReturnIterator();
      iteratorOwner = context.Transaction;
      iteratorPrefetch = prefetch;
      iteratorContributes = contribute;
      // Writers drain pending changes at open. Readers may need only a
      // cached batch, so defer renting their iterator until a miss or resume.
      if (!iteratorOwner.IsReadOnly)
        iterator = iteratorOwner.RentIterator(reverse, prefetch, contribute);
    }
    positioned = false;
    // As with an index lookup, start a single seek small. A reused scan already
    // has room for the larger batches it needed on its last run.
    var first = !expectLarge && ranges.Count == 1 ? Math.Max(64, buffer.Capacity) : DataChunk.DefaultCapacity;
    batch = (int)Math.Clamp(limitHint, 1, first);
  }

  /// <summary>Bytes a scan reads through the block cache before it stops adding to it.</summary>
  long cacheBudget;

  long cachedBytes;

  /// <summary>
  /// The scan read its budget through the block cache: it goes on with an iterator that
  /// does not add blocks. The next range positions it, or <see cref="Resume"/> does.
  /// </summary>
  void StopCaching()
  {
    ReturnIterator(dispose: true);
    iteratorContributes = false;
    iterator = iteratorOwner.RentIterator(reverse, iteratorPrefetch, false);
  }

  /// <summary>
  /// Positions the iterator just after the current key of the current range.
  /// </summary>
  void Resume(in StoreKey current)
  {
    var (lower, upper) = ranges[rangeIndex];
    Position(iterator, reverse, in current, in lower, in upper);
    iterator.Next();
  }

  /// <summary>
  /// Positions an iterator at a key of a range [lower, upper), and ends it at the range's end:
  /// the iterator reads no record past it. A reverse scan seeks at or below the upper end,
  /// which the range excludes, and ends at the lower end.
  /// </summary>
  internal static void Position(ITransactionIterator<StoreKey, byte[]> iterator, bool reverse, in StoreKey key, in StoreKey lower, in StoreKey upper)
  {
    if (reverse)
      iterator.Seek(in key, in lower, true);
    else
      iterator.Seek(in key, in upper, false);
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (rangeIndex >= ranges.Count)
      return null;
    buffer.EnsureCapacity(batch, Types, emitRowRefs);
    var output = buffer.Output;
    ResetNulls(output);
    var n = 0;
    var limit = batch;
    batch = Math.Min(batch * 4, DataChunk.DefaultCapacity);
    var keys = buffer.Keys;
    var values = buffer.Values;
    // Keep the first field in locals so a single-column scan needs no per-row lookup.
    var firstSlot = inlineColumns == null ? -1 : inlineColumns[0].Slot;
    var firstVector = inlineColumns == null ? null : output.Columns[inlineColumns[0].Ordinal];
    var leading = leadingInteger >= 0 ? output.Columns[leadingInteger].I64 : null;
    var canSkip = topSlot >= 0 || Comparisons != null;
    if (!positioned && !canSkip && !emitRowRefs && cacheBudget == long.MaxValue && ranges.Count == 1 &&
        limitHint <= RangeCache.MaxRows && limit <= RangeCache.MaxRows &&
        buffer.TryReadPage(context, table, needed, reverse, ranges[0], limit, ref rangeIndex))
      return output;
    var it = iterator ??= iteratorOwner.RentIterator(reverse, iteratorPrefetch, iteratorContributes);
    // A finite cache budget needs the per-row byte accounting in the regular loop.
    var readInt64 = !canSkip && leading == null && inlineColumns is { Length: 1 } &&
        firstVector.Type is SqlType.Integer or SqlType.Time or SqlType.Timestamp &&
        cacheBudget is 0 or long.MaxValue;
    // Several fixed-size columns, or one next to the leading key, are copied a batch at a time too.
    var readFixed = !readInt64 && !canSkip && inlineColumns != null && !readsVariable && cacheBudget is 0 or long.MaxValue;
    if (readFixed)
    {
      for (var c = 0; c < inlineColumns.Length; ++c)
        inlineVectors[c] = output.Columns[inlineColumns[c].Ordinal];
    }
    // A batch tests one range. If a heap bound and a WHERE predicate are
    // both active, the per-row path below checks both.
    var selectRange = topSlot < 0
        ? CanSelectRange(cacheBudget)
        : Comparisons == null && !emitRowRefs && cacheBudget is 0 or long.MaxValue && CanSelectInt64(topSlot);
    while (n < limit && rangeIndex < ranges.Count)
    {
      var (lower, upper) = ranges[rangeIndex];
      if (!positioned)
      {
        checksUpper = buffer.Position(it, reverse, in lower, in upper);
        positioned = true;
      }
      // One call reads the records of the chunk, then they are decoded.
      var wanted = limit - n;
      var read = it.Read(keys.AsSpan(0, wanted), values.AsSpan(0, wanted));
      var first = 0;
      // A reverse seek reads at or below the upper end, which the range excludes;
      // only its first key can be the upper end.
      if (checksUpper && read > 0)
      {
        checksUpper = false;
        if (StoreKey.Compare(in keys[0], in upper) >= 0)
          first = 1;
      }
      if (!canSkip && !anyStoredNeeded && leading != null)
      {
        // Only the leading key is projected. The iterator has already applied
        // visibility and bounds. Still charge cached values to the scan budget.
        for (; first < read; ++first)
        {
          if (iteratorContributes)
            cachedBytes += values[first].Length + 16;
          leading[n++] = codec.LeadingInteger(in keys[first]);
        }
      }
      else if (readInt64)
      {
        var copied = table.Layout.ReadInt64Column(values.AsSpan(first, read - first), firstSlot, firstVector.I64.AsSpan(n));
        first += copied;
        n += copied;
      }
      else if (readFixed)
      {
        var copied = table.Layout.ReadFixedColumns(values.AsSpan(first, read - first), inlineSlots, inlineVectors, n);
        if (leading != null)
        {
          for (var k = 0; k < copied; ++k)
            leading[n + k] = codec.LeadingInteger(in keys[first + k]);
        }
        first += copied;
        n += copied;
      }
      else if (selectRange && ReadRange(first, read, output, leading, context, ref n))
        first = read;

      var tx = context.Transaction;
      for (var i = first; i < read; ++i)
      {
        ref readonly var key = ref keys[i];
        var value = values[i];
        if (iteratorContributes)
          cachedBytes += value.Length + 16;
        if (canSkip && SkipRow(value))
          continue;
        // Overflow descriptors need the full decoder when we read variable fields.
        if (inlineColumns != null && RowLayout.ReadVersion(value, out var header) == table.Layout.Version &&
            (!readsVariable || (value[0] & Overflow.RowFlag) == 0))
        {
          if (leading != null)
            leading[n] = codec.LeadingInteger(in key);
          var row = new RowReader(value, table.Layout, header);
          TableCodec.ReadInline(in row, firstSlot, firstVector, n);
          for (var c = 1; c < inlineColumns.Length; ++c)
          {
            var (ordinal, slot) = inlineColumns[c];
            TableCodec.ReadInline(in row, slot, output.Columns[ordinal], n);
          }
          ++n;
          continue;
        }
        codec.DecodeInto(in key, value, output, n, needed, anyStoredNeeded, tx, activeReferences);
        if (emitRowRefs)
        {
          output.RowKeys[n] = key;
          output.RowValues[n] = value;
        }
        ++n;
      }
      // A short read ended the range.
      var rangeEnded = read < wanted;
      if (rangeEnded || n == limit)
        buffer.SavePage(n, read, rangeEnded);
      if (iteratorContributes && cachedBytes > cacheBudget)
      {
        StopCaching();
        if (!rangeEnded)
          Resume(in keys[read - 1]);
        it = iterator;
      }
      if (rangeEnded)
        NextRange();
      if (canSkip)
      {
        context.CheckCancellation();
        // Avoid tiny reads when few rows pass and let a top-N heap tighten its bound.
        if (n > 0)
          break;
      }
    }
    output.Count = n;
    if (n == 0)
      return null;
    if ((n & 0x3FF) == 0)
      context.CheckCancellation();
    return output;
  }

  // The iterator has already checked bounds and visibility. Select by the
  // stored field before touching keys or materializing any result columns.
  // Leave the entire batch to the normal loop if it contains an older layout.
  bool ReadRange(int first, int read, DataChunk output, long[] leading, ExecContext context, ref int n)
  {
    var layout = table.Layout;
    var keys = buffer.Keys;
    var values = buffer.Values;
    var rows = values.AsSpan(first, read - first);
    // At most one batch (4 KiB). A top-N bound is inclusive because later sort
    // keys can break ties. Leave null ordering to the heap.
    Span<ushort> positions = stackalloc ushort[rows.Length];
    var count = topSlot < 0
        ? layout.SelectInt64Range(rows, rangeSlot, rangeLow, rangeHigh, positions)
        : layout.SelectInt64Range(rows, topSlot, topDescending ? topBound : long.MinValue,
            topDescending ? long.MaxValue : topBound, positions, keepNulls: true);
    if (count < 0)
      return false;
    if (!anyStoredNeeded && leading != null)
    {
      for (var j = 0; j < count; ++j)
        leading[n++] = codec.LeadingInteger(in keys[first + positions[j]]);
      return true;
    }
    for (var j = 0; j < count; ++j)
    {
      var i = first + positions[j];
      ref readonly var key = ref keys[i];
      var value = values[i];
      if (inlineColumns != null && (!readsVariable || (value[0] & Overflow.RowFlag) == 0))
      {
        if (leading != null)
          leading[n] = codec.LeadingInteger(in key);
        // SelectInt64Range has already checked the single-byte schema version.
        var row = new RowReader(value, layout, RowLayout.ShortHeaderLength);
        foreach (var (ordinal, slot) in inlineColumns)
          TableCodec.ReadInline(in row, slot, output.Columns[ordinal], n);
      }
      else
        codec.DecodeInto(in key, value, output, n, needed, anyStoredNeeded, context.Transaction, activeReferences);
      ++n;
    }
    return true;
  }

  void NextRange()
  {
    ++rangeIndex;
    positioned = false;
  }

  int iteratorPrefetch;

  bool iteratorContributes;

  void ReturnIterator(bool dispose = false)
  {
    if (dispose)
      iterator.Dispose();
    else if (iterator != null)
      iteratorOwner.ReturnIterator(iterator, reverse, iteratorPrefetch, iteratorContributes);
    iterator = null;
    if (!dispose)
      iteratorOwner = null;
  }

  public override void Close()
  {
    ReturnIterator();
    buffer.ResetPage();
    ranges?.Clear();
  }

  public override string Describe()
  {
    var access = seek.IsFullScan ? $"SCAN {table.Name}" : $"SEARCH {table.Name} USING PRIMARY KEY ({seek.Columns.Count} columns)";
    return Comparisons == null ? access : access + " WITH EARLY FILTER";
  }
}

/// <summary>
/// Scans an index in key order; fetches each row by its key, or reads the index alone
/// when it covers the needed columns.
/// </summary>
internal sealed class IndexScanOp : Operator
{
  readonly TableDef table;

  readonly IndexDef index;

  readonly SeekSpec seek;

  readonly bool reverse;

  bool[] needed;

  (int Ordinal, int Slot)[] inlineColumns;

  readonly bool covering;

  readonly bool emitRowRefs;

  TableCodec codec;

  RowidProbe probe;

  List<(StoreKey Lower, StoreKey Upper)> ranges;

  readonly KeyBuilder rangeBuilder = new();

  int rangeIndex;

  ITransactionIterator<StoreKey, byte[]> iterator;

  Transactions.Transaction iteratorOwner;

  bool positioned;

  /// <summary>True until a reverse scan reads the first key of a range.</summary>
  bool checksUpper;

  ScanBuffer buffer;

  readonly KeyBuilder builder = new();

  readonly OutOfRowReferences references;

  bool[] activeReferences;

  long limitHint = 64;

  int batch;

  public override void SetLimitHint(long rows) => limitHint = rows;

  public IndexScanOp(TableDef table, IndexDef index, SeekSpec seek, bool reverse, bool[] needed, bool covering, bool emitRowRefs, OutOfRowReferences references = null)
  {
    this.references = references;
    this.table = table;
    this.index = index;
    this.seek = seek;
    this.reverse = reverse;
    this.needed = needed;
    this.covering = covering && !emitRowRefs;
    this.emitRowRefs = emitRowRefs;
    var types = table.Columns.Select(c => c.Type).ToList();
    if (table.IsRowidTable)
      types.Add(SqlType.Integer);
    Types = [.. types];
  }

  public IndexDef Index => index;

  public override bool[] Needed => needed;

  public void SetColumns(bool[] projected)
  {
    if (emitRowRefs)
      return;
    needed = projected;
    if (covering || !table.IsRowidTable)
      return;
    // Bind plain projected fields to their stored positions once. A
    // rowid (including an INTEGER PRIMARY KEY alias) is in the key.
    var columns = new (int, int)[projected.Count(p => p)];
    var count = 0;
    for (var i = 0; i < projected.Length; ++i)
    {
      if (!projected[i])
        continue;
      var rowid = i == table.Columns.Length || i == table.RowidColumn;
      var slot = rowid ? -1 : table.LayoutPositionOfOrdinal[i];
      if (!rowid && slot < 0)
        return;
      columns[count++] = (i, slot);
    }
    inlineColumns = columns;
  }

  protected override void OpenCore(ExecContext context)
  {
    context.Transaction.TrackSerializableRead(table);
    if (codec == null)
    {
      codec = new TableCodec(table);
      // The rowids of consecutive index entries can be far apart. Reuse
      // the same verified disk offset as a series of primary-key lookups.
      if (!covering && table.IsRowidTable)
        probe = new RowidProbe(codec);
    }
    activeReferences = references?.For(context.Transaction);
    ranges = seek.Ranges(context, codec, rangeBuilder, ranges ?? []);
    rangeIndex = 0;
    buffer.ResetPage();
    if (!ReferenceEquals(iteratorOwner, context.Transaction))
    {
      ReturnIterator();
      iteratorOwner = context.Transaction;
      if (!iteratorOwner.IsReadOnly)
        iterator = iteratorOwner.RentIterator(reverse, 0, true);
    }
    positioned = false;
    // Row fetches cost a point read each: start small and grow, so LIMIT stops early.
    batch = (int)Math.Clamp(covering && limitHint >= 64 ? Math.Max(limitHint, 256) : limitHint, 1, DataChunk.DefaultCapacity);
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (rangeIndex >= ranges.Count)
      return null;
    buffer.EnsureCapacity(batch, Types, emitRowRefs);
    var output = buffer.Output;
    ResetNulls(output);
    var n = 0;
    var tx = context.Transaction;
    var limit = batch;
    batch = Math.Min(batch * 4, DataChunk.DefaultCapacity);
    if (!positioned && !emitRowRefs && ranges.Count == 1 && limit <= RangeCache.MaxRows &&
        buffer.TryReadPage(context, table, needed, reverse, ranges[0], limit, ref rangeIndex))
      return output;
    var it = iterator ??= tx.RentIterator(reverse, 0, true);
    var keys = buffer.Keys;
    var values = buffer.Values;
    while (n < limit && rangeIndex < ranges.Count)
    {
      var (lower, upper) = ranges[rangeIndex];
      if (!positioned)
      {
        checksUpper = buffer.Position(it, reverse, in lower, in upper);
        positioned = true;
      }
      // One call reads the entries of the chunk; an entry whose row is gone leaves
      // room for another read.
      var wanted = limit - n;
      var read = it.Read(keys.AsSpan(0, wanted), values.AsSpan(0, wanted));
      var first = 0;
      // A reverse seek reads at or below the upper end, which the range excludes;
      // only its first key can be the upper end.
      if (checksUpper && read > 0)
      {
        checksUpper = false;
        if (StoreKey.Compare(in keys[0], in upper) >= 0)
          first = 1;
      }
      for (var i = first; i < read; ++i)
      {
        ref readonly var key = ref keys[i];
        var entryValue = values[i];
        if (covering && codec.TryDecodeCovering(index, in key, entryValue, output, n, needed))
        {
          ++n;
          continue;
        }
        var rowKey = codec.RowKeyFromIndexEntry(index, in key, entryValue, builder);
        if (!tx.TryGet(in rowKey, out var rowValue, probe))
          continue;
        if (inlineColumns != null && !TableCodec.HasOutOfRow(rowValue) &&
            RowLayout.ReadVersion(rowValue, out var header) == table.Layout.Version)
        {
          var row = new RowReader(rowValue, table.Layout, header);
          foreach (var (ordinal, slot) in inlineColumns)
          {
            var vector = output.Columns[ordinal];
            if (slot < 0)
              vector.I64[n] = codec.LeadingInteger(in rowKey);
            else
              TableCodec.ReadInline(in row, slot, vector, n);
          }
        }
        else
          codec.DecodeInto(in rowKey, rowValue, output, n, needed, true, tx, activeReferences);
        if (emitRowRefs)
        {
          output.RowKeys[n] = rowKey;
          output.RowValues[n] = rowValue;
        }
        ++n;
      }
      // A short read ended the range.
      if (read < wanted || n == limit)
        buffer.SavePage(n, read, read < wanted);
      if (read < wanted)
        NextRange();
    }
    output.Count = n;
    if (n == 0)
      return null;
    if ((n & 0x3FF) == 0)
      context.CheckCancellation();
    return output;
  }

  void NextRange()
  {
    ++rangeIndex;
    positioned = false;
  }

  void ReturnIterator()
  {
    if (iterator != null)
      iteratorOwner.ReturnIterator(iterator, reverse, 0, true);
    iterator = null;
    iteratorOwner = null;
  }

  public override void Close()
  {
    ReturnIterator();
    buffer.ResetPage();
    ranges?.Clear();
  }

  public override string Describe() =>
      $"SEARCH {table.Name} USING {(covering ? "COVERING " : "")}INDEX {index.Name} ({seek.Columns.Count} columns)";
}

/// <summary>
/// Reads rows by full primary keys, or by full unique-index keys: no iterator.
/// </summary>
internal sealed class PointGetOp : Operator
{
  readonly TableDef table;

  /// <summary>The unique index the key values are for, or null for the primary key.</summary>
  readonly IndexDef index;

  readonly SeekSpec seek;

  bool[] needed;

  (int Slot, Vector Vector)[] projection;

  readonly bool emitRowRefs;

  readonly OutOfRowReferences references;

  bool[] activeReferences;

  TableCodec codec;

  List<(StoreKey Lower, StoreKey Upper)> keys;

  bool done;

  DataChunk output;

  readonly KeyBuilder builder = new();

  public PointGetOp(TableDef table, IndexDef index, SeekSpec seek, bool[] needed, bool emitRowRefs, OutOfRowReferences references = null)
  {
    this.references = references;
    this.table = table;
    this.index = index;
    this.seek = seek;
    this.needed = needed;
    this.emitRowRefs = emitRowRefs;
    singleKey = seek.IsSingleKey;
    if (singleKey && seek.Columns is [{ Type: SqlType.Integer, Descending: false, Values: [VParameter { Type: SqlType.Integer } parameter] }])
    {
      integerParameter = parameter.Index;
      builder.WriteInt64(seek.StorageId);
      prefix = builder.ToKey();
    }
    else if (singleKey && !emitRowRefs && seek.Columns is [{ Type: SqlType.Text, Values: [VParameter { Type: SqlType.Text } text] }] &&
        UniqueRowidHints.Column(table, index) is >= 0 and var ordinal)
    {
      textParameter = text.Index;
      textSlot = table.LayoutPositionOfOrdinal[ordinal];
      builder.WriteInt64(table.StorageId);
      prefix = builder.ToKey();
    }
    var types = table.Columns.Select(c => c.Type).ToList();
    if (table.IsRowidTable)
      types.Add(SqlType.Integer);
    Types = [.. types];
  }

  public override bool[] Needed => needed;

  readonly bool singleKey;

  readonly int integerParameter = -1;

  readonly int textParameter = -1;

  readonly int textSlot;

  readonly StoreKey prefix;

  RowidProbe probe;

  // A single seek always returns the same vectors. Bind a plain SELECT list
  // to them once and drop columns used only to construct the search key.
  public bool BindProjection(VExpr[] expressions, Vector[] columns)
  {
    if (!singleKey || emitRowRefs)
      return false;
    foreach (var expression in expressions)
    {
      if (expression is not VColumn column)
        return false;
      var i = column.Index;
      if (table.IsRowidTable && (i == table.Columns.Length || i == table.RowidColumn))
        continue;
      if (table.LayoutPositionOfOrdinal[i] < 0)
        return false;
    }

    needed = new bool[Types.Length];
    output = new DataChunk(new Vector[Types.Length], 1);
    for (var c = 0; c < columns.Length; ++c)
    {
      var i = ((VColumn)expressions[c]).Index;
      needed[i] = true;
      columns[c] = output.Columns[i] ??= new Vector(Types[i], 1);
    }
    projection = new (int, Vector)[needed.Count(n => n)];
    var p = 0;
    for (var i = 0; i < needed.Length; ++i)
      if (needed[i])
        projection[p++] = (i == table.Columns.Length ? -1 : table.LayoutPositionOfOrdinal[i], output.Columns[i]);
    return true;
  }

  // A direct write can use the fetched key and value without buffering a
  // target list. An IN seek can return many rows even from a unique index.
  public bool SingleWriteTarget => singleKey && emitRowRefs;

  public bool PrimaryWriteTarget => SingleWriteTarget && index == null;

  // Open has built the exact key and registered the read dependency. A direct
  // update can use the same transaction read without decoding a chunk.
  public byte[] ReadPrimaryTarget(ExecContext context, out StoreKey key, out bool fromCheckpoint)
  {
    key = single;
    fromCheckpoint = false;
    return hasSingle && context.Transaction.TryGetWriteTarget(in key, probe, out var value, out fromCheckpoint) ? value : null;
  }

  StoreKey single;

  bool hasSingle;

  bool BuildSingleKey(ExecContext context)
  {
    if (integerParameter >= 0)
    {
      ref readonly var value = ref context.Parameters[integerParameter];
      if (value.IsNull)
        return false;
      if (value.Type == SqlType.Integer && prefix.TryAppendInteger(value.Int64, out single))
        return true;
    }
    return seek.TryBuildKey(context, codec, builder, out single);
  }

  protected override void OpenCore(ExecContext context)
  {
    context.Transaction.TrackSerializableRead(table);
    if (codec == null)
    {
      codec = new TableCodec(table);
      if (singleKey && table.IsRowidTable && (index != null || !seek.Columns[0].IsNull))
        probe = new RowidProbe(codec);
    }
    activeReferences = references?.For(context.Transaction);
    if (singleKey)
    {
      // The text parameter can go straight to the row. Encode its index
      // key only when the hint cannot answer this lookup.
      hasSingle = textParameter >= 0 || BuildSingleKey(context);
    }
    else
      keys = seek.Ranges(context, codec, builder, keys ?? [], points: true);
    done = false;
  }

  bool Fetch(ExecContext context, in StoreKey key, int n)
  {
    if (index != null)
      return FetchIndex(context, key, n);
    var tx = context.Transaction;
    return tx.TryGet(in key, out var value, probe) && Emit(tx, in key, value, n);
  }

  bool FetchIndex(ExecContext context, StoreKey key, int n)
  {
    var tx = context.Transaction;
    UniqueRowidHints hints = null;
    uint hash = 0;
    if (textParameter >= 0)
    {
      ref readonly var text = ref context.Parameters[textParameter];
      if (text.IsNull)
        return false;
      // Writers need the index in their read set and can see intermediate
      // states of a statement. Only a read-only snapshot can use uniqueness here.
      if (tx.IsReadOnly && text.Type == SqlType.Text &&
          !RowLayout.IsOutOfRow(text.Bytes, context.Database.Options.OutOfRowThreshold))
        hints = context.Database.Store.RowCache?.UniqueRowids;
      if (hints != null)
      {
        hash = UniqueRowidHints.Hash(index.StorageId, text.Span);
        var id = hints.Find(hash);
        if (id != 0)
        {
          if (!prefix.TryAppendInteger(id, out key))
            key = TableCodec.RowidKey(builder, table.StorageId, id);
          if (tx.TryGet(in key, out var row, probe) && MatchesText(row, text.Span))
            return Emit(tx, in key, row, n);
        }
      }
      if (!seek.TryBuildKey(context, codec, builder, out key))
        return false;
    }
    if (!tx.TryGet(in key, out var entry))
      return false;
    var rowKey = codec.RowKeyFromIndexEntry(index, in key, entry, builder);
    if (!tx.TryGet(in rowKey, out var value, probe))
      return false;
    hints?.Add(hash, codec.LeadingInteger(in rowKey));
    return Emit(tx, in rowKey, value, n);
  }

  bool MatchesText(byte[] value, ReadOnlySpan<byte> text)
  {
    if (RowLayout.ReadVersion(value, out var header) != table.Layout.Version)
      return false;
    var row = new RowReader(value, table.Layout, header);
    return !row.IsNull(textSlot) && (!row.HasOutOfRow || !row.IsOutOfRow(textSlot)) &&
        row.GetBytes(textSlot).Span.SequenceEqual(text);
  }

  bool Emit(Transactions.Transaction tx, in StoreKey rowKey, byte[] value, int n)
  {
    if (projection != null)
    {
      var layout = table.Layout;
      if ((value[0] & Overflow.RowFlag) == 0 && RowLayout.ReadVersion(value, out var header) == layout.Version)
      {
        var row = new RowReader(value, layout, header);
        foreach (var (slot, vector) in projection)
        {
          vector.ResetNulls(1);
          if (slot < 0)
            vector.I64[0] = codec.LeadingInteger(in rowKey);
          else
            TableCodec.ReadInline(in row, slot, vector, 0);
        }
        return true;
      }
      // Older layouts and overflow descriptors need the full decoder.
      foreach (var (_, vector) in projection)
        vector.ResetNulls(1);
    }
    codec.DecodeInto(in rowKey, value, output, n, needed, true, tx, activeReferences);
    if (emitRowRefs)
    {
      output.RowKeys[n] = rowKey;
      output.RowValues[n] = value;
    }
    return true;
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (done)
      return null;
    done = true;
    if (projection != null)
      return hasSingle && Fetch(context, in single, 0) ? output : null;
    var count = keys?.Count ?? 1;
    if (output == null)
    {
      output = NewChunk(Types, Math.Max(1, Math.Min(count, DataChunk.DefaultCapacity)));
    }
    else
      ResetNulls(output);
    if (count > 1)
    {
      foreach (var c in output.Columns)
        c.EnsureCapacity(count);
    }
    if (emitRowRefs && (output.RowKeys == null || output.RowKeys.Length < count))
    {
      output.RowKeys = new StoreKey[Math.Max(count, 1)];
      output.RowValues = new byte[Math.Max(count, 1)][];
    }
    var n = 0;
    if (keys == null)
    {
      if (hasSingle && Fetch(context, in single, 0))
        n = 1;
    }
    else
    {
      foreach (var (lower, _) in keys)
      {
        if (Fetch(context, in lower, n))
          ++n;
      }
    }
    output.Count = n;
    return n == 0 ? null : output;
  }

  public override void Close() => keys?.Clear();

  public override string Describe() =>
      index == null ? $"SEARCH {table.Name} USING PRIMARY KEY (point)" : $"SEARCH {table.Name} USING INDEX {index.Name} (point)";
}
