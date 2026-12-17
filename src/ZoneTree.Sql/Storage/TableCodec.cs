using System.Runtime.CompilerServices;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Transactions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// Encodes and decodes the keys and rows of one table and its index entries.
/// </summary>
/// <remarks>
/// A row's values are an array by column ordinal, then the rowid for a rowid table.
/// Not thread-safe: each executor owns its codecs.
/// </remarks>
internal sealed class TableCodec
{
  public readonly TableDef Table;

  readonly KeyBuilder keys = new();

  /// <summary>Index entry keys have their own builder, so a row key's bytes stay valid while entries are built.</summary>
  readonly KeyBuilder entryKeys = new();

  /// <summary>The keys of out-of-row chunks read while decoding.</summary>
  readonly KeyBuilder overflowKeys = new();

  bool[] indexed;

  readonly SqlValue[] layoutValues;

  readonly int firstStored;

  byte[] collateScratch;

  readonly byte[] keyScratch = new byte[16];

  /// <summary>For each stored layout version, its position for each ordinal, or -1.</summary>
  readonly Dictionary<int, int[]> layoutMaps = [];

  /// <summary>
  /// The value of an index entry whose row key is in the entry's key: no bytes.
  /// ZoneTree reads an empty value from disk as the shared empty array, so
  /// scanning these entries allocates no value arrays.
  /// </summary>
  public static readonly byte[] PlainIndexValue = [];

  public TableCodec(TableDef table)
  {
    Table = table;
    layoutValues = new SqlValue[table.Layout.Count];
    // When the key comes first or last, the stored columns often form a
    // contiguous slice. Encode directly from that slice on inserts and updates.
    var ordinals = table.StoredOrdinals;
    firstStored = ordinals.Length > 0 ? ordinals[0] : 0;
    for (var p = 1; p < ordinals.Length; ++p)
      if (ordinals[p] != firstStored + p)
      {
        firstStored = -1;
        break;
      }
    DecimalScales = table.Columns.Select(DecimalScale.Of).ToArray();
  }

  /// <summary>
  /// The scale of each DECIMAL(p, s) column by ordinal, or -1: keys drop trailing zeros, so a
  /// value decoded from a key gets its column's scale back (<see cref="DecimalScale.Restore"/>).
  /// </summary>
  public readonly int[] DecimalScales;

  public int RowWidth => Table.Columns.Length + (Table.IsRowidTable ? 1 : 0);

  public int RowidSlot => Table.Columns.Length;

  // ───────────────────────────── Keys ─────────────────────────────

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public void WriteKeyValue(KeyBuilder builder, in SqlValue value, SqlType type, bool descending, Collation collation)
  {
    if (type == SqlType.Text && collation != Collation.Binary && !value.IsNull)
    {
      builder.WriteText(Comparison.Collate(value.Span, collation, ref collateScratch), descending);
      return;
    }
    builder.Write(in value, type, descending);
  }

  /// <summary>Writes the row key of a row into the builder; returns the length of the storage-id prefix.</summary>
  public int WriteRowKey(KeyBuilder builder, ReadOnlySpan<SqlValue> row)
  {
    builder.Clear();
    builder.WriteInt64(Table.StorageId);
    var prefix = builder.Length;
    if (Table.IsRowidTable)
    {
      builder.WriteInt64(row[RowidSlot].Int64);
      return prefix;
    }
    foreach (var k in Table.Key)
    {
      var c = Table.Columns[k.Ordinal];
      WriteKeyValue(builder, in row[k.Ordinal], c.Type, k.Descending, k.Collation);
    }
    return prefix;
  }

  public StoreKey RowKey(ReadOnlySpan<SqlValue> row)
  {
    WriteRowKey(keys, row);
    return keys.ToKey();
  }

  public static StoreKey RowidKey(KeyBuilder builder, int storageId, long rowid)
  {
    builder.Clear();
    builder.WriteInt64(storageId);
    builder.WriteInt64(rowid);
    return builder.ToKey();
  }

