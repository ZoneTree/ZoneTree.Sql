using System.Data.Common;

namespace ZoneTree.Sql;

/// <summary>
/// Error codes, shaped like SQLite's result codes.
/// </summary>
public enum ZoneTreeSqlErrorCode
{
  /// <summary>
  /// An SQL error with no more specific code: a syntax error, an unknown table, column or
  /// function, or a statement that cannot run in the current state.
  /// </summary>
  Error = 1,
  /// <summary>An internal error, as SQLite's SQLITE_INTERNAL. This version does not raise it.</summary>
  Internal = 2,
  /// <summary>
  /// Access denied, as SQLite's SQLITE_PERM: a server refused the user's credentials, or the user has no
  /// access to the database. Raised by ZoneTree.Sql.Client.
  /// </summary>
  Perm = 3,
  /// <summary>
  /// A conflicting transaction committed first, or in serialized-writer mode the writer lock stayed
  /// taken past the busy timeout: retry the transaction. Or the database did not open because another
  /// process has it open: open it again once that process has closed it.
  /// </summary>
  Busy = 5,
  /// <summary>A lock could not be taken in time.</summary>
  Locked = 6,
  /// <summary>
  /// A statement needed more memory than its limit allows (<see cref="ZoneTreeSqlSession.QueryMemoryLimit"/>)
  /// for rows that cannot spill to disk.
  /// </summary>
  NoMem = 7,
  /// <summary>
  /// A write was refused: the database was opened read-only, the session is read-only
  /// (<see cref="ZoneTreeSqlSession.ReadOnly"/>), or the transaction began READ ONLY.
  /// </summary>
  ReadOnly = 8,
  /// <summary>
  /// The statement was stopped: by <see cref="ZoneTreeSqlSession.Interrupt"/>, by a command's
  /// cancellation, or by its timeout (<see cref="ZoneTreeSqlStatement.Timeout"/>).
  /// </summary>
  Interrupt = 9,
  /// <summary>A disk read or write failed, such as one of a statement spilling to disk.</summary>
  IoErr = 10,
  /// <summary>
  /// The stored data is malformed: an unknown catalog or row format, or a missing or misfit
  /// chunk of an out-of-row value.
  /// </summary>
  Corrupt = 11,
  /// <summary>The disk is full, such as when a statement spills to disk.</summary>
  Full = 13,
  /// <summary>
  /// The database could not be opened: it is missing in a mode that does not create it, or the
  /// path is a directory where a file is expected. One that another process has open fails with
  /// <see cref="Busy"/> instead.
  /// </summary>
  CantOpen = 14,
  /// <summary>
  /// The client and the server do not understand each other, as SQLite's SQLITE_PROTOCOL number: an
  /// unsupported protocol version, or a malformed message. Raised by ZoneTree.Sql.Client.
  /// </summary>
  Protocol = 15,
  /// <summary>The schema changed after the transaction began. Retry the transaction.</summary>
  Schema = 17,
  /// <summary>A TEXT or BLOB value is longer than the largest a value may be, 1,000,000,000 bytes.</summary>
  TooBig = 18,
  /// <summary>
  /// A constraint was violated, or a trigger's RAISE stopped the statement.
  /// <see cref="ZoneTreeSqlException.Constraint"/> tells which kind of constraint.
  /// </summary>
  Constraint = 19,
  /// <summary>A CAST between types that have no conversion.</summary>
  Mismatch = 20,
  /// <summary>The API was used out of order, such as reading a column with no current row.</summary>
  Misuse = 21,
  /// <summary>
  /// A statement or operation was not authorized, as SQLite's SQLITE_AUTH: the user's role or the
  /// session's restrictions (<see cref="ZoneTreeSqlSession.Restrictions"/>) do not allow it. Raised by
  /// ZoneTree.Sql.Server, and by a session under the restrictions its host set.
  /// </summary>
  Auth = 23,
  /// <summary>
  /// A value out of range: a parameter index or name the statement does not have, or an
  /// integer or decimal overflow in arithmetic.
  /// </summary>
  Range = 25,
  /// <summary>
  /// The connection to a server could not be made or was lost. A statement in flight when it was lost
  /// may or may not have taken effect. Raised by ZoneTree.Sql.Client. Not a SQLite code, and none can
  /// be it: SQLite's primary result codes are 0 to 28, 100 (SQLITE_ROW) and 101 (SQLITE_DONE), and its
  /// extended codes keep a primary code in their low byte, which for 1000 is 232.
  /// </summary>
  Connection = 1000,
}

/// <summary>
/// The kind of a constraint violation.
/// </summary>
public enum ZoneTreeSqlConstraint
{
  /// <summary>Not a constraint violation.</summary>
  None,
  /// <summary>A PRIMARY KEY or rowid that the table already holds.</summary>
  PrimaryKey,
  /// <summary>A UNIQUE constraint or a unique index failed.</summary>
  Unique,
  /// <summary>A NOT NULL column got NULL.</summary>
  NotNull,
  /// <summary>A CHECK constraint failed.</summary>
  Check,
  /// <summary>A FOREIGN KEY constraint failed.</summary>
  ForeignKey,
  /// <summary>
  /// A value cannot be stored as its column's type: it does not convert without loss, it does
  /// not fit a DECIMAL's precision, or a rowid is NULL.
  /// </summary>
  DataType,
}

/// <summary>
/// An error raised by ZoneTree.Sql.
/// </summary>
public class ZoneTreeSqlException : DbException
{
  // Only an applicable constraint or trigger RAISE selects FAIL or ROLLBACK.
  // Foreign keys, conversion errors and runtime faults keep statement undo.
  internal Parsing.ConflictAction Resolution { get; init; }

  internal long CompletedChanges { get; set; }

  /// <summary>What went wrong.</summary>
  public ZoneTreeSqlErrorCode Code { get; }

  /// <summary>
  /// The kind of constraint that failed, for <see cref="ZoneTreeSqlErrorCode.Constraint"/>;
  /// <see cref="ZoneTreeSqlConstraint.None"/> for other errors and for a trigger's RAISE.
  /// </summary>
  public ZoneTreeSqlConstraint Constraint { get; }

  /// <summary>The <see cref="Code"/> as a number, SQLite's result code for the same error.</summary>
  public override int ErrorCode => (int)Code;

  /// <summary>
  /// True for <see cref="ZoneTreeSqlErrorCode.Busy"/>, <see cref="ZoneTreeSqlErrorCode.Locked"/>,
  /// <see cref="ZoneTreeSqlErrorCode.Schema"/> and <see cref="ZoneTreeSqlErrorCode.Connection"/>: the
  /// transaction, or the open, may succeed when it runs again. After
  /// <see cref="ZoneTreeSqlErrorCode.Connection"/> it runs on a new connection, and the statement that was in
  /// flight may have taken effect.
  /// </summary>
  public override bool IsTransient => Code is ZoneTreeSqlErrorCode.Busy or ZoneTreeSqlErrorCode.Schema or ZoneTreeSqlErrorCode.Locked or ZoneTreeSqlErrorCode.Connection;

  /// <summary>Creates an error with a code and a message.</summary>
  public ZoneTreeSqlException(ZoneTreeSqlErrorCode code, string message)
      : base(message)
  {
    Code = code;
  }

  /// <summary>Creates an error with a code, a message and the exception that caused it.</summary>
  public ZoneTreeSqlException(ZoneTreeSqlErrorCode code, string message, Exception inner)
      : base(message, inner)
  {
    Code = code;
  }

  /// <summary>Creates a constraint violation: its code is <see cref="ZoneTreeSqlErrorCode.Constraint"/>.</summary>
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
