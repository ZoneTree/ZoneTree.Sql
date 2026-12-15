namespace ZoneTree.Sql.Mapper;

/// <summary>Maps a domain type to one native SQL-compatible value in both directions.</summary>
/// <typeparam name="TSelf">The domain type implementing the converter.</typeparam>
/// <typeparam name="TStorage">A non-nullable scalar supported by Mapper.</typeparam>
public interface ISqlConverter<TSelf, TStorage>
    where TSelf : ISqlConverter<TSelf, TStorage>
    where TStorage : notnull
{
  /// <summary>Constructs a domain value from a non-NULL column.</summary>
  static abstract TSelf FromSql(TStorage value);

  /// <summary>Returns the non-null value to bind. Mapper handles nulls separately.</summary>
  static abstract TStorage ToSql(TSelf value);
}