  bool WriteIndexColumns(IndexDef index, ReadOnlySpan<SqlValue> row)
  {
    var b = entryKeys;
    b.Clear();
    b.WriteInt64(index.StorageId);
    var hasNull = false;
    var columns = index.Columns;
    for (var i = 0; i < columns.Length; ++i)
    {
      var c = columns[i];
      if (c.IsExpression)
      {
        var expressions = index.KeyExpressions;
        var computed = expressions.Evaluate(i, row);
        hasNull |= computed.IsNull;
        WriteKeyValue(b, in computed, expressions.Types[i], c.Descending, c.Collation);
        continue;
      }
      var type = c.Ordinal == RowidSlot ? SqlType.Integer : Table.Columns[c.Ordinal].Type;
      ref readonly var v = ref row[c.Ordinal];
      hasNull |= v.IsNull;
      WriteKeyValue(b, in v, type, c.Descending, c.Collation);
    }
    return hasNull;
  }

  /// <summary>A unique key already checked for NULL needs no row suffix or entry value for a lookup.</summary>
  public StoreKey UniqueLookupKey(IndexDef index, ReadOnlySpan<SqlValue> row)
  {
    WriteIndexColumns(index, row);
    return entryKeys.ToKey();
  }

  /// <summary>
  /// Builds an index entry for a row: its key, and its value. The row key's bytes
  /// after the table's storage id identify the row.
  /// </summary>
  public void IndexEntry(IndexDef index, ReadOnlySpan<SqlValue> row, ReadOnlySpan<byte> rowKeySuffix, out StoreKey key, out byte[] value)
  {
    key = IndexKey(index, row, rowKeySuffix, out var unique);
    if (unique)
    {
      value = new byte[1 + rowKeySuffix.Length];
      value[0] = 1;
      rowKeySuffix.CopyTo(value.AsSpan(1));
      return;
    }
    value = PlainIndexValue;
  }

  public StoreKey IndexKey(IndexDef index, ReadOnlySpan<SqlValue> row, ReadOnlySpan<byte> rowKeySuffix,
      out bool unique)
  {
    var hasNull = WriteIndexColumns(index, row);
    unique = index.Unique && !hasNull;
    if (!unique)
      entryKeys.AppendRaw(rowKeySuffix);
    return entryKeys.ToKey();
  }

  /// <summary>True when a unique index entry exists for these values (no NULL), with its value.</summary>
  public bool HasNullIn(IndexDef index, ReadOnlySpan<SqlValue> row)
  {
    var columns = index.Columns;
    for (var i = 0; i < columns.Length; ++i)
    {
      var c = columns[i];
      if (c.IsExpression ? index.KeyExpressions.Evaluate(i, row).IsNull : row[c.Ordinal].IsNull)
        return true;
    }
    return false;
  }

  /// <summary>
  /// The row key an index entry points to: the table's storage id, then the suffix kept
  /// in the entry's value (unique entries) or at the end of the entry's key.
  /// </summary>
  public StoreKey RowKeyFromIndexEntry(IndexDef index, in StoreKey entryKey, byte[] entryValue, KeyBuilder builder)
  {
    builder.Clear();
    builder.WriteInt64(Table.StorageId);
    if (entryValue.Length > 1)
    {
      builder.AppendRaw(entryValue.AsSpan(1));
      return builder.ToKey();
    }
    var bytes = KeyBytes(in entryKey, out var length);
    var reader = new KeyReader(bytes, 0, length);
    reader.Skip();
    for (var i = 0; i < index.Columns.Length; ++i)
      reader.Skip();
    builder.AppendRaw(bytes.AsSpan(reader.Position, length - reader.Position));
    return builder.ToKey();
  }

  /// <summary>The bytes of a key: the long key's array, or a scratch copy of a short key.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public byte[] KeyBytes(in StoreKey key, out int length)
  {
    if (key.Long != null)
    {
      length = key.Long.Length;
      return key.Long;
    }
    length = key.CopyTo(keyScratch);
    return keyScratch;
  }

