using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// The layout of the stored (non-key) columns of one table schema version.
/// </summary>
/// <remarks>
/// A row is:
/// <code>
/// byte    header: bits 0-3 format version (1); bits 4-5 offset width code (1, 2 or 4 bytes);
///         bit 6 set when some value is out of row; bit 7 reserved
/// varint  schema version
/// bytes   null bitmap, one bit per stored column
/// bytes   out-of-row bitmap, one bit per stored column: only when bit 6 is set
/// bytes   fixed section: each fixed-width column at an offset known from the layout
/// bytes   end offsets of the variable-width columns, in the offset width
/// bytes   variable-width data: each inline value, or an out-of-row value's descriptor
/// </code>
/// A fixed slot exists even for a NULL, so reading a fixed column is one offset. A TEXT or BLOB
/// value longer than the threshold is stored out of row (<see cref="Overflow"/>): its slot holds
/// a descriptor, the value's length as a 4-byte little-endian integer. A row without one has bit 6
/// clear and no out-of-row bitmap, so it costs nothing extra to write or read.
/// </remarks>
internal sealed class RowLayout
{
  public const byte FormatVersion = 1;

  /// <summary>The format byte followed by a single-byte schema version.</summary>
  public const int ShortHeaderLength = 2;

  public int Version { get; }

  public bool HasShortHeader => Version < 128;

  /// <summary>The column ids stored by this layout, in layout order.</summary>
  public int[] ColumnIds { get; }

  public SqlType[] Types { get; }

  /// <summary>Per layout position: the fixed offset, or the variable-width index.</summary>
  public int[] Slots { get; }

  public bool[] IsVariable { get; }

  public int FixedSize { get; }

  public int VariableCount { get; }

  public int NullBytes { get; }

  public int Count => ColumnIds.Length;

  public RowLayout(int version, int[] columnIds, SqlType[] types)
  {
    Version = version;
    ColumnIds = columnIds;
    Types = types;
    Slots = new int[columnIds.Length];
    IsVariable = new bool[columnIds.Length];
    var fixedOffset = 0;
    var variableIndex = 0;
    for (var i = 0; i < types.Length; ++i)
    {
      if (types[i].IsVariableWidth())
      {
        IsVariable[i] = true;
        Slots[i] = variableIndex++;
      }
      else
      {
        Slots[i] = fixedOffset;
        fixedOffset += types[i].FixedWidth();
      }
    }
    FixedSize = fixedOffset;
    VariableCount = variableIndex;
    NullBytes = (types.Length + 7) >> 3;
  }

  public int PositionOf(int columnId) => Array.IndexOf(ColumnIds, columnId);

  /// <summary>
  /// Copies a run of non-null INTEGER, TIME or TIMESTAMP values at one fixed offset.
  /// The caller resumes normal decoding at the first row that needs a different layout,
  /// an extra bitmap for out-of-row values, or a null flag in the result.
  /// </summary>
  public int ReadInt64Column(ReadOnlySpan<byte[]> rows, int slot, Span<long> output)
  {
    var version = Version;
    if (!HasShortHeader)
      return 0;
    var at = ShortHeaderLength + NullBytes + Slots[slot];
    var nullByte = ShortHeaderLength + (slot >> 3);
    var bit = 1 << (slot & 7);
    for (var i = 0; i < rows.Length; ++i)
    {
      var row = rows[i];
      if (row[1] != version || (row[0] & Overflow.RowFlag) != 0 || (row[nullByte] & bit) != 0)
        return i;
      output[i] = BinaryPrimitives.ReadInt64LittleEndian(row.AsSpan(at));
    }
    return rows.Length;
  }

