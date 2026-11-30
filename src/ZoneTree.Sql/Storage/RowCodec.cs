using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// The layout of the stored (non-key) columns of one table schema version.
/// </summary>
/// <remarks>
/// A row is:
/// <code>
/// byte    header: bits 0-3 format version (1); bits 4-5 offset width code (1, 2 or 4 bytes)
/// varint  schema version
/// bytes   null bitmap, one bit per stored column
/// bytes   fixed section: each fixed-width column at an offset known from the layout
/// bytes   end offsets of the variable-width columns, in the offset width
/// bytes   variable-width data
/// </code>
/// A fixed slot exists even for a NULL, so reading a fixed column is one offset.
/// </remarks>
internal sealed class RowLayout
{
  public const byte FormatVersion = 1;

  public int Version { get; }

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
  /// Encodes a row. The values are in layout order and already have the layout's types.
  /// </summary>
  public byte[] Encode(ReadOnlySpan<SqlValue> values)
  {
    var variableLength = 0;
    for (var i = 0; i < values.Length; ++i)
    {
      if (IsVariable[i] && !values[i].IsNull)
        variableLength += values[i].Span.Length;
    }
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
    fixedStart = headerLength + layout.NullBytes;
    endsStart = fixedStart + layout.FixedSize;
    width = 1 << ((row[0] >> 4) & 3);
    dataStart = endsStart + layout.VariableCount * width;
  }

  public RowLayout Layout => layout;

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool IsNull(int position) => (row[header + (position >> 3)] & (1 << (position & 7))) != 0;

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

  public decimal GetDecimal(int position)
  {
    var at = row.AsSpan(fixedStart + layout.Slots[position]);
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