  /// <summary>Reads just the first integer after the table's storage id.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public long LeadingInteger(in StoreKey key)
  {
    // The storage id and a small ascending positive key often fit in the first
    // big-endian word. The tag gives the number of bytes following it.
    var prefix = 1 + Math.Abs((int)(key.P0 >> 56) - KeyTags.IntegerZero);
    var word = key.P0 << (prefix * 8);
    var width = (int)(word >> 56) - KeyTags.IntegerZero;
    if (width > 0 && prefix + 1 + width <= sizeof(ulong))
      return (long)((word << 8) >> ((sizeof(ulong) - width) * 8));
    return ReadLeadingInteger(in key);
  }

  long ReadLeadingInteger(in StoreKey key)
  {
    var bytes = KeyBytes(in key, out var length);
    var reader = new KeyReader(bytes, 0, length);
    reader.Skip();
    return reader.ReadInt64();
  }

  // ───────────────────────────── Rows ─────────────────────────────

  /// <summary>
  /// Encodes a row in the current layout. TEXT and BLOB values longer than threshold, and
  /// references to out-of-row values, get descriptors and set outOfRow: the caller writes the
  /// chunks of the values that need them.
  /// </summary>
  public byte[] EncodeRow(ReadOnlySpan<SqlValue> row, int threshold, out bool outOfRow)
  {
    if (firstStored >= 0)
      return Table.Layout.Encode(row.Slice(firstStored, layoutValues.Length), threshold, out outOfRow);
    StageRow(row);
    return Table.Layout.Encode(layoutValues, threshold, out outOfRow);
  }

  /// <summary>
  /// Copies a row's stored values into layout order for <see cref="EncodeStaged"/>; a caller may
  /// replace some first, as an update replaces an unchanged out-of-row value by a reference that keeps it.
  /// </summary>
  public Span<SqlValue> StageRow(ReadOnlySpan<SqlValue> row)
  {
    var ordinals = Table.StoredOrdinals;
    for (var p = 0; p < ordinals.Length; ++p)
      layoutValues[p] = row[ordinals[p]];
    return layoutValues;
  }

  /// <summary>Encodes the values <see cref="StageRow"/> staged.</summary>
  public byte[] EncodeStaged(int threshold, out bool outOfRow) => Table.Layout.Encode(layoutValues, threshold, out outOfRow);

  /// <summary>
  /// For each ordinal (and the rowid's slot), true when the row's key or an index reads the
  /// column: a primary-key column (a collated one keeps its value in the row too), or an index's
  /// key or INCLUDE column, a column in a key expression or in a partial index's condition. Key and
  /// index maintenance needs these values; others may stay out-of-row references.
  /// </summary>
  public bool[] IndexedOrdinals => indexed ??= IndexedOrdinalsOf(Table);

  public static bool[] IndexedOrdinalsOf(TableDef table, IndexDef only = null, bool includeGuarded = false)
  {
    var result = new bool[table.Columns.Length + 1];
    foreach (var k in table.Key)
    {
      if (k.Ordinal >= 0)
        result[k.Ordinal] = true;
    }
    foreach (var index in table.Indexes)
    {
      if (only != null && index != only)
        continue;
      if (!includeGuarded && index.Where != null && table.HasVirtualColumns)
      {
        foreach (var i in index.Partial.Inputs)
          result[i] = true;
        continue;
      }
      IncludeEntry(index, result, includeExpressions: !includeGuarded);
      // Function invalidation must see even guarded references. For evaluation,
      // use the bound inputs so a skipped branch never forces a virtual value.
      if (includeGuarded && index.HasExpressions)
        foreach (var expression in index.Expressions)
          if (expression != null)
            IncludeNames(expression);
      if (index.Where != null)
        IncludeNames(index.Where);
    }
    return result;

    void IncludeNames(Parsing.Expr expression)
    {
      foreach (var node in Parsing.SqlNodes.Descendants(expression))
        if (node is Parsing.ColumnExpr ce && table.FindColumn(ce.Column) is { } column)
          result[column.Ordinal] = true;
    }
  }

  internal static void IncludeEntry(IndexDef index, bool[] result, bool includeExpressions = true)
  {
    foreach (var column in index.Columns)
      if (!column.IsExpression)
        result[column.Ordinal] = true;
    foreach (var ordinal in index.Include)
      result[ordinal] = true;
    if (!includeExpressions || !index.HasExpressions)
      return;
    var read = new HashSet<int>();
    foreach (var e in index.KeyExpressions.Bound)
      if (e != null)
        Binding.BoundExprs.Columns(e, read);
    foreach (var ordinal in read)
      if ((uint)ordinal < (uint)result.Length)
        result[ordinal] = true;
  }

