using System.Data.Common;

namespace ZoneTree.Sql;

/// <summary>
/// Error codes, shaped like SQLite's result codes.
/// </summary>
public enum ZoneTreeSqlErrorCode
{
  Error = 1,
  Internal = 2,
  /// <summary>A conflicting transaction committed first. Retry the transaction.</summary>
  Busy = 5,
  /// <summary>A lock could not be taken in time.</summary>
  Locked = 6,
  /// <summary>
  /// A statement needed more memory than its limit allows (<see cref="ZoneTreeSqlSession.QueryMemoryLimit"/>)
  /// for rows that cannot spill to disk.
  /// </summary>
  NoMem = 7,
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
public enum ZoneTreeSqlConstraint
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
public class ZoneTreeSqlException : DbException
{
  public ZoneTreeSqlErrorCode Code { get; }

  public ZoneTreeSqlConstraint Constraint { get; }

  public override int ErrorCode => (int)Code;

  public override bool IsTransient => Code is ZoneTreeSqlErrorCode.Busy or ZoneTreeSqlErrorCode.Schema or ZoneTreeSqlErrorCode.Locked;

  public ZoneTreeSqlException(ZoneTreeSqlErrorCode code, string message)
      : base(message)
  {
    Code = code;
  }

  public ZoneTreeSqlException(ZoneTreeSqlErrorCode code, string message, Exception inner)
      : base(message, inner)
  {
    Code = code;
  }

  public ZoneTreeSqlException(ZoneTreeSqlConstraint constraint, string message)
      : base(message)
  {
    Code = ZoneTreeSqlErrorCode.Constraint;
    Constraint = constraint;
  }

  internal static ZoneTreeSqlException Error(string message) => new(ZoneTreeSqlErrorCode.Error, message);

  internal static ZoneTreeSqlException ReadOnlyDatabase() => new(ZoneTreeSqlErrorCode.ReadOnly, "attempt to write a readonly database");

  internal static ZoneTreeSqlException Interrupted() => new(ZoneTreeSqlErrorCode.Interrupt, "interrupted");

  internal static ZoneTreeSqlException TimedOut(TimeSpan limit) =>
      new(ZoneTreeSqlErrorCode.Interrupt, $"timed out: the statement's work ran past its timeout of {limit.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} s");

  internal static ZoneTreeSqlException Conflict() =>
      new(ZoneTreeSqlErrorCode.Busy, "The transaction conflicts with a transaction that committed after it began. Retry it.");
}
