using System.Runtime.CompilerServices;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql;

/// <summary>
/// A result column over the rows of a statement's current chunk, from its current row on
/// (<see cref="ZoneTreeSqlStatement.GetChunkColumn"/>): the values' type, their NULLs and spans of their
/// physical values, read in place.
/// </summary>
/// <remarks>
/// Row <c>i</c> of the view is the row <see cref="ZoneTreeSqlStatement.Advance"/>(i) moves to, and its value
/// is the one the getters read there:
/// <list type="bullet">
/// <item>The row is NULL when <see cref="HasNulls"/> is set and its byte of <see cref="Nulls"/> is not 0, as
/// <see cref="ZoneTreeSqlStatement.IsNull"/> tells. A NULL row's place in the value spans holds no value.</item>
/// <item>The value is in the span of its type's physical form: <see cref="Int64s"/> for INTEGER, BOOLEAN (0 or 1),
/// DATE (its day number), TIME and TIMESTAMP (ticks), <see cref="Doubles"/> for REAL, <see cref="Decimals"/> for
/// DECIMAL, <see cref="Guids"/> for UUID, and <see cref="Bytes"/> for TEXT (UTF-8, JSON too) and BLOB. The other
/// spans are empty.</item>
/// <item>A TEXT or BLOB value stored out of row (docs/design.md §3.1) may still be a reference, which
/// <see cref="IsOutOfRow"/> tells: its <see cref="BytesRef.Length"/> is the value's length, as
/// <see cref="ZoneTreeSqlStatement.GetLength"/> gives it without reading the value, and its
/// <see cref="BytesRef.Span"/> throws. <see cref="GetBytes"/> reads it as the getters do.</item>
/// <item>A REAL NaN reads through <see cref="ZoneTreeSqlStatement.GetValue"/> as a NULL of type REAL. The engine
/// makes NULL of a NaN it computes (docs/design.md §6), so a NaN is rare: a reader that must give GetValue's
/// values checks for one.</item>
/// <item>A constant column (<see cref="IsConstant"/>) holds one value for every row: each span, <see cref="Nulls"/>
/// too, has one element.</item>
/// </list>
/// <see cref="Type"/> is the type of the values, as <see cref="SqlValue.Type"/> of GetValue gives it: the column's
/// type (<see cref="ZoneTreeSqlStatement.GetColumnType"/>), the same in every chunk, since the binder gives each
/// result column one type (CASE, COALESCE, VALUES and compound queries take their arms' common type,
/// docs/design.md §6). A column of the NULL type holds NULLs only. The view is valid while the chunk is current:
/// until the statement steps past the chunk's last row or is reset.
/// </remarks>
public readonly ref struct ZoneTreeSqlChunkColumn
{
  readonly ZoneTreeSqlStatement statement;

  readonly Vector vector;

  readonly int start;

  readonly int count;

  internal ZoneTreeSqlChunkColumn(ZoneTreeSqlStatement statement, Vector vector, int start, int count)
  {
    this.statement = statement;
    this.vector = vector;
    this.start = start;
    this.count = count;
  }

  /// <summary>The type of the column's values.</summary>
  public SqlType Type => vector.Type;

  /// <summary>The number of rows: the statement's <see cref="ZoneTreeSqlStatement.ChunkRows"/>.</summary>
  public int Count => count;

  /// <summary>True when one value stands for every row: the spans have one element.</summary>
  public bool IsConstant => vector.IsConstant;

  /// <summary>False when no row is NULL; true when <see cref="Nulls"/> tells which are.</summary>
  public bool HasNulls => vector.HasNulls;

  /// <summary>A byte per row, not 0 for a NULL row; empty when <see cref="HasNulls"/> is false.</summary>
  public ReadOnlySpan<byte> Nulls => vector.HasNulls ? Span(vector.Nulls) : default;

  /// <summary>The values of INTEGER, BOOLEAN (0 or 1), DATE (day number), TIME and TIMESTAMP (ticks); empty for other types.</summary>
  public ReadOnlySpan<long> Int64s => vector.Type.Physical() == PhysicalType.Int64 ? Span(vector.I64) : default;

  /// <summary>The values of REAL; empty for other types.</summary>
  public ReadOnlySpan<double> Doubles => vector.Type == SqlType.Real ? Span(vector.F64) : default;

  /// <summary>The values of DECIMAL; empty for other types.</summary>
  public ReadOnlySpan<decimal> Decimals => vector.Type == SqlType.Decimal ? Span(vector.Dec) : default;

  /// <summary>The values of UUID; empty for other types.</summary>
  public ReadOnlySpan<Guid> Guids => vector.Type == SqlType.Uuid ? Span(vector.Guids) : default;

  /// <summary>
  /// The values of TEXT, as UTF-8, and BLOB, each referencing its bytes; empty for other types. A value stored out
  /// of row may be a reference (<see cref="IsOutOfRow"/>), whose bytes <see cref="GetBytes"/> reads.
  /// </summary>
  public ReadOnlySpan<BytesRef> Bytes => vector.Type.Physical() == PhysicalType.Bytes ? Span(vector.Bytes) : default;

  /// <summary>True when a row is NULL, as <see cref="ZoneTreeSqlStatement.IsNull"/> tells.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool IsNull(int row) => vector.IsNull(Index(row));

  /// <summary>
  /// True when a row's TEXT or BLOB value is a reference to a value stored out of row that was not read: its bytes
  /// are not in <see cref="Bytes"/>, only its length.
  /// </summary>
  public bool IsOutOfRow(int row) =>
      vector.Type.Physical() == PhysicalType.Bytes && !vector.IsNull(Index(row)) && Storage.Overflow.IsReference(in vector.Bytes[Index(row)]);

  /// <summary>
  /// The bytes of a row's TEXT or BLOB value, pointing into the stored row as <see cref="ZoneTreeSqlStatement.GetUtf8"/>
  /// does: a value stored out of row is read whole, in the statement's transaction, and kept for later reads of it.
  /// Empty for NULL. Another type throws <see cref="InvalidOperationException"/>.
  /// </summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public ReadOnlySpan<byte> GetBytes(int row)
  {
    if (vector.Type.Physical() != PhysicalType.Bytes)
      throw new InvalidOperationException($"A {vector.Type.DeclaredName()} column has no bytes.");
    var i = Index(row);
    if (vector.IsNull(i))
      return default;
    ref readonly var bytes = ref vector.Bytes[i];
    return Storage.Overflow.IsReference(in bytes) ? statement.Read(vector, i) : bytes.Span;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  int Index(int row)
  {
    if ((uint)row >= (uint)count)
      throw new ArgumentOutOfRangeException(nameof(row));
    return vector.IsConstant ? 0 : start + row;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  ReadOnlySpan<T> Span<T>(T[] values) => vector.IsConstant ? new(values, 0, 1) : new(values, start, count);
}
