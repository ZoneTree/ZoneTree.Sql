using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Types;
using ZoneTree.Transactional;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// An index nested-loop join: for each outer row, looks up the inner table's rows by a key
/// prefix, through its primary key or an index, instead of scanning the inner table.
/// </summary>
/// <remarks>
/// The planner picks it when few outer rows meet a large inner table on the leading
/// columns of one of its keys. A lookup on a whole unique key is a point read, which the
/// row cache serves when hot; a prefix is a seek and a short iteration. The output is the
/// outer columns, then the inner table's columns and rowid, as a hash join's.
/// </remarks>
internal sealed class IndexJoinOp : Operator
{
  readonly Operator outer;

  readonly TableDef table;

  readonly IndexDef index;

  readonly VExpr[] keys;

  readonly Vector[] values;

  readonly KeyColumn[] keyColumns;

  readonly bool rowidKey;

  readonly bool unique;

  readonly VExpr filter;

  readonly int outerWidth;

  readonly bool[] innerNeeded;

  readonly bool[] outputNeeded;

  readonly int[] outerColumns;

  readonly int[] innerColumns;

  readonly bool covering;

  readonly VirtualColumns beforeFilter;

  readonly VirtualColumns afterFilter;

  readonly SqlType[] innerTypes;

  TableCodec codec;

  readonly KeyBuilder builder = new();

  readonly KeyBuilder rowKeys = new();

  ITransactionIterator<StoreKey, byte[]> iterator;

  Transactions.Transaction iteratorOwner;

  DataChunk inner;

  int[] outerRowOf;

  readonly Queue<DataChunk> pending = new();

  readonly Stack<DataChunk> free = new();

  DataChunk returned;

  DataChunk countBatch;

  long pendingMatches;

  /// <param name="outer">The operator whose rows drive the lookups.</param>
  /// <param name="table">The inner table.</param>
  /// <param name="index">The index to look up through, or null for the table's primary key.</param>
  /// <param name="keys">Values over outer rows for the access's leading key columns.</param>
  /// <param name="unique">The keys cover a unique key: a lookup finds at most one row.</param>
  /// <param name="filter">The inner table's own conditions, over its rows, or null.</param>
  /// <param name="needed">Inner columns read by the plan, including filters and join keys.</param>
  /// <param name="covering">The index entry supplies all needed columns.</param>
  /// <param name="beforeFilter">Virtual inputs to the inner predicate.</param>
  /// <param name="afterFilter">Additional virtual values needed on matching rows.</param>
  public IndexJoinOp(Operator outer, TableDef table, IndexDef index, VExpr[] keys, bool unique, VExpr filter,
      bool[] needed, bool covering, VirtualColumns beforeFilter, VirtualColumns afterFilter)
  {
    this.outer = outer;
    this.table = table;
    this.index = index;
    this.keys = keys;
    values = new Vector[keys.Length];
    this.unique = unique;
    this.filter = filter;
    rowidKey = index == null && table.IsRowidTable;
    keyColumns = index != null ? index.Columns : table.Key;
    outerWidth = outer.Types.Length;
    var types = table.Columns.Select(c => c.Type).ToList();
    if (table.IsRowidTable)
      types.Add(SqlType.Integer);
    innerTypes = [.. types];
    this.beforeFilter = beforeFilter;
    this.afterFilter = afterFilter;
    innerNeeded = afterFilter?.Inputs ?? beforeFilter?.Inputs ?? needed;
    this.covering = covering;
    Types = [.. outer.Types, .. innerTypes];
    // Chained joins keep their input ordinals. Copy only populated slots,
    // including the keys and filters needed by later joins.
    outputNeeded = new bool[Types.Length];
    if (outer.Needed is { } outerNeeded)
      outerNeeded.CopyTo(outputNeeded, 0);
    else
      Array.Fill(outputNeeded, true, 0, outerWidth);
    needed.CopyTo(outputNeeded, outerWidth);
    outerColumns = Enumerable.Range(0, outerWidth).Where(c => outputNeeded[c]).ToArray();
    innerColumns = Enumerable.Range(0, innerTypes.Length).Where(c => needed[c]).ToArray();
  }

