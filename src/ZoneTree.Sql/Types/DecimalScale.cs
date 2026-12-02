using ZoneTree.Sql.Catalog;

namespace ZoneTree.Sql.Types;

/// <summary>
/// DECIMAL(p, s) as in PostgreSQL: a stored value is rounded half away from zero to s
/// places, fails with a numeric field overflow when it keeps p - s or more integer digits,
/// and reads back with exactly s places, so DECIMAL(10, 2) holds 2.50, not 2.5.
/// DECIMAL(p) is DECIMAL(p, 0); DECIMAL alone is unconstrained.
/// </summary>
internal static class DecimalScale
{
  /// <summary>Zero with each scale: adding it gives a value at least that scale.</summary>
  static readonly decimal[] Zeros = CreateZeros();

  /// <summary>10^0 to 10^28.</summary>
  static readonly decimal[] Powers = CreatePowers();

  static decimal[] CreateZeros()
  {
    var zeros = new decimal[29];
    for (var s = 0; s < zeros.Length; ++s)
      zeros[s] = new decimal(0, 0, 0, false, (byte)s);
    return zeros;
  }

  static decimal[] CreatePowers()
  {
    var powers = new decimal[29];
    powers[0] = 1m;
    for (var i = 1; i < powers.Length; ++i)
      powers[i] = powers[i - 1] * 10m;
    return powers;
  }

  /// <summary>The scale a column's values carry, or -1 when it declares none.</summary>
  public static int Of(ColumnDef column) =>
      column.Type != SqlType.Decimal || column.DecimalPrecision < 0 ? -1 : Math.Clamp(column.DecimalScale, 0, 28);

  /// <summary>
  /// A stored value with exactly its column's scale. Keys drop trailing zeros, so values
  /// decoded from a key need it; stored rows already hold the scale.
  /// </summary>
  public static SqlValue Restore(in SqlValue value, int scale) =>
      scale < 0 || value.IsNull || value.Type != SqlType.Decimal ? value : SqlValue.Decimal(value.DecimalValue + Zeros[scale]);

  /// <summary>Rounds a value assigned to a DECIMAL(p, s) column to its scale and checks its precision.</summary>
  public static SqlValue Assign(in SqlValue value, ColumnDef column)
  {
    var scale = Of(column);
    if (scale < 0 || value.IsNull || value.Type != SqlType.Decimal)
      return value;
    var rounded = decimal.Round(value.DecimalValue, scale, MidpointRounding.AwayFromZero) + Zeros[scale];
    var integerDigits = Math.Max(column.DecimalPrecision - scale, 0);
    if (integerDigits < Powers.Length && Math.Abs(rounded) >= Powers[integerDigits])
      throw new ZoneTreeSqlException(ZoneTreeSqlConstraint.DataType,
          $"numeric field overflow: {column.Name} is DECIMAL({column.DecimalPrecision}, {scale}), which holds an absolute value below 10^{integerDigits}");
    return SqlValue.Decimal(rounded);
  }
}
