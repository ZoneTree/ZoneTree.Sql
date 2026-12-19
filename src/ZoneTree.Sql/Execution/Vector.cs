using System.Runtime.CompilerServices;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// A column of values for the rows of one chunk.
/// </summary>
/// <remarks>
/// One typed array holds the values, by physical type. Nulls is one byte per row, 1 for
/// NULL, valid when HasNulls is set. A constant vector holds one value at index 0 that
/// stands for every row. Text and blobs are references into stored row arrays, which
/// never change, so no text is copied inside the engine.
/// </remarks>
internal sealed class Vector
{
  public SqlType Type;

  public long[] I64;

  public double[] F64;

  public decimal[] Dec;

  public Guid[] Guids;

  public BytesRef[] Bytes;

  public byte[] Nulls;

  public bool HasNulls;

  public bool IsConstant;

  public int Capacity { get; private set; }

  public Vector(SqlType type, int capacity)
  {
    Type = type;
    Capacity = capacity;
    Allocate(capacity);
  }

  void Allocate(int capacity)
  {
    switch (Type.Physical())
    {
      case PhysicalType.Int64:
        I64 = new long[capacity];
        break;
      case PhysicalType.Double:
        F64 = new double[capacity];
        break;
      case PhysicalType.Decimal:
        Dec = new decimal[capacity];
        break;
      case PhysicalType.Guid:
        Guids = new Guid[capacity];
        break;
      case PhysicalType.Bytes:
        Bytes = new BytesRef[capacity];
        break;
    }
    Nulls = new byte[capacity];
  }

  public void EnsureCapacity(int capacity)
  {
    if (capacity > Capacity)
      Resize(Math.Max(capacity, Capacity * 2));
  }

  /// <summary>Holds exactly size rows, keeping the rows that fit.</summary>
  public void Resize(int size)
  {
    switch (Type.Physical())
    {
      case PhysicalType.Int64:
        Array.Resize(ref I64, size);
        break;
      case PhysicalType.Double:
        Array.Resize(ref F64, size);
        break;
      case PhysicalType.Decimal:
        Array.Resize(ref Dec, size);
        break;
      case PhysicalType.Guid:
        Array.Resize(ref Guids, size);
        break;
      case PhysicalType.Bytes:
        Array.Resize(ref Bytes, size);
        break;
    }
    Array.Resize(ref Nulls, size);
    Capacity = size;
  }

