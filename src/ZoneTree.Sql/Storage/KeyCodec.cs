using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// The tags of ZoneTree's CompositeKey format. Keys written here decode with
/// ZoneTree.Composite.CompositeKey, so CompositeKey.Format prints any SQL key.
/// </summary>
internal static class KeyTags
{
  public const byte Null = 0x01;
  public const byte Bytes = 0x02;
  public const byte String = 0x03;
  public const byte WideNegativeInteger = 0x04;
  public const byte IntegerZero = 0x0D;
  public const byte WidePositiveInteger = 0x16;
  public const byte Floating = 0x17;
  public const byte NegativeDecimal = 0x18;
  public const byte DecimalZero = 0x19;
  public const byte PositiveDecimal = 0x1A;
  public const byte False = 0x1B;
  public const byte True = 0x1C;
  public const byte DateTime = 0x1D;
  public const byte DateTimeOffset = 0x1E;
  public const byte DateOnly = 0x1F;
  public const byte TimeOnly = 0x20;
  public const byte TimeSpan = 0x21;
  public const byte Guid = 0x22;
  /// <summary>No element starts with it, so it bounds every key that extends a prefix.</summary>
  public const byte PrefixEnd = 0xFF;
  public const byte Escape = 0xFF;
  public const byte Terminator = 0x01;
  public const int DecimalExponentBias = 0x80;
  public const ulong SignBit = 0x8000_0000_0000_0000;
  public const ulong CanonicalNaN = 0x7FF8_0000_0000_0000;
}

/// <summary>
/// Builds keys in a reusable buffer. Not thread-safe; each executor owns its builders.
/// </summary>
internal sealed class KeyBuilder
{
  byte[] buffer;

  int length;

  public KeyBuilder(int capacity = 128)
  {
    buffer = new byte[capacity];
  }

  public int Length => length;

  public ReadOnlySpan<byte> Span => new(buffer, 0, length);

  public byte[] Buffer => buffer;

  public void Clear() => length = 0;

  /// <summary>Cuts the key back to a length it had before.</summary>
  public void Truncate(int newLength) => length = newLength;

  public StoreKey ToKey() => StoreKey.From(new ReadOnlySpan<byte>(buffer, 0, length));

  public byte[] ToArray() => new ReadOnlySpan<byte>(buffer, 0, length).ToArray();

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  void Ensure(int extra)
  {
    if (length + extra > buffer.Length)
      Grow(extra);
  }