  public override bool[] Needed => countBatch == null ? outputNeeded : [];

  public Operator Outer => outer;

  /// <summary>For a plain COUNT(*), each visible entry contributes one row with no columns.</summary>
  public bool TryCountOnly()
  {
    if (filter != null || index != null && !covering)
      return false;
    Types = [];
    countBatch = NewChunk(Types);
    return true;
  }

  public override IEnumerable<Operator> Children => [outer];

  protected override void OpenCore(ExecContext context)
  {
    context.Transaction.TrackSerializableRead(table);
    codec ??= new TableCodec(table);
    outer.Open(context);
    pending.Clear();
    pendingMatches = 0;
    if (!unique || index != null && !index.Unique)
    {
      if (iterator == null || !ReferenceEquals(iteratorOwner, context.Transaction))
      {
        ReturnIterator();
        iteratorOwner = context.Transaction;
        iterator = iteratorOwner.RentIterator(false, 0, true);
      }
    }
  }

  void ReturnIterator()
  {
    if (iterator == null)
      return;
    iteratorOwner.ReturnIterator(iterator, false, 0, true);
    iterator = null;
    iteratorOwner = null;
  }

  protected override DataChunk NextCore(ExecContext context)
  {
    if (returned != null)
    {
      free.Push(returned);
      returned = null;
    }
    while (pending.Count == 0 && pendingMatches == 0)
    {
      var chunk = outer.Next(context);
      if (chunk == null)
        return null;
      if (chunk.Count > 0)
        Join(chunk, context);
    }
    if (countBatch != null)
    {
      countBatch.Count = (int)Math.Min(pendingMatches, DataChunk.DefaultCapacity);
      pendingMatches -= countBatch.Count;
      return countBatch;
    }
    returned = pending.Dequeue();
    return returned;
  }

  /// <summary>Probes one outer chunk and either counts matches or queues joined rows.</summary>
  void Join(DataChunk chunk, ExecContext context)
  {
    var tx = context.Transaction;
    for (var k = 0; k < keys.Length; ++k)
      values[k] = keys[k].Evaluate(chunk, context);
    if (countBatch == null)
    {
      outerRowOf ??= new int[DataChunk.DefaultCapacity];
      inner ??= NewChunk(innerTypes);
      ResetNulls(inner);
    }
    var m = 0;
    for (var r = 0; r < chunk.Count; ++r)
    {
      if (!WritePrefix(r))
        continue;
      if (unique && (index == null || index.Unique))
      {
        var entryKey = builder.ToKey();
        if (tx.TryGet(in entryKey, out var entry))
        {
          if (countBatch != null)
            ++pendingMatches;
          else
            Add(chunk, r, in entryKey, entry, ref m, context);
        }
        continue;
      }
      var lower = builder.ToKey();
      // Consecutive integer probes cover exactly one range. Only a count can
      // combine them without tracking which outer row owns each match.
      if (countBatch != null && keys.Length == 1 && keys[0].Type == SqlType.Integer)
      {
        var end = IntegerRunEnd(values[0], r, chunk.Count, keyColumns[0].Descending);
        if (end != r)
        {
          r = end;
          WritePrefix(r);
        }
      }
      builder.AppendPrefixEnd();
      var upper = builder.ToKey();
      var it = iterator;
      // The iterator ends at the prefix's end: it reads no entry past it.
      it.Seek(in lower, in upper, false);
      if (countBatch != null)
      {
        while (it.Next())
        {
          if (++pendingMatches % DataChunk.DefaultCapacity == 0)
            context.CheckCancellation();
        }
        continue;
      }
      while (it.Next())
      {
        var key = it.CurrentKey;
        Add(chunk, r, in key, it.CurrentValue, ref m, context);
      }
    }
    Emit(chunk, m, context);
  }