  /// <summary>
  /// Copies a run of rows' non-null values of fixed-size columns, by slot, into their vectors from row offset on, as
  /// <see cref="RowReader"/> reads each. The caller resumes normal decoding at the first row that needs a different
  /// layout, an extra bitmap for out-of-row values, or a null flag in the result.
  /// </summary>
  public int ReadFixedColumns(ReadOnlySpan<byte[]> rows, ReadOnlySpan<int> slots, ReadOnlySpan<Vector> vectors, int offset)
  {
    if (!HasShortHeader)
      return 0;
    var version = Version;
    var count = slots.Length;
    Span<int> at = stackalloc int[count];
    Span<int> nullAt = stackalloc int[count];
    Span<int> bits = stackalloc int[count];
    for (var c = 0; c < count; ++c)
    {
      at[c] = ShortHeaderLength + NullBytes + Slots[slots[c]];
      nullAt[c] = ShortHeaderLength + (slots[c] >> 3);
      bits[c] = 1 << (slots[c] & 7);
    }
    for (var i = 0; i < rows.Length; ++i)
    {
      var row = rows[i];
      if (row[1] != version || (row[0] & Overflow.RowFlag) != 0)
        return i;
      for (var c = 0; c < count; ++c)
      {
        if ((row[nullAt[c]] & bits[c]) != 0)
          return i;
      }
      var target = offset + i;
      for (var c = 0; c < count; ++c)
      {
        var vector = vectors[c];
        var value = row.AsSpan(at[c]);
        switch (Types[slots[c]])
        {
          case SqlType.Real:
            vector.F64[target] = BinaryPrimitives.ReadDoubleLittleEndian(value);
            break;
          case SqlType.Decimal:
            vector.Dec[target] = RowReader.ReadDecimal(value);
            break;
          case SqlType.Uuid:
            vector.Guids[target] = new Guid(value[..16]);
            break;
          case SqlType.Boolean:
            vector.I64[target] = value[0];
            break;
          case SqlType.Date:
            vector.I64[target] = BinaryPrimitives.ReadInt32LittleEndian(value);
            break;
          default:
            vector.I64[target] = BinaryPrimitives.ReadInt64LittleEndian(value);
            break;
        }
      }
    }
    return rows.Length;
  }

