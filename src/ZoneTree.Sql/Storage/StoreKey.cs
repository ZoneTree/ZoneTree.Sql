using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using ZoneTree.Comparers;
using ZoneTree.Hashers;
using ZoneTree.Serializers;

namespace ZoneTree.Sql.Storage;

/// <summary>
/// A storage key: encoded key bytes whose first 15 bytes are held inline.
/// </summary>
/// <remarks>
/// ZoneTree's B+tree leaves store keys in arrays, so an inline key is compared without
/// dereferencing a heap object. On this machine that made random MVCC point reads 26%
/// faster than byte[] keys, and plain-tree reads 45% faster (docs/perf.md). Keys of at
/// most 15 bytes, such as (storage id, rowid), allocate nothing.
/// <para>
/// P0 and P1 hold the first 15 bytes big-endian, so comparing them as unsigned numbers
/// compares the bytes. The low byte of P1 holds the length when it is at most 15, and
/// 0xFF otherwise; then Long holds the whole key. A shorter key that is a prefix of
/// another sorts first, as in lexicographic order.
/// </para>
/// </remarks>
internal readonly struct StoreKey
{
  public const int InlineCapacity = 15;

  public readonly ulong P0;

  public readonly ulong P1;

  public readonly byte[] Long;

  StoreKey(ulong p0, ulong p1, byte[] longKey)
  {
    P0 = p0;
    P1 = p1;
    Long = longKey;
  }

  /// <summary>
  /// Appends an ascending nonnegative integer when its tag and bytes fit alongside
  /// this prefix in P0. The regular key builder handles signed and wider keys.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool TryAppendInteger(long value, out StoreKey key)
  {
    var width = KeyBuilder.Width((ulong)value);
    var length = Length + 1 + width;
    // A negative value has width eight, so even its tag would not fit.
    if (length > sizeof(ulong))
    {
      key = default;
      return false;
    }
    var encoded = ((ulong)(KeyTags.IntegerZero + width) << (width * 8)) | (ulong)value;
    key = new StoreKey(P0 | (encoded << ((sizeof(ulong) - length) * 8)), (uint)length, null);
    return true;
  }

  public static StoreKey From(ReadOnlySpan<byte> key)
  {
    if (key.Length <= InlineCapacity)
    {
      Span<byte> buffer = stackalloc byte[16];
      buffer.Clear();
      key.CopyTo(buffer);
      var p0 = BinaryPrimitives.ReadUInt64BigEndian(buffer);
      var p1 = BinaryPrimitives.ReadUInt64BigEndian(buffer[8..]) | (uint)key.Length;
      return new StoreKey(p0, p1, null);
    }
    return FromLong(key.ToArray());
  }

  /// <summary>
  /// Makes a key that owns the given array, which must not change afterwards.
  /// </summary>
  public static StoreKey FromArray(byte[] key)
  {
    if (key.Length <= InlineCapacity)
      return From(key);
    return FromLong(key);
  }

  static StoreKey FromLong(byte[] key)
  {
    var p0 = BinaryPrimitives.ReadUInt64BigEndian(key);
    var p1 = (BinaryPrimitives.ReadUInt64BigEndian(key.AsSpan(8)) & ~0xFFUL) | 0xFF;
    return new StoreKey(p0, p1, key);
  }

  public int Length
  {
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    get => Long?.Length ?? (int)(P1 & 0xFF);
  }

  public bool IsDefault => P0 == 0 && P1 == 0 && Long == null;

  /// <summary>
  /// Writes the key bytes into the destination and returns their count.
  /// </summary>
  public int CopyTo(Span<byte> destination)
  {
    if (Long != null)
    {
      Long.CopyTo(destination);
      return Long.Length;
    }
    var length = (int)(P1 & 0xFF);
    Span<byte> buffer = stackalloc byte[16];
    BinaryPrimitives.WriteUInt64BigEndian(buffer, P0);
    BinaryPrimitives.WriteUInt64BigEndian(buffer[8..], P1);
    buffer[..length].CopyTo(destination);
    return length;
  }

  /// <summary>
  /// The key bytes as an array: the held array for a long key, a new one for a short key.
  /// </summary>
  public byte[] ToArray()
  {
    if (Long != null)
      return Long;
    var result = new byte[Length];
    CopyTo(result);
    return result;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static int Compare(in StoreKey x, in StoreKey y)
  {
    if (x.P0 != y.P0)
      return x.P0 < y.P0 ? -1 : 1;
    if (x.P1 != y.P1)
      return x.P1 < y.P1 ? -1 : 1;
    // Equal inline parts: both are short and equal, or both are long.
    var a = x.Long;
    if (a == null)
      return 0;
    return a.AsSpan(InlineCapacity).SequenceCompareTo(y.Long.AsSpan(InlineCapacity));
  }

  public override string ToString() => Composite.CompositeKey.Format(ToArray());
}

internal sealed class StoreKeyComparer : IRefComparer<StoreKey>
{
  public static readonly StoreKeyComparer Instance = new();

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public int Compare(in StoreKey x, in StoreKey y) => StoreKey.Compare(in x, in y);
}

/// <summary>
/// A store key's first 15 bytes and length byte as its prefix: the order of (P0, P1) is the
/// order of the keys up to their 16th byte, so disk segments search prefixes before keys.
/// </summary>
internal sealed class StoreKeyPrefixProvider : IKeyPrefixProvider<StoreKey>
{
  public static readonly StoreKeyPrefixProvider Instance = new();

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public KeyPrefix GetPrefix(in StoreKey key) => new(key.P0, key.P1);
}

internal sealed class StoreKeyHasher : IKeyHasher<StoreKey>
{
  public int GetHashCode(in StoreKey key) => Hash(in key);

  public static int Hash(in StoreKey key)
  {
    if (key.Long == null)
      return HashCode.Combine(key.P0, key.P1);
    var hash = new HashCode();
    hash.AddBytes(key.Long);
    return hash.ToHashCode();
  }
}

internal sealed class StoreKeySerializer : ISerializer<StoreKey>
{
  public StoreKey Deserialize(Memory<byte> bytes) => StoreKey.From(bytes.Span);

  public Memory<byte> Serialize(in StoreKey entry)
  {
    if (entry.Long != null)
      return entry.Long;
    var buffer = new byte[entry.Length];
    entry.CopyTo(buffer);
    return buffer;
  }

  public int GetMaxByteCount(in StoreKey entry) => entry.Length;

  public int Serialize(in StoreKey entry, Span<byte> destination) => entry.CopyTo(destination);
}