  static int IntegerRunEnd(Vector v, int row, int count, bool descending)
  {
    if (v.IsConstant)
      return row;
    var step = descending ? -1L : 1L;
    var last = descending ? long.MinValue : long.MaxValue;
    while (row + 1 < count && v.I64[row] != last && !v.IsNull(row + 1) && v.I64[row + 1] == v.I64[row] + step)
      ++row;
    return row;
  }

  /// <summary>Writes the lookup key for outer row r; false when a key value is NULL, which matches nothing.</summary>
  bool WritePrefix(int r)
  {
    builder.Clear();
    builder.WriteInt64(index?.StorageId ?? table.StorageId);
    for (var k = 0; k < values.Length; ++k)
    {
      var v = values[k];
      if (v.IsNull(r))
        return false;
      var value = v.Get(r);
      if (rowidKey)
      {
        builder.WriteInt64(value.Int64);
        continue;
      }
      var column = keyColumns[k];
      // Secondary indexes can include the hidden rowid after the declared columns.
      codec.WriteKeyValue(builder, in value, innerTypes[column.Ordinal], column.Descending, column.Collation);
    }
    return true;
  }

  void Add(DataChunk chunk, int outerRow, in StoreKey key, byte[] value, ref int m, ExecContext context)
  {
    if (!covering || !codec.TryDecodeCovering(index, in key, value, inner, m, innerNeeded))
    {
      var rowKey = key;
      if (index != null)
      {
        rowKey = codec.RowKeyFromIndexEntry(index, in key, value, rowKeys);
        if (!context.Transaction.TryGet(in rowKey, out value))
          return;
      }
      codec.DecodeInto(in rowKey, value, inner, m, innerNeeded, true, context.Transaction);
    }
    outerRowOf[m] = outerRow;
    if (++m == DataChunk.DefaultCapacity)
    {
      Emit(chunk, m, context);
      m = 0;
      ResetNulls(inner);
    }
  }

  /// <summary>Filters the first m inner rows and queues them joined to their outer rows.</summary>
  void Emit(DataChunk chunk, int m, ExecContext context)
  {
    if (m == 0)
      return;
    inner.Count = m;
    beforeFilter?.Evaluate(inner, context);
    Vector mask = filter?.Evaluate(inner, context);
    if (afterFilter != null)
    {
      if (mask != null)
      {
        m = SelectInner(mask, m);
        if (m == 0)
          return;
        mask = null;
      }
      afterFilter.Evaluate(inner, context);
    }
    var output = RentJoinOutput(free, m);
    var n = 0;
    for (var i = 0; i < m; ++i)
    {
      if (mask != null && (mask.IsNull(i) || mask.I64[mask.IsConstant ? 0 : i] == 0))
        continue;
      var o = outerRowOf[i];
      foreach (var c in outerColumns)
        output.Columns[c].CopyRow(chunk.Columns[c], o, n);
      foreach (var c in innerColumns)
        output.Columns[outerWidth + c].CopyRow(inner.Columns[c], i, n);
      ++n;
    }
    output.Count = n;
    if (n > 0)
      pending.Enqueue(output);
    else
      free.Push(output);
  }

  // The lookup owns these flat vectors. Selected ordinals are increasing,
  // so gathering in place never overwrites a row we still need to read.
  int SelectInner(Vector mask, int count)
  {
    if (mask.IsConstant)
      return mask.IsNull(0) || mask.I64[0] == 0 ? 0 : count;
    Span<int> rows = stackalloc int[count];
    var n = Kernels.SelectTrue(mask.I64.AsSpan(0, count), VectorKernels.Nulls(mask, count), rows);
    if (n != 0 && n != count)
    {
      inner.Gather(inner, rows[..n]);
      for (var i = 0; i < n; ++i)
        outerRowOf[i] = outerRowOf[rows[i]];
    }
    return n;
  }

  public override void Close()
  {
    Array.Clear(values);
    outer.Close();
    ReturnIterator();
  }

  public override string Describe() =>
      $"INDEX JOIN {table.Name} USING {(index == null ? "PRIMARY KEY" : (covering ? "COVERING INDEX " : "INDEX ") + index.Name)} ({keys.Length} columns)" +
      (countBatch == null ? "" : " COUNT ONLY");
}