  /// <summary>
  /// Selects positions in a batch of 64-bit values in an inclusive range.
  /// A sort can also retain nulls for its own null ordering.
  /// A different schema version needs the scan's layout-aware path for this batch.
  /// </summary>
  public int SelectInt64Range(ReadOnlySpan<byte[]> rows, int slot, long low, long high, Span<ushort> selection,
      bool keepNulls = false)
  {
    if (low > high)
      return 0;
    var version = Version;
    if (!HasShortHeader)
      return -1;
    var nullBytes = NullBytes;
    var at = ShortHeaderLength + nullBytes + Slots[slot];
    var nullByte = ShortHeaderLength + (slot >> 3);
    var bit = 1 << (slot & 7);
    // Unsigned distance tests both bounds, even for ranges crossing zero.
    var width = unchecked((ulong)(high - low));
    var count = 0;
    for (var i = 0; i < rows.Length; ++i)
    {
      var row = rows[i];
      if (row[1] != version)
        return -1;
      // On a miss the next row overwrites this position. This avoids
      // branching on the distribution of values in the column.
      selection[count] = (ushort)i;
      if ((row[nullByte] & bit) != 0)
      {
        if (keepNulls)
          ++count;
        continue;
      }
      var offset = (row[0] & Overflow.RowFlag) == 0 ? at : at + nullBytes;
      var value = BinaryPrimitives.ReadInt64LittleEndian(row.AsSpan(offset, sizeof(long)));
      count += unchecked((ulong)(value - low)) <= width ? 1 : 0;
    }
    return count;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static int VarIntLength(uint value)
  {
    var n = 1;
    while (value >= 0x80)
    {
      value >>= 7;
      ++n;
    }
    return n;
  }

  /// <summary>Reads the schema version of a stored row.</summary>
  public static int ReadVersion(byte[] row, out int headerLength)
  {
    uint value = 0;
    var shift = 0;
    var i = 1;
    while (true)
    {
      var b = row[i++];
      value |= (uint)(b & 0x7F) << shift;
      if (b < 0x80)
        break;
      shift += 7;
    }
    headerLength = i;
    return (int)value;
  }

  /// <summary>
  /// Encodes a row. The values are in layout order and already have the layout's types. A TEXT or
  /// BLOB value longer than threshold, or a reference to an out-of-row value, gets a descriptor in
  /// its slot, and outOfRow is set: the caller writes the chunks of the values that need them.
  /// </summary>
  public byte[] Encode(ReadOnlySpan<SqlValue> values, int threshold, out bool outOfRow)
  {
    // A value over the maximum length takes the out-of-row path too, which refuses it.
    var limit = threshold < Overflow.MaxLength ? threshold : Overflow.MaxLength;
    var variableLength = 0;
    for (var i = 0; i < values.Length; ++i)
    {
      if (IsVariable[i] && !values[i].IsNull)
      {
        var bytes = values[i].Bytes;
        if (bytes.Length > limit || bytes.Offset < 0)
        {
          outOfRow = true;
          return EncodeOutOfRow(values, threshold);
        }
        variableLength += bytes.Length;
      }
    }
    outOfRow = false;
    var widthCode = variableLength <= byte.MaxValue ? 0 : variableLength <= ushort.MaxValue ? 1 : 2;
    var width = 1 << widthCode;
    var versionLength = VarIntLength((uint)Version);
    var header = 1 + versionLength;
    var fixedStart = header + NullBytes;
    var endsStart = fixedStart + FixedSize;
    var dataStart = endsStart + VariableCount * width;
    var row = new byte[dataStart + variableLength];
    row[0] = (byte)(FormatVersion | (widthCode << 4));
    var v = (uint)Version;
    var p = 1;
    while (v >= 0x80)
    {
      row[p++] = (byte)(v | 0x80);
      v >>= 7;
    }
    row[p] = (byte)v;
    var data = 0;
    for (var i = 0; i < values.Length; ++i)
    {
      ref readonly var value = ref values[i];
      if (value.IsNull)
      {
        row[header + (i >> 3)] |= (byte)(1 << (i & 7));
        if (IsVariable[i])
          WriteEnd(row, endsStart, Slots[i], width, data);
        continue;
      }
      if (IsVariable[i])
      {
        var span = value.Span;
        span.CopyTo(row.AsSpan(dataStart + data));
        data += span.Length;
        WriteEnd(row, endsStart, Slots[i], width, data);
        continue;
      }
      var at = row.AsSpan(fixedStart + Slots[i]);
      WriteFixed(at, Types[i], in value);
    }
    return row;
  }

  /// <summary>True when a stored value of this length, or a reference, goes out of row.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static bool IsOutOfRow(in BytesRef bytes, int threshold) => bytes.Length > threshold || bytes.Offset < 0;

  /// <summary>Encodes a row with out-of-row values: the header flag, the bitmap and the descriptors.</summary>
  byte[] EncodeOutOfRow(ReadOnlySpan<SqlValue> values, int threshold)
  {
    var variableLength = 0;
    for (var i = 0; i < values.Length; ++i)
    {
      if (!IsVariable[i] || values[i].IsNull)
        continue;
      var bytes = values[i].Bytes;
      if (bytes.Length > Overflow.MaxLength)
        throw Overflow.TooBig();
      variableLength += IsOutOfRow(in bytes, threshold) ? Overflow.DescriptorLength : bytes.Length;
    }
    var widthCode = variableLength <= byte.MaxValue ? 0 : variableLength <= ushort.MaxValue ? 1 : 2;
    var width = 1 << widthCode;
    var versionLength = VarIntLength((uint)Version);
    var header = 1 + versionLength;
    var bitmapStart = header + NullBytes;
    var fixedStart = bitmapStart + NullBytes;
    var endsStart = fixedStart + FixedSize;
    var dataStart = endsStart + VariableCount * width;
    var row = new byte[dataStart + variableLength];
    row[0] = (byte)(FormatVersion | (widthCode << 4) | Overflow.RowFlag);
    var v = (uint)Version;
    var p = 1;
    while (v >= 0x80)
    {
      row[p++] = (byte)(v | 0x80);
      v >>= 7;
    }
    row[p] = (byte)v;
    var data = 0;
    for (var i = 0; i < values.Length; ++i)
    {
      ref readonly var value = ref values[i];
      if (value.IsNull)
      {
        row[header + (i >> 3)] |= (byte)(1 << (i & 7));
        if (IsVariable[i])
          WriteEnd(row, endsStart, Slots[i], width, data);
        continue;
      }
      if (IsVariable[i])
      {
        var bytes = value.Bytes;
        if (IsOutOfRow(in bytes, threshold))
        {
          row[bitmapStart + (i >> 3)] |= (byte)(1 << (i & 7));
          BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(dataStart + data), bytes.Length);
          data += Overflow.DescriptorLength;
        }
        else
        {
          bytes.Span.CopyTo(row.AsSpan(dataStart + data));
          data += bytes.Length;
        }
        WriteEnd(row, endsStart, Slots[i], width, data);
        continue;
      }
      WriteFixed(row.AsSpan(fixedStart + Slots[i]), Types[i], in value);
    }
    return row;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static void WriteEnd(byte[] row, int endsStart, int index, int width, int end)
  {
    var at = endsStart + index * width;
    switch (width)
    {
      case 1:
        row[at] = (byte)end;
        break;
      case 2:
        BinaryPrimitives.WriteUInt16LittleEndian(row.AsSpan(at), (ushort)end);
        break;
      default:
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(at), end);
        break;
    }
  }