  void Grow(int extra)
  {
    var size = Math.Max(buffer.Length * 2, length + extra);
    Array.Resize(ref buffer, size);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  void Byte(byte value)
  {
    Ensure(1);
    buffer[length++] = value;
  }

  void Complement(int from)
  {
    foreach (ref var b in buffer.AsSpan(from, length - from))
      b = (byte)~b;
  }

  public void AppendPrefixEnd() => Byte(KeyTags.PrefixEnd);

  /// <summary>Appends a 0x00 byte: the smallest key that sorts after this exact key.</summary>
  public void AppendZero() => Byte(0);

  public void AppendRaw(ReadOnlySpan<byte> bytes)
  {
    Ensure(bytes.Length);
    bytes.CopyTo(buffer.AsSpan(length));
    length += bytes.Length;
  }

  public void WriteNull(bool descending = false)
  {
    Byte(descending ? unchecked((byte)~KeyTags.Null) : KeyTags.Null);
  }

  public void WriteInt64(long value, bool descending = false)
  {
    var start = length;
    if (value >= 0)
      Unsigned((ulong)value);
    else
      Negative((ulong)(-(value + 1)) + 1);
    if (descending)
      Complement(start);
  }

  void Unsigned(ulong value)
  {
    if (value == 0)
    {
      Byte(KeyTags.IntegerZero);
      return;
    }
    var width = Width(value);
    Ensure(width + 1);
    buffer[length++] = (byte)(KeyTags.IntegerZero + width);
    BigEndian(value, width);
  }

  void Negative(ulong magnitude)
  {
    var width = Width(magnitude);
    Ensure(width + 1);
    buffer[length++] = (byte)(KeyTags.IntegerZero - width);
    BigEndian(~magnitude, width);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  internal static int Width(ulong value) => (64 - BitOperations.LeadingZeroCount(value) + 7) >> 3;

  void BigEndian(ulong value, int width)
  {
    var b = buffer;
    var l = length;
    for (var i = 0; i < width; ++i)
      b[l + i] = (byte)(value >> (8 * (width - 1 - i)));
    length += width;
  }

  void Fixed(byte tag, ulong value)
  {
    Ensure(9);
    buffer[length] = tag;
    BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(length + 1), value);
    length += 9;
  }

  public void WriteBoolean(bool value, bool descending = false)
  {
    var tag = value ? KeyTags.True : KeyTags.False;
    Byte(descending ? (byte)~tag : tag);
  }

  public void WriteDouble(double value, bool descending = false)
  {
    var start = length;
    Fixed(KeyTags.Floating, OrderedDouble(value));
    if (descending)
      Complement(start);
  }

  public static ulong OrderedDouble(double value)
  {
    ulong bits;
    if (double.IsNaN(value))
      bits = KeyTags.CanonicalNaN;
    else if (value == 0)
      bits = 0;
    else
      bits = (ulong)BitConverter.DoubleToInt64Bits(value);
    return (bits & KeyTags.SignBit) != 0 ? ~bits : bits | KeyTags.SignBit;
  }

  public void WriteTimestamp(long ticks, bool descending = false)
  {
    var start = length;
    Fixed(KeyTags.DateTime, (ulong)ticks);
    if (descending)
      Complement(start);
  }

  public void WriteTime(long ticks, bool descending = false)
  {
    var start = length;
    Fixed(KeyTags.TimeOnly, (ulong)ticks);
    if (descending)
      Complement(start);
  }

  public void WriteDate(int dayNumber, bool descending = false)
  {
    var start = length;
    Ensure(5);
    buffer[length] = KeyTags.DateOnly;
    BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(length + 1), (uint)dayNumber);
    length += 5;
    if (descending)
      Complement(start);
  }

  public void WriteGuid(Guid value, bool descending = false)
  {
    var start = length;
    Ensure(17);
    buffer[length] = KeyTags.Guid;
    var dest = buffer.AsSpan(length + 1, 16);
    value.TryWriteBytes(dest);
    dest[..4].Reverse();
    dest.Slice(4, 2).Reverse();
    dest.Slice(6, 2).Reverse();
    length += 17;
    if (descending)
      Complement(start);
  }

  public void WriteDecimal(decimal value, bool descending = false)
  {
    var start = length;
    Span<int> bits = stackalloc int[4];
    decimal.GetBits(value, bits);
    uint low = (uint)bits[0], middle = (uint)bits[1], high = (uint)bits[2];
    if ((low | middle | high) == 0)
    {
      Byte(KeyTags.DecimalZero);
    }
    else
    {
      var scale = (bits[3] >> 16) & 0xFF;
      var negative = bits[3] < 0;
      Span<byte> digits = stackalloc byte[29];
      var count = 0;
      while ((low | middle | high) != 0)
        digits[count++] = DivideByTen(ref low, ref middle, ref high);
      var trailing = 0;
      while (digits[trailing] == 0)
        ++trailing;
      Ensure(count + 3);
      buffer[length++] = negative ? KeyTags.NegativeDecimal : KeyTags.PositiveDecimal;
      var payload = length;
      buffer[length++] = (byte)(count - scale + KeyTags.DecimalExponentBias);
      for (var i = count - 1; i >= trailing; --i)
        buffer[length++] = (byte)('0' + digits[i]);
      buffer[length++] = 0;
      if (negative)
        Complement(payload);
    }
    if (descending)
      Complement(start);
  }

