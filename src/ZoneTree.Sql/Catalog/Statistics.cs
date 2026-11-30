using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Catalog;

/// <summary>What ANALYZE measured of a column: its distinct values and its NULLs.</summary>
internal sealed class ColumnStatistics
{
  public long Distinct;

  public long Nulls;
}

/// <summary>
/// What ANALYZE measured of a table, for the planner's estimates. Columns are keyed by
/// column id, which survives ALTER TABLE.
/// </summary>
internal sealed class TableStatistics
{
  public long Rows;

  public Dictionary<int, ColumnStatistics> Columns = [];

  public byte[] Serialize()
  {
    var bytes = new byte[12 + Columns.Count * 20];
    BinaryPrimitives.WriteInt64LittleEndian(bytes, Rows);
    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), Columns.Count);
    var at = 12;
    foreach (var (id, c) in Columns)
    {
      BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at), id);
      BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(at + 4), c.Distinct);
      BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(at + 12), c.Nulls);
      at += 20;
    }
    return bytes;
  }

  public static TableStatistics Deserialize(byte[] bytes)
  {
    if (bytes.Length < 12)
      return null;
    var s = new TableStatistics { Rows = BinaryPrimitives.ReadInt64LittleEndian(bytes) };
    var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8));
    if (bytes.Length < 12 + count * 20)
      return null;
    for (var i = 0; i < count; ++i)
    {
      var at = 12 + i * 20;
      s.Columns[BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at))] = new ColumnStatistics
      {
        Distinct = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(at + 4)),
        Nulls = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(at + 12)),
      };
    }
    return s;
  }
}

/// <summary>
/// A HyperLogLog sketch of distinct values: 4096 registers, about 1.6% error, with
/// linear counting for small sets. Sketches of disjoint parts merge by register maximum.
/// </summary>
internal sealed class HyperLogLog
{
  const int Precision = 12;

  const int Registers = 1 << Precision;

  readonly byte[] registers = new byte[Registers];

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public void Add(ulong hash)
  {
    var index = (int)(hash >> (64 - Precision));
    var rank = (byte)(BitOperations.LeadingZeroCount((hash << Precision) | (1UL << (Precision - 1))) + 1);
    if (rank > registers[index])
      registers[index] = rank;
  }

  public void Merge(HyperLogLog other)
  {
    for (var i = 0; i < Registers; ++i)
    {
      if (other.registers[i] > registers[i])
        registers[i] = other.registers[i];
    }
  }

  public long Estimate()
  {
    double sum = 0;
    var zeros = 0;
    foreach (var r in registers)
    {
      sum += Math.ScaleB(1, -r);
      if (r == 0)
        ++zeros;
    }
    const double alpha = 0.7213 / (1 + 1.079 / Registers);
    var estimate = alpha * Registers * Registers / sum;
    if (estimate <= 2.5 * Registers && zeros > 0)
      estimate = Registers * Math.Log((double)Registers / zeros);
    return (long)Math.Round(estimate);
  }

  /// <summary>A 64-bit hash of a value: equal values hash equally within a process.</summary>
  public static ulong Hash(in SqlValue v)
  {
    switch (v.Type.Physical())
    {
      case PhysicalType.Int64:
        return Mix((ulong)v.Int64);
      case PhysicalType.Double:
        // 0.0 and -0.0 are one value.
        return Mix((ulong)BitConverter.DoubleToInt64Bits(v.Double == 0 ? 0 : v.Double) ^ 0x5EED);
      case PhysicalType.Decimal:
        return Mix((ulong)v.DecimalValue.GetHashCode() ^ 0xDEC1);
      case PhysicalType.Guid:
        {
          var g = v.Guid;
          Span<byte> b = stackalloc byte[16];
          g.TryWriteBytes(b);
          return Mix(BinaryPrimitives.ReadUInt64LittleEndian(b) ^ Mix(BinaryPrimitives.ReadUInt64LittleEndian(b[8..])));
        }
      default:
        return Bytes(v.Span);
    }
  }

  static ulong Bytes(ReadOnlySpan<byte> bytes)
  {
    var h = 0x9E3779B97F4A7C15UL ^ (ulong)bytes.Length;
    while (bytes.Length >= 8)
    {
      h = Mix(h ^ BinaryPrimitives.ReadUInt64LittleEndian(bytes));
      bytes = bytes[8..];
    }
    ulong tail = 0;
    for (var i = 0; i < bytes.Length; ++i)
      tail |= (ulong)bytes[i] << (8 * i);
    return Mix(h ^ tail ^ 0xA5);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  static ulong Mix(ulong z)
  {
    z += 0x9E3779B97F4A7C15UL;
    z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
    z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
    return z ^ (z >> 31);
  }
}