  public static void WriteFixed(Span<byte> at, SqlType type, in SqlValue value)
  {
    switch (type)
    {
      case SqlType.Integer:
      case SqlType.Time:
      case SqlType.Timestamp:
        BinaryPrimitives.WriteInt64LittleEndian(at, value.Int64);
        break;
      case SqlType.Real:
        BinaryPrimitives.WriteDoubleLittleEndian(at, value.Double);
        break;
      case SqlType.Boolean:
        at[0] = value.Int64 != 0 ? (byte)1 : (byte)0;
        break;
      case SqlType.Date:
        BinaryPrimitives.WriteInt32LittleEndian(at, (int)value.Int64);
        break;
      case SqlType.Decimal:
        {
          Span<int> bits = stackalloc int[4];
          decimal.GetBits(value.DecimalValue, bits);
          BinaryPrimitives.WriteInt32LittleEndian(at, bits[0]);
          BinaryPrimitives.WriteInt32LittleEndian(at[4..], bits[1]);
          BinaryPrimitives.WriteInt32LittleEndian(at[8..], bits[2]);
          BinaryPrimitives.WriteInt32LittleEndian(at[12..], bits[3]);
          break;
        }
      case SqlType.Uuid:
        value.Guid.TryWriteBytes(at);
        break;
      default:
        throw new InvalidOperationException($"Type {type} has no fixed slot.");
    }
  }
}