  static byte DivideByTen(ref uint low, ref uint middle, ref uint high)
  {
    ulong remainder = high;
    high = (uint)(remainder / 10);
    remainder = ((remainder % 10) << 32) | middle;
    middle = (uint)(remainder / 10);
    remainder = ((remainder % 10) << 32) | low;
    low = (uint)(remainder / 10);
    return (byte)(remainder % 10);
  }

  /// <summary>Writes UTF-8 text as a string element.</summary>
  public void WriteText(ReadOnlySpan<byte> utf8, bool descending = false)
  {
    var start = length;
    Escaped(KeyTags.String, utf8);
    if (descending)
      Complement(start);
  }

  public void WriteBlob(ReadOnlySpan<byte> bytes, bool descending = false)
  {
    var start = length;
    Escaped(KeyTags.Bytes, bytes);
    if (descending)
      Complement(start);
  }

  void Escaped(byte tag, ReadOnlySpan<byte> value)
  {
    Ensure(value.Length + 3);
    buffer[length++] = tag;
    var zero = value.IndexOf((byte)0);
    if (zero < 0)
    {
      value.CopyTo(buffer.AsSpan(length));
      length += value.Length;
    }
    else
    {
      while (true)
      {
        zero = value.IndexOf((byte)0);
        if (zero < 0)
        {
          Ensure(value.Length + 2);
          value.CopyTo(buffer.AsSpan(length));
          length += value.Length;
          break;
        }
        Ensure(zero + 4);
        value[..(zero + 1)].CopyTo(buffer.AsSpan(length));
        length += zero + 1;
        buffer[length++] = KeyTags.Escape;
        value = value[(zero + 1)..];
      }
    }
    Ensure(2);
    buffer[length++] = 0;
    buffer[length++] = KeyTags.Terminator;
  }

  /// <summary>
  /// Writes a value as the element of a column of the given type.
  /// </summary>
  public void Write(in SqlValue value, SqlType type, bool descending)
  {
    if (value.IsNull)
    {
      WriteNull(descending);
      return;
    }
    switch (type)
    {
      case SqlType.Integer:
        WriteInt64(value.Int64, descending);
        break;
      case SqlType.Real:
        WriteDouble(value.Double, descending);
        break;
      case SqlType.Text:
        WriteText(value.Span, descending);
        break;
      case SqlType.Blob:
        WriteBlob(value.Span, descending);
        break;
      case SqlType.Boolean:
        WriteBoolean(value.Int64 != 0, descending);
        break;
      case SqlType.Decimal:
        WriteDecimal(value.DecimalValue, descending);
        break;
      case SqlType.Date:
        WriteDate((int)value.Int64, descending);
        break;
      case SqlType.Time:
        WriteTime(value.Int64, descending);
        break;
      case SqlType.Timestamp:
        WriteTimestamp(value.Int64, descending);
        break;
      case SqlType.Uuid:
        WriteGuid(value.Guid, descending);
        break;
      default:
        throw new InvalidOperationException($"Cannot encode a key element of type {type}.");
    }
  }
}