  /// <summary>Writes the key prefix of the chunks of a row's value in a column into the builder; returns its length.</summary>
  public int BeginOverflowPrefix(KeyBuilder b, in StoreKey rowKey, int columnId)
  {
    var bytes = KeyBytes(in rowKey, out var length);
    var reader = new KeyReader(bytes, 0, length);
    reader.Skip();
    return Overflow.BeginPrefix(b, Table.OverflowStorageId, bytes.AsSpan(reader.Position, length - reader.Position), columnId);
  }

  /// <summary>True when a stored row has out-of-row values.</summary>
  public static bool HasOutOfRow(byte[] value) => (value[0] & Overflow.RowFlag) != 0;

  /// <summary>
  /// The out-of-row values of a stored row, read in its own layout, so a dropped column's count
  /// too: (column id, length) pairs. Null when the row has none.
  /// </summary>
  public List<(int ColumnId, int Length)> OutOfRowOf(byte[] value)
  {
    if (!HasOutOfRow(value))
      return null;
    var layout = LayoutOf(value, out var header);
    var reader = new RowReader(value, layout, header);
    var result = new List<(int ColumnId, int Length)>();
    for (var p = 0; p < layout.Count; ++p)
    {
      if (layout.IsVariable[p] && !reader.IsNull(p) && reader.IsOutOfRow(p))
        result.Add((layout.ColumnIds[p], reader.OutOfRowLength(p)));
    }
    return result;
  }

  /// <summary>
  /// An out-of-row value of the row whose key bytes start at the row key: read into one array,
  /// or, when reference is set, a reference that reads it later.
  /// </summary>
  BytesRef OutOfRow(Transaction tx, byte[] keyBytes, int suffixStart, int keyLength, int columnId, int length, bool reference)
  {
    var b = overflowKeys;
    var prefix = Overflow.BeginPrefix(b, Table.OverflowStorageId, keyBytes.AsSpan(suffixStart, keyLength - suffixStart), columnId);
    return reference ? Overflow.Reference(b, prefix, length) : new BytesRef(Overflow.Read(tx, b, prefix, length));
  }

  /// <summary>Reads the value a reference stands for, in the given transaction.</summary>
  public BytesRef Resolve(Transaction tx, in BytesRef reference) => Overflow.Read(tx, overflowKeys, in reference);

  /// <summary>The value at a position of a row, its out-of-row value read or referenced.</summary>
  SqlValue Get(in RowReader reader, int position, Transaction tx, in StoreKey key, bool reference)
  {
    if (!reader.HasOutOfRow || !reader.Layout.IsVariable[position] || reader.IsNull(position) || !reader.IsOutOfRow(position))
      return reader.Get(position);
    var bytes = KeyBytes(in key, out var length);
    var keyReader = new KeyReader(bytes, 0, length);
    keyReader.Skip();
    var value = OutOfRow(tx, bytes, keyReader.Position, length, reader.Layout.ColumnIds[position], reader.OutOfRowLength(position), reference);
    return reader.Layout.Types[position] == SqlType.Text ? SqlValue.Text(in value) : SqlValue.Blob(in value);
  }

  int[] LayoutMap(RowLayout layout)
  {
    if (layoutMaps.TryGetValue(layout.Version, out var map))
      return map;
    map = new int[Table.Columns.Length];
    for (var o = 0; o < map.Length; ++o)
      map[o] = layout.PositionOf(Table.Columns[o].ColumnId);
    layoutMaps[layout.Version] = map;
    return map;
  }