/// <summary>
/// Reads the columns of one stored row in place.
/// </summary>
internal readonly ref struct RowReader
{
  readonly byte[] row;

  readonly RowLayout layout;

  readonly int header;

  readonly int fixedStart;

  readonly int endsStart;

  readonly int dataStart;

  readonly int width;

  public RowReader(byte[] row, RowLayout layout, int headerLength)
  {
    this.row = row;
    this.layout = layout;
    header = headerLength;
    // A row with out-of-row values has their bitmap after the null bitmap.
    fixedStart = headerLength + layout.NullBytes * (1 + ((row[0] >> 6) & 1));
    endsStart = fixedStart + layout.FixedSize;
    width = 1 << ((row[0] >> 4) & 3);
    dataStart = endsStart + layout.VariableCount * width;
  }

  public RowLayout Layout => layout;

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool IsNull(int position) => (row[header + (position >> 3)] & (1 << (position & 7))) != 0;

  /// <summary>Replace a non-null integer in a new copy, retaining the original layout and chunk descriptors.</summary>
  public byte[] WithInteger(int position, long value)
  {
    var copy = row.AsSpan().ToArray();
    BinaryPrimitives.WriteInt64LittleEndian(copy.AsSpan(fixedStart + layout.Slots[position]), value);
    return copy;
  }

  /// <summary>True when some value of the row is out of row.</summary>
  public bool HasOutOfRow
  {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get => (row[0] & Overflow.RowFlag) != 0;
  }

  /// <summary>True when the value at a position is out of row; only for a row with <see cref="HasOutOfRow"/>.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool IsOutOfRow(int position) => (row[header + layout.NullBytes + (position >> 3)] & (1 << (position & 7))) != 0;

  /// <summary>The length of the out-of-row value at a position, from its descriptor.</summary>
  public int OutOfRowLength(int position) => BinaryPrimitives.ReadInt32LittleEndian(GetBytes(position).Span);

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public long GetInt64(int position)
  {
    var at = fixedStart + layout.Slots[position];
    return layout.Types[position] switch
    {
      SqlType.Boolean => row[at],
      SqlType.Date => BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(at)),
      _ => BinaryPrimitives.ReadInt64LittleEndian(row.AsSpan(at)),
    };
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public double GetDouble(int position) =>
      BinaryPrimitives.ReadDoubleLittleEndian(row.AsSpan(fixedStart + layout.Slots[position]));

  public decimal GetDecimal(int position) => ReadDecimal(row.AsSpan(fixedStart + layout.Slots[position], 16));

  /// <summary>A stored DECIMAL: its four words in the order the decimal constructor expects.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  internal static decimal ReadDecimal(ReadOnlySpan<byte> at)
  {
    if (BitConverter.IsLittleEndian)
      return new decimal(MemoryMarshal.Cast<byte, int>(at[..16]));
    Span<int> bits = stackalloc int[4];
    bits[0] = BinaryPrimitives.ReadInt32LittleEndian(at);
    bits[1] = BinaryPrimitives.ReadInt32LittleEndian(at[4..]);
    bits[2] = BinaryPrimitives.ReadInt32LittleEndian(at[8..]);
    bits[3] = BinaryPrimitives.ReadInt32LittleEndian(at[12..]);
    return new decimal(bits);
  }

  public Guid GetGuid(int position) => new(row.AsSpan(fixedStart + layout.Slots[position], 16));

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  int End(int index) => width switch
  {
    1 => row[endsStart + index],
    2 => BinaryPrimitives.ReadUInt16LittleEndian(row.AsSpan(endsStart + index * 2)),
    _ => BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(endsStart + index * 4)),
  };

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public BytesRef GetBytes(int position)
  {
    var index = layout.Slots[position];
    var start = index == 0 ? 0 : End(index - 1);
    var end = End(index);
    return new BytesRef(row, dataStart + start, end - start);
  }

  public SqlValue Get(int position)
  {
    var type = layout.Types[position];
    if (IsNull(position))
      return SqlValue.NullOf(type);
    return type switch
    {
      SqlType.Real => SqlValue.Real(GetDouble(position)),
      SqlType.Text => SqlValue.Text(GetBytes(position)),
      SqlType.Blob => SqlValue.Blob(GetBytes(position)),
      SqlType.Decimal => SqlValue.Decimal(GetDecimal(position)),
      SqlType.Uuid => SqlValue.Uuid(GetGuid(position)),
      _ => SqlValue.FromInt64(type, GetInt64(position)),
    };
  }
}