/// <summary>
/// Reads the elements of a key in order.
/// </summary>
internal ref struct KeyReader
{
  readonly byte[] array;

  readonly int end;

  int position;

  public KeyReader(byte[] key)
  {
    array = key;
    end = key.Length;
    position = 0;
  }

  public KeyReader(byte[] key, int start, int length)
  {
    array = key;
    position = start;
    end = start + length;
  }

  public readonly int Position => position;

  public readonly bool AtEnd => position >= end;

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  readonly byte Mask() => array[position] >= 0x80 ? (byte)0xFF : (byte)0;

  /// <summary>The ascending tag of the next element.</summary>
  public readonly byte PeekTag() => (byte)(array[position] ^ Mask());

  public readonly bool PeekIsNull() => PeekTag() == KeyTags.Null;

  public long ReadInt64()
  {
    var mask = Mask();
    var tag = (byte)(array[position++] ^ mask);
    if (tag == KeyTags.IntegerZero)
      return 0;
    if (tag > KeyTags.IntegerZero && tag < KeyTags.WidePositiveInteger)
    {
      var width = tag - KeyTags.IntegerZero;
      var value = ReadBigEndian(width, mask);
      return (long)value;
    }
    if (tag < KeyTags.IntegerZero && tag > KeyTags.WideNegativeInteger)
    {
      var width = KeyTags.IntegerZero - tag;
      var stored = ReadBigEndian(width, mask);
      var widthMask = width == 8 ? ulong.MaxValue : (1UL << (8 * width)) - 1;
      var magnitude = ~stored & widthMask;
      return unchecked(-(long)magnitude);
    }
    throw new FormatException("The key element is not a 64-bit integer.");
  }

  ulong ReadBigEndian(int width, byte mask)
  {
    ulong value = 0;
    for (var i = 0; i < width; ++i)
      value = (value << 8) | (byte)(array[position + i] ^ mask);
    position += width;
    return value;
  }

  ulong ReadFixed64(byte mask)
  {
    var v = BinaryPrimitives.ReadUInt64BigEndian(array.AsSpan(position));
    position += 8;
    return mask == 0 ? v : ~v;
  }

  public double ReadDouble()
  {
    var mask = Mask();
    ++position;
    var ordered = ReadFixed64(mask);
    var bits = (ordered & KeyTags.SignBit) != 0 ? ordered & ~KeyTags.SignBit : ~ordered;
    return BitConverter.Int64BitsToDouble((long)bits);
  }

  public bool ReadBoolean()
  {
    var tag = (byte)(array[position] ^ Mask());
    ++position;
    return tag == KeyTags.True;
  }

  public long ReadTicks()
  {
    var mask = Mask();
    ++position;
    return (long)ReadFixed64(mask);
  }

  public int ReadDate()
  {
    var mask = Mask();
    ++position;
    var v = BinaryPrimitives.ReadUInt32BigEndian(array.AsSpan(position));
    position += 4;
    return (int)(mask == 0 ? v : ~v);
  }

  public Guid ReadGuid()
  {
    var mask = Mask();
    ++position;
    Span<byte> bytes = stackalloc byte[16];
    for (var i = 0; i < 16; ++i)
      bytes[i] = (byte)(array[position + i] ^ mask);
    position += 16;
    bytes[..4].Reverse();
    bytes.Slice(4, 2).Reverse();
    bytes.Slice(6, 2).Reverse();
    return new Guid(bytes);
  }

  public decimal ReadDecimal()
  {
    var mask = Mask();
    var tag = (byte)(array[position++] ^ mask);
    if (tag == KeyTags.DecimalZero)
      return 0m;
    var negative = tag == KeyTags.NegativeDecimal;
    var payloadMask = (byte)(negative ? mask ^ 0xFF : mask);
    var exponent = (byte)(array[position++] ^ payloadMask) - KeyTags.DecimalExponentBias;
    decimal value = 0;
    var digits = 0;
    while (true)
    {
      var b = (byte)(array[position++] ^ payloadMask);
      if (b == 0)
        break;
      value = value * 10 + (b - '0');
      ++digits;
    }
    // value = 0.d1..dn * 10^exponent = digits * 10^(exponent - n)
    var scale = digits - exponent;
    if (scale > 0)
      value /= Pow10(scale);
    else if (scale < 0)
      value *= Pow10(-scale);
    return negative ? -value : value;
  }

  static decimal Pow10(int n)
  {
    decimal r = 1;
    for (var i = 0; i < n; ++i)
      r *= 10;
    return r;
  }

  /// <summary>
  /// Reads a string or bytes element. The result points into the key array when the
  /// element has no escaped zero bytes and is ascending; otherwise it is a new array.
  /// </summary>
  public BytesRef ReadBytes()
  {
    var mask = Mask();
    var start = position + 1;
    SkipBytes(mask, out var escapes);
    var limit = position - 2;
    if (escapes == 0 && mask == 0)
      return new BytesRef(array, start, limit - start);
    var result = new byte[limit - start - escapes];
    var n = 0;
    for (var j = start; j < limit; ++j)
    {
      var b = (byte)(array[j] ^ mask);
      result[n++] = b;
      if (b == 0)
        ++j;
    }
    return new BytesRef(result);
  }

  // Locating a row key after an index prefix needs just the end of
  // each element, even when its bytes are escaped or descending.
  void SkipBytes(byte mask, out int escapes)
  {
    var escapeByte = (byte)(KeyTags.Escape ^ mask);
    var terminatorByte = (byte)(KeyTags.Terminator ^ mask);
    escapes = 0;
    var i = position + 1;
    while (i < end - 1)
    {
      if (array[i] == mask)
      {
        var next = array[i + 1];
        if (next == terminatorByte)
        {
          position = i + 2;
          return;
        }
        if (next != escapeByte)
          break;
        ++escapes;
        ++i;
      }
      ++i;
    }
    throw new FormatException("A malformed bytes element.");
  }

  /// <summary>Skips one element.</summary>
  public void Skip()
  {
    var mask = Mask();
    var tag = (byte)(array[position] ^ mask);
    switch (tag)
    {
      case KeyTags.Null:
      case KeyTags.IntegerZero:
      case KeyTags.DecimalZero:
      case KeyTags.False:
      case KeyTags.True:
        ++position;
        return;
      case KeyTags.Bytes:
      case KeyTags.String:
        SkipBytes(mask, out _);
        return;
      case KeyTags.Floating:
      case KeyTags.DateTime:
      case KeyTags.DateTimeOffset:
      case KeyTags.TimeOnly:
      case KeyTags.TimeSpan:
        position += 9;
        return;
      case KeyTags.DateOnly:
        position += 5;
        return;
      case KeyTags.Guid:
        position += 17;
        return;
      case KeyTags.NegativeDecimal:
      case KeyTags.PositiveDecimal:
        // Skip the exponent and find the terminator of the digit string.
        // Negatives complement the payload again, including its terminator.
        position += 2;
        var terminator = tag == KeyTags.NegativeDecimal ? (byte)~mask : mask;
        var digits = array.AsSpan(position, end - position).IndexOf(terminator);
        if (digits < 0)
          throw new FormatException("A malformed decimal element.");
        position += digits + 1;
        return;
    }
    if (tag > KeyTags.WideNegativeInteger && tag < KeyTags.WidePositiveInteger)
    {
      position += 1 + Math.Abs(tag - KeyTags.IntegerZero);
      return;
    }
    if (tag == KeyTags.WideNegativeInteger || tag == KeyTags.WidePositiveInteger)
    {
      var len = (byte)(array[position + 1] ^ mask);
      if (tag == KeyTags.WideNegativeInteger)
        len = (byte)~len;
      position += 2 + len;
      return;
    }
    throw new FormatException($"Unknown key element tag 0x{tag:X2}.");
  }

  /// <summary>
  /// Reads the next element as a value of the given column type.
  /// </summary>
  public SqlValue Read(SqlType type)
  {
    if (PeekIsNull())
    {
      ++position;
      return SqlValue.NullOf(type);
    }
    switch (type)
    {
      case SqlType.Integer:
        return SqlValue.Integer(ReadInt64());
      case SqlType.Real:
        return SqlValue.Real(ReadDouble());
      case SqlType.Text:
        return SqlValue.Text(ReadBytes());
      case SqlType.Blob:
        return SqlValue.Blob(ReadBytes());
      case SqlType.Boolean:
        return SqlValue.Boolean(ReadBoolean());
      case SqlType.Decimal:
        return SqlValue.Decimal(ReadDecimal());
      case SqlType.Date:
        return SqlValue.DateFromDayNumber(ReadDate());
      case SqlType.Time:
        return SqlValue.FromTicks(SqlType.Time, ReadTicks());
      case SqlType.Timestamp:
        return SqlValue.FromTicks(SqlType.Timestamp, ReadTicks());
      case SqlType.Uuid:
        return SqlValue.Uuid(ReadGuid());
      default:
        throw new InvalidOperationException($"Cannot decode a key element of type {type}.");
    }
  }
}
