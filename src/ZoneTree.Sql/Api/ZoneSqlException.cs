using System.Data.Common;

namespace ZoneTree.Sql;

/// <summary>
/// Error codes, shaped like SQLite's result codes.
/// </summary>
public enum ZoneSqlErrorCode
{
  Error = 1,
  Internal = 2,
  /// <summary>A conflicting transaction committed first. Retry the transaction.</summary>
  Busy = 5,
  /// <summary>A lock could not be taken in time.</summary>
  Locked = 6,
  ReadOnly = 8,
  Interrupt = 9,
  IoErr = 10,
  Corrupt = 11,
  Full = 13,
  CantOpen = 14,
  /// <summary>The schema changed after the transaction began. Retry the transaction.</summary>
  Schema = 17,
  TooBig = 18,
  Constraint = 19,
  Mismatch = 20,
  Misuse = 21,
  Range = 25,
}

/// <summary>
/// The kind of a constraint violation.
/// </summary>
public enum ZoneSqlConstraint
{
  None,
  PrimaryKey,
  Unique,
  NotNull,
  Check,
  ForeignKey,
  DataType,
}

/// <summary>
/// An error raised by ZoneTree.Sql.
/// </summary>
public class ZoneSqlException : DbException
{
  public ZoneSqlErrorCode Code { get; }

  public ZoneSqlConstraint Constraint { get; }

  public override int ErrorCode => (int)Code;

  public override bool IsTransient => Code is ZoneSqlErrorCode.Busy or ZoneSqlErrorCode.Schema or ZoneSqlErrorCode.Locked;

  public ZoneSqlException(ZoneSqlErrorCode code, string message)
      : base(message)
  {
    Code = code;
  }

  public ZoneSqlException(ZoneSqlErrorCode code, string message, Exception inner)
      : base(message, inner)
  {
    Code = code;
  }

  public ZoneSqlException(ZoneSqlConstraint constraint, string message)
      : base(message)
  {
    Code = ZoneSqlErrorCode.Constraint;
    Constraint = constraint;
  }

  internal static ZoneSqlException Error(string message) => new(ZoneSqlErrorCode.Error, message);

  internal static ZoneSqlException ReadOnlyDatabase() => new(ZoneSqlErrorCode.ReadOnly, "attempt to write a readonly database");

  internal static ZoneSqlException Interrupted() => new(ZoneSqlErrorCode.Interrupt, "interrupted");

  internal static ZoneSqlException TimedOut(TimeSpan limit) =>
      new(ZoneSqlErrorCode.Interrupt, $"timed out: the statement's work ran past its timeout of {limit.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} s");

  internal static ZoneSqlException Conflict() =>
      new(ZoneSqlErrorCode.Busy, "The transaction conflicts with a transaction that committed after it began. Retry it.");
}
