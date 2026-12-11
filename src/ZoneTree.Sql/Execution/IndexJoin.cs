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

  readonly KeyColumn[] keyColumns;

  readonly bool rowidKey;

  readonly bool unique;

  readonly VExpr filter;

  readonly int outerWidth;

  readonly bool[] needed;

  readonly SqlType[] innerTypes;

  TableCodec codec;

  readonly KeyBuilder builder = new();

  readonly KeyBuilder rowKeys = new();

  ITransactionIterator<StoreKey, byte[]> iterator;

  Transactions.Transaction iteratorOwner;

  DataChunk inner;

  readonly int[] outerRowOf = new int[DataChunk.DefaultCapacity];

  readonly Queue<DataChunk> pending = new();

  readonly Stack<DataChunk> free = new();

  DataChunk returned;

  /// <param name="outer">The operator whose rows drive the lookups.</param>
  /// <param name="table">The inner table.</param>
  /// <param name="index">The index to look up through, or null for the table's primary key.</param>
  /// <param name="keys">Values over outer rows for the access's leading key columns.</param>
  /// <param name="unique">The keys cover a unique key: a lookup finds at most one row.</param>
  /// <param name="filter">The inner table's own conditions, over its rows, or null.</param>
  public IndexJoinOp(Operator outer, TableDef table, IndexDef index, VExpr[] keys, bool unique, VExpr filter)
  {
    this.outer = outer;
    this.table = table;
    this.index = index;
    this.keys = keys;
    this.unique = unique;
    this.filter = filter;
    rowidKey = index == null && table.IsRowidTable;
    keyColumns = index != null ? index.Columns : table.Key;
    outerWidth = outer.Types.Length;
    var types = table.Columns.Select(c => c.Type).ToList();
    if (table.IsRowidTable)
      types.Add(SqlType.Integer);
    innerTypes = [.. types];
    needed = Enumerable.Repeat(true, innerTypes.Length).ToArray();
    Types = [.. outer.Types, .. innerTypes];
  }

  public Operator Outer => outer;

  public override IEnumerable<Operator> Children => [outer];

  protected override void OpenCore(ExecContext context)
  {
    codec ??= new TableCodec(table);
    outer.Open(context);
    pending.Clear();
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
    while (pending.Count == 0)
    {
      var chunk = outer.Next(context);
      if (chunk == null)
        return null;
      if (chunk.Count > 0)
        Join(chunk, context);
    }
    returned = pending.Dequeue();
    return returned;
  }

  /// <summary>Looks up every row of an outer chunk; queues the joined rows.</summary>
  void Join(DataChunk chunk, ExecContext context)
  {
    var tx = context.Transaction;
    var values = new Vector[keys.Length];
    for (var k = 0; k < keys.Length; ++k)
      values[k] = keys[k].Evaluate(chunk, context);
    inner ??= NewChunk(innerTypes);
    ResetNulls(inner);
    var m = 0;
    for (var r = 0; r < chunk.Count; ++r)
    {
      if (!WritePrefix(values, r))
        continue;
      if (rowidKey && unique || index == null && unique)
      {
        var rowKey = builder.ToKey();
        if (tx.TryGet(in rowKey, out var row))
          Add(chunk, r, in rowKey, row, ref m, context);
        continue;
      }
      if (index != null && unique && index.Unique)
      {
        var entryKey = builder.ToKey();
        if (tx.TryGet(in entryKey, out var entry))
        {
          var rowKey = codec.RowKeyFromIndexEntry(index, in entryKey, entry, rowKeys);
          if (tx.TryGet(in rowKey, out var row))
            Add(chunk, r, in rowKey, row, ref m, context);
        }
        continue;
      }
      var lower = builder.ToKey();
      builder.AppendPrefixEnd();
      var upper = builder.ToKey();
      var it = iterator;
      // The iterator ends at the prefix's end: it reads no entry past it.
      it.Seek(in lower, in upper, false);
      while (it.Next())
      {
        var key = it.CurrentKey;
        if (index == null)
        {
          Add(chunk, r, in key, it.CurrentValue, ref m, context);
          continue;
        }
        var rowKey = codec.RowKeyFromIndexEntry(index, in key, it.CurrentValue, rowKeys);
        if (tx.TryGet(in rowKey, out var row))
          Add(chunk, r, in rowKey, row, ref m, context);
      }
    }
    Emit(chunk, m, context);
  }

  /// <summary>Writes the lookup key for outer row r; false when a key value is NULL, which matches nothing.</summary>
  bool WritePrefix(Vector[] values, int r)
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
      codec.WriteKeyValue(builder, in value, table.Columns[column.Ordinal].Type, column.Descending, column.Collation);
    }
    return true;
  }

  void Add(DataChunk chunk, int outerRow, in StoreKey rowKey, byte[] row, ref int m, ExecContext context)
  {
    codec.DecodeInto(in rowKey, row, inner, m, needed, true, context.Transaction);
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
    Vector mask = filter?.Evaluate(inner, context);
    var output = free.Count > 0 ? free.Pop() : NewChunk(Types);
    ResetNulls(output);
    var n = 0;
    for (var i = 0; i < m; ++i)
    {
      if (mask != null && (mask.IsNull(i) || mask.I64[mask.IsConstant ? 0 : i] == 0))
        continue;
      var o = outerRowOf[i];
      for (var c = 0; c < outerWidth; ++c)
        output.Columns[c].CopyRow(chunk.Columns[c], o, n);
      for (var c = 0; c < innerTypes.Length; ++c)
        output.Columns[outerWidth + c].CopyRow(inner.Columns[c], i, n);
      ++n;
    }
    output.Count = n;
    if (n > 0)
      pending.Enqueue(output);
    else
      free.Push(output);
  }

  public override void Close()
  {
    outer.Close();
    ReturnIterator();
  }

  public override string Describe() =>
      $"INDEX JOIN {table.Name} USING {(index == null ? "PRIMARY KEY" : "INDEX " + index.Name)} ({keys.Length} columns)";
}