  RowLayout LayoutOf(byte[] value, out int headerLength)
  {
    var version = RowLayout.ReadVersion(value, out headerLength);
    if (version == Table.Layout.Version)
      return Table.Layout;
    if (!Table.Layouts.TryGetValue(version, out var layout))
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Corrupt, $"row of table {Table.Name} has unknown layout version {version}");
    return layout;
  }

  /// <summary>Reads a fixed-width predicate column by its slot in the current layout.</summary>
  public SqlValue ReadOlderFixedColumn(byte[] value, int slot)
  {
    var layout = LayoutOf(value, out var header);
    var ordinal = Table.StoredOrdinals[slot];
    var position = LayoutMap(layout)[ordinal];
    return position < 0 ? MissingValue(Table.Columns[ordinal]) : new RowReader(value, layout, header).Get(position);
  }

  /// <summary>
  /// Decodes the requested columns (all by default) by ordinal. Out-of-row values are read in
  /// tx; with referenceUnindexed, those of columns no index reads stay references instead
  /// (<see cref="IndexedOrdinals"/>), for callers that only maintain indexes.
  /// </summary>
  public void DecodeRow(in StoreKey key, byte[] value, Span<SqlValue> row, Transaction tx, bool referenceUnindexed = false,
      bool[] needed = null, VirtualColumns virtuals = null)
  {
    DecodeStoredRow(in key, value, row, tx, referenceUnindexed && virtuals == null, virtuals?.Inputs ?? needed);
    virtuals?.EvaluateRow(Table, row);
  }

  void DecodeStoredRow(in StoreKey key, byte[] value, Span<SqlValue> row, Transaction tx, bool referenceUnindexed, bool[] needed)
  {
    DecodeKey(in key, row, needed);
    var layout = LayoutOf(value, out var header);
    var reader = new RowReader(value, layout, header);
    var outOfRow = reader.HasOutOfRow;
    var indexedOrdinals = outOfRow && referenceUnindexed ? IndexedOrdinals : null;
    if (layout == Table.Layout)
    {
      var ordinals = Table.StoredOrdinals;
      for (var p = 0; p < ordinals.Length; ++p)
      {
        var ordinal = ordinals[p];
        if (needed == null || needed[ordinal])
          row[ordinal] = outOfRow ? Get(in reader, p, tx, in key, indexedOrdinals != null && !indexedOrdinals[ordinal]) : reader.Get(p);
      }
      return;
    }
    var map = LayoutMap(layout);
    foreach (var c in Table.Columns)
    {
      if ((needed != null && !needed[c.Ordinal]) || (Table.KeyPositionOfOrdinal[c.Ordinal] >= 0 && Table.LayoutPositionOfOrdinal[c.Ordinal] < 0))
        continue;
      var p = map[c.Ordinal];
      row[c.Ordinal] = p >= 0 ? Get(in reader, p, tx, in key, indexedOrdinals != null && !indexedOrdinals[c.Ordinal]) : MissingValue(c);
    }
  }

  // Only an older layout needs these. Convert each constant once per codec,
  // including UTF-8 encoding, exact decimal parsing and the declared scale.
  SqlValue[] missingValues;

  SqlValue MissingValue(ColumnDef column)
  {
    if (column.Default == null)
      return SqlValue.NullOf(column.Type);
    missingValues ??= new SqlValue[Table.Columns.Length];
    ref var value = ref missingValues[column.Ordinal];
    if (value.Type == SqlType.Null)
      value = ConstantDefault(column);
    return value;
  }

  internal static SqlValue ConstantDefault(ColumnDef column)
  {
    if (column.Default is Parsing.LiteralExpr literal)
    {
      if (literal.Kind is Parsing.LiteralKind.CurrentDate or Parsing.LiteralKind.CurrentTime or Parsing.LiteralKind.CurrentTimestamp)
        throw ZoneTreeSqlException.Error("Cannot add a column with non-constant default");
      return DecimalScale.Assign(Binding.Binder.BindConstant(literal, column.Type).Value, column);
    }
    // A parenthesized signed literal is parsed as a unary expression.
    var binder = new Binding.Binder(CatalogSnapshot.Empty, column.DefaultSql, null, false);
    if (binder.BindStandalone(column.Default, column.Type) is not Binding.BoundConstant constant)
      throw ZoneTreeSqlException.Error("Cannot add a column with non-constant default");
    return DecimalScale.Assign(constant.Value, column);
  }

  /// <summary>Decodes the key columns into values; when needed is given, only those ordinals.</summary>
  public void DecodeKey(in StoreKey key, Span<SqlValue> row, bool[] needed)
  {
    var bytes = KeyBytes(in key, out var length);
    var reader = new KeyReader(bytes, 0, length);
    reader.Skip();
    if (Table.IsRowidTable)
    {
      var rowid = reader.ReadInt64();
      row[RowidSlot] = SqlValue.Integer(rowid);
      if (Table.RowidColumn >= 0)
        row[Table.RowidColumn] = SqlValue.Integer(rowid);
      return;
    }
    var shortKey = key.Long == null;
    for (var k = 0; k < Table.Key.Length; ++k)
    {
      var ordinal = Table.Key[k].Ordinal;
      var column = Table.Columns[ordinal];
      // A collated key column keeps its original value in the row.
      if (Table.Key[k].Collation != Collation.Binary || (needed != null && !needed[ordinal]))
      {
        reader.Skip();
        continue;
      }
      var v = reader.Read(column.Type);
      if (shortKey && column.Type is SqlType.Text or SqlType.Blob && !v.IsNull)
        v = column.Type == SqlType.Text ? SqlValue.Text(v.Span.ToArray()) : SqlValue.Blob(v.Span.ToArray());
      else if (column.Type == SqlType.Decimal)
        v = DecimalScale.Restore(in v, DecimalScales[ordinal]);
      row[ordinal] = v;
    }
  }

  /// <summary>Reads the needed index and primary key columns directly from a covering index entry.</summary>
  public bool TryDecodeCovering(IndexDef index, in StoreKey key, byte[] value, DataChunk output, int row, bool[] needed)
  {
    var bytes = KeyBytes(in key, out var length);
    var reader = new KeyReader(bytes, 0, length);
    reader.Skip();
    var shortKey = key.Long == null;
    if (!DecodeKeyColumns(ref reader, index.Columns, shortKey, output, row, needed))
      return false;
    // Unique entries keep the row key in the value. Otherwise it follows the index columns.
    if (value.Length > 1)
    {
      reader = new KeyReader(value, 1, value.Length - 1);
      shortKey = false;
    }
    if (Table.IsRowidTable)
    {
      var rowid = reader.ReadInt64();
      if (needed[RowidSlot])
        output.Columns[RowidSlot].I64[row] = rowid;
      if (Table.RowidColumn >= 0 && needed[Table.RowidColumn])
        output.Columns[Table.RowidColumn].I64[row] = rowid;
    }
    else
      DecodeKeyColumns(ref reader, Table.Key, shortKey, output, row, needed);
    return true;
  }

  bool DecodeKeyColumns(ref KeyReader reader, KeyColumn[] columns, bool shortKey, DataChunk output, int row, bool[] needed)
  {
    foreach (var c in columns)
    {
      if (c.IsExpression || c.Ordinal == RowidSlot || !needed[c.Ordinal] || c.Collation != Collation.Binary)
      {
        reader.Skip();
        continue;
      }
      var type = Table.Columns[c.Ordinal].Type;
      var vector = output.Columns[c.Ordinal];
      // These key types already have the vector's physical representation. Nullable
      // index entries still go through the typed NULL path below.
      if (vector.I64 != null && !reader.PeekIsNull())
      {
        vector.SetNotNull(row);
        switch (type)
        {
          case SqlType.Integer:
            vector.I64[row] = reader.ReadInt64();
            continue;
          case SqlType.Date:
            vector.I64[row] = reader.ReadDate();
            continue;
          case SqlType.Timestamp:
          case SqlType.Time:
            vector.I64[row] = reader.ReadTicks();
            continue;
        }
      }
      var v = reader.Read(type);
      // Only a stored non-key column can distinguish -0.0 from 0.0.
      // Both signs sort as the same key. Fetch that row for a zero.
      if (type is SqlType.Real or SqlType.Decimal && !v.IsNull &&
          (type == SqlType.Real ? v.Double == 0 : v.DecimalValue == 0m) && !Table.Columns[c.Ordinal].IsPrimaryKey)
        return false;
      if (shortKey && type is SqlType.Text or SqlType.Blob && !v.IsNull)
        v = type == SqlType.Text ? SqlValue.Text(v.Span.ToArray()) : SqlValue.Blob(v.Span.ToArray());
      else if (type == SqlType.Decimal)
        v = DecimalScale.Restore(in v, DecimalScales[c.Ordinal]);
      vector.Set(row, in v);
    }
    return true;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static void ReadInline(in RowReader row, int slot, Vector vector, int n)
  {
    if (row.IsNull(slot))
      vector.SetNull(n);
    else if (vector.I64 != null)
      vector.I64[n] = row.GetInt64(slot);
    else if (vector.F64 != null)
      vector.F64[n] = row.GetDouble(slot);
    else if (vector.Bytes != null)
      vector.Bytes[n] = row.GetBytes(slot);
    else if (vector.Dec != null)
      vector.Dec[n] = row.GetDecimal(slot);
    else
      vector.Guids[n] = row.GetGuid(slot);
  }

  /// <summary>
  /// Decodes the needed output columns of a stored row into row `row` of the chunk:
  /// the table's columns by ordinal, then the rowid. An out-of-row value is read in tx, or,
  /// for a column that references marks, left as a reference to its chunks.
  /// </summary>
  public void DecodeInto(in StoreKey key, byte[] value, DataChunk chunk, int row, bool[] needed, bool anyStoredNeeded, Transaction tx, bool[] references = null)
  {
    var columns = chunk.Columns;
    var bytes = KeyBytes(in key, out var length);
    var reader = new KeyReader(bytes, 0, length);
    reader.Skip();
    var suffixStart = reader.Position;
    if (Table.IsRowidTable)
    {
      var rowid = reader.ReadInt64();
      if (needed[RowidSlot])
        columns[RowidSlot].I64[row] = rowid;
      if (Table.RowidColumn >= 0 && needed[Table.RowidColumn])
        columns[Table.RowidColumn].I64[row] = rowid;
    }
    else
      DecodeKeyColumns(ref reader, Table.Key, key.Long == null, chunk, row, needed);
    if (!anyStoredNeeded)
      return;
    var layout = LayoutOf(value, out var header);
    var rr = new RowReader(value, layout, header);
    var outOfRow = rr.HasOutOfRow;
    if (layout == Table.Layout)
    {
      var ordinals = Table.StoredOrdinals;
      var types = layout.Types;
      for (var p = 0; p < ordinals.Length; ++p)
      {
        var ordinal = ordinals[p];
        if (!needed[ordinal])
          continue;
        var vector = columns[ordinal];
        if (rr.IsNull(p))
        {
          vector.SetNull(row);
          continue;
        }
        switch (types[p])
        {
          case SqlType.Real:
            vector.F64[row] = rr.GetDouble(p);
            break;
          case SqlType.Text:
          case SqlType.Blob:
            vector.Bytes[row] = outOfRow && rr.IsOutOfRow(p)
                ? OutOfRow(tx, bytes, suffixStart, length, layout.ColumnIds[p], rr.OutOfRowLength(p), references != null && references[ordinal])
                : rr.GetBytes(p);
            break;
          case SqlType.Decimal:
            vector.Dec[row] = rr.GetDecimal(p);
            break;
          case SqlType.Uuid:
            vector.Guids[row] = rr.GetGuid(p);
            break;
          default:
            vector.I64[row] = rr.GetInt64(p);
            break;
        }
      }
      return;
    }
    var map = LayoutMap(layout);
    foreach (var c in Table.Columns)
    {
      if (!needed[c.Ordinal] || Table.LayoutPositionOfOrdinal[c.Ordinal] < 0 && Table.KeyPositionOfOrdinal[c.Ordinal] >= 0)
        continue;
      var p = map[c.Ordinal];
      var v = p >= 0 ? (outOfRow ? Get(in rr, p, tx, in key, references != null && references[c.Ordinal]) : rr.Get(p)) : MissingValue(c);
      columns[c.Ordinal].Set(row, in v);
    }
  }

  /// <summary>Reads one row's values back out of a chunk into an array by ordinal.</summary>
  public static void ReadRow(DataChunk chunk, int row, Span<SqlValue> values)
  {
    for (var c = 0; c < values.Length && c < chunk.Columns.Length; ++c)
      values[c] = chunk.Columns[c].Get(row);
  }
}