  /// <summary>Resets the null state for a new batch of count rows.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public void ResetNulls(int count)
  {
    if (HasNulls)
    {
      Array.Clear(Nulls);
      HasNulls = false;
    }
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool IsNull(int row) => HasNulls && Nulls[IsConstant ? 0 : row] != 0;

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public void SetNull(int row)
  {
    Nulls[row] = 1;
    HasNulls = true;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public void SetNotNull(int row)
  {
    if (HasNulls)
      Nulls[row] = 0;
  }

  /// <summary>Reads one row as a value.</summary>
  public SqlValue Get(int row)
  {
    var i = IsConstant ? 0 : row;
    if (HasNulls && Nulls[i] != 0)
      return SqlValue.NullOf(Type);
    // Exactly one array is allocated. Direct returns avoid a temporary
    // SqlValue and a second copy of the result in Native AOT.
    if (I64 != null)
      return SqlValue.FromInt64(Type, I64[i]);
    if (Bytes != null)
    {
      if (Type == SqlType.Text)
        return SqlValue.Text(Bytes[i]);
      return SqlValue.Blob(Bytes[i]);
    }
    if (F64 != null)
      return SqlValue.Real(F64[i]);
    if (Dec != null)
      return SqlValue.Decimal(Dec[i]);
    return SqlValue.Uuid(Guids[i]);
  }

  /// <summary>Writes one row from a value of this vector's type, or a NULL.</summary>
  public void Set(int row, in SqlValue value)
  {
    if (value.IsNull)
    {
      SetNull(row);
      return;
    }
    if (HasNulls)
      Nulls[row] = 0;
    switch (Type.Physical())
    {
      case PhysicalType.Int64:
        I64[row] = value.Int64;
        break;
      case PhysicalType.Double:
        F64[row] = value.Double;
        break;
      case PhysicalType.Decimal:
        Dec[row] = value.DecimalValue;
        break;
      case PhysicalType.Guid:
        Guids[row] = value.Guid;
        break;
      default:
        Bytes[row] = value.Bytes;
        break;
    }
  }

  /// <summary>
  /// Copies rows [start, start + count) of another vector of the same physical type to rows
  /// [0, count), as <see cref="CopyRow"/> copies each.
  /// </summary>
  public void CopyRange(Vector source, int start, int count)
  {
    if (source.IsConstant)
    {
      for (var r = 0; r < count; ++r)
        CopyRow(source, 0, r);
      return;
    }
    switch (Type.Physical())
    {
      case PhysicalType.Int64:
        Array.Copy(source.I64, start, I64, 0, count);
        break;
      case PhysicalType.Double:
        Array.Copy(source.F64, start, F64, 0, count);
        break;
      case PhysicalType.Decimal:
        Array.Copy(source.Dec, start, Dec, 0, count);
        break;
      case PhysicalType.Guid:
        Array.Copy(source.Guids, start, Guids, 0, count);
        break;
      default:
        Array.Copy(source.Bytes, start, Bytes, 0, count);
        break;
    }
    if (source.HasNulls)
    {
      Array.Copy(source.Nulls, start, Nulls, 0, count);
      HasNulls = true;
    }
    else if (HasNulls)
      Array.Clear(Nulls, 0, count);
  }

  /// <summary>Copies one row of another vector of the same physical type.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public void CopyRow(Vector source, int sourceRow, int row)
  {
    var i = source.IsConstant ? 0 : sourceRow;
    if (source.HasNulls && source.Nulls[i] != 0)
    {
      SetNull(row);
      return;
    }
    if (HasNulls)
      Nulls[row] = 0;
    switch (Type.Physical())
    {
      case PhysicalType.Int64:
        I64[row] = source.I64[i];
        break;
      case PhysicalType.Double:
        F64[row] = source.F64[i];
        break;
      case PhysicalType.Decimal:
        Dec[row] = source.Dec[i];
        break;
      case PhysicalType.Guid:
        Guids[row] = source.Guids[i];
        break;
      default:
        Bytes[row] = source.Bytes[i];
        break;
    }
  }

  /// <summary>Makes this a constant vector of one value.</summary>
  public void SetConstant(in SqlValue value)
  {
    IsConstant = true;
    HasNulls = false;
    Nulls[0] = 0;
    Set(0, in value);
  }

  /// <summary>
  /// Turns a constant vector into an ordinary one with count rows.
  /// </summary>
  public void Flatten(int count)
  {
    if (!IsConstant)
      return;
    EnsureCapacity(count);
    var isNull = HasNulls && Nulls[0] != 0;
    IsConstant = false;
    if (isNull)
    {
      Array.Fill(Nulls, (byte)1, 0, count);
      HasNulls = true;
      return;
    }
    switch (Type.Physical())
    {
      case PhysicalType.Int64:
        Array.Fill(I64, I64[0], 0, count);
        break;
      case PhysicalType.Double:
        Array.Fill(F64, F64[0], 0, count);
        break;
      case PhysicalType.Decimal:
        Array.Fill(Dec, Dec[0], 0, count);
        break;
      case PhysicalType.Guid:
        Array.Fill(Guids, Guids[0], 0, count);
        break;
      default:
        Array.Fill(Bytes, Bytes[0], 0, count);
        break;
    }
  }

  /// <summary>Copies the rows of a vector selected by a selection, compacting them.</summary>
  public void Gather(Vector source, ReadOnlySpan<int> selection)
  {
    var n = selection.Length;
    EnsureCapacity(n);
    IsConstant = false;
    if (source.IsConstant)
    {
      var v = source.Get(0);
      for (var i = 0; i < n; ++i)
        Set(i, in v);
      return;
    }
    switch (Type.Physical())
    {
      case PhysicalType.Int64:
        {
          var s = source.I64;
          var d = I64;
          for (var i = 0; i < n; ++i)
            d[i] = s[selection[i]];
          break;
        }
      case PhysicalType.Double:
        {
          var s = source.F64;
          var d = F64;
          for (var i = 0; i < n; ++i)
            d[i] = s[selection[i]];
          break;
        }
      case PhysicalType.Decimal:
        for (var i = 0; i < n; ++i)
          Dec[i] = source.Dec[selection[i]];
        break;
      case PhysicalType.Guid:
        for (var i = 0; i < n; ++i)
          Guids[i] = source.Guids[selection[i]];
        break;
      default:
        {
          var s = source.Bytes;
          var d = Bytes;
          for (var i = 0; i < n; ++i)
            d[i] = s[selection[i]];
          break;
        }
    }
    if (source.HasNulls)
    {
      var sn = source.Nulls;
      var any = false;
      for (var i = 0; i < n; ++i)
      {
        var b = sn[selection[i]];
        Nulls[i] = b;
        any |= b != 0;
      }
      HasNulls = any;
    }
    else if (HasNulls)
    {
      Array.Clear(Nulls, 0, n);
      HasNulls = false;
    }
  }
}

/// <summary>
/// A batch of rows: one vector per column.
/// </summary>
internal sealed class DataChunk
{
  public const int DefaultCapacity = 2048;

  /// <summary>
  /// One row of no columns: what an expression that reads no column evaluates over, such as a VALUES
  /// row, a column default or a scan's bound. A chunk of no rows would compute nothing for the
  /// expressions that run per row, such as datetime('now') or random(). Shared: never change it.
  /// </summary>
  public static readonly DataChunk OneRow = new(Array.Empty<Vector>(), 1);

  public Vector[] Columns;

  public int Count;

  /// <summary>The stored key of each row, set by scans that feed UPDATE and DELETE.</summary>
  public Storage.StoreKey[] RowKeys;

  /// <summary>The stored value of each row, alongside RowKeys.</summary>
  public byte[][] RowValues;

  public DataChunk(SqlType[] types, int capacity = DefaultCapacity)
  {
    Columns = new Vector[types.Length];
    for (var i = 0; i < types.Length; ++i)
      Columns[i] = new Vector(types[i], capacity);
  }

  public DataChunk(Vector[] columns, int count)
  {
    Columns = columns;
    Count = count;
  }

  public int ColumnCount => Columns.Length;

  // Only allocated for a generated expression with conditional dependencies.
  // A gathered subset has its own cache because its row numbers are different.
  internal (Vector Values, bool Ready)[] Deferred;

  internal void ResetDeferred()
  {
    if (Deferred != null)
      for (var i = 0; i < Deferred.Length; ++i)
        Deferred[i].Ready = false;
  }

  public void Gather(DataChunk input, ReadOnlySpan<int> rows)
  {
    ResetDeferred();
    Count = rows.Length;
    for (var c = 0; c < input.ColumnCount; ++c)
      if (input.Columns[c] is { } source)
        (Columns[c] ??= new Vector(source.Type, rows.Length)).Gather(source, rows);
  }

  public SqlValue Get(int column, int row) => Columns[column].Get(row);
}
