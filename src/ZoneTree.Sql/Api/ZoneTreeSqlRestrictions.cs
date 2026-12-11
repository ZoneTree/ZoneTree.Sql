using System.Globalization;
using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql;

/// <summary>
/// What a host does not let a session's SQL do, set on <see cref="ZoneTreeSqlSession.Restrictions"/>:
/// a server restricts the sessions of its remote users so they cannot reach its files or change
/// what every session of the database sees. A refused statement fails with
/// <see cref="ZoneTreeSqlErrorCode.Auth"/> (<c>not authorized: ...</c>), when it is prepared and again
/// when it runs, so a statement prepared before the restrictions were set is refused too. Reading
/// a setting is always allowed. Immutable: one instance can serve many sessions.
/// </summary>
public sealed class ZoneTreeSqlRestrictions
{
  readonly long maxQueryMemoryLimit;

  readonly int maxDegreeOfParallelism;

  /// <summary>
  /// No statement reads or writes a file outside the database: VACUUM INTO, which writes its copy
  /// wherever the process may write, fails. Spill files go to the database's
  /// <see cref="ZoneTreeSqlOptions.TempDirectory"/>, which only the host sets, and stay allowed.
  /// </summary>
  public bool NoFileAccess { get; init; }

  /// <summary>
  /// No statement changes a setting of the whole database, which every session would see: PRAGMA
  /// write_concurrency = ... fails, while PRAGMA write_concurrency reads it. The pragmas that set
  /// the session's own settings stay allowed, within the caps.
  /// </summary>
  public bool NoDatabaseSettings { get; init; }

  /// <summary>
  /// The session stays read-only: <see cref="ZoneTreeSqlSession.ReadOnly"/> reads true, its changes
  /// fail with <see cref="ZoneTreeSqlErrorCode.ReadOnly"/> as a read-only session's do, and PRAGMA
  /// query_only = 0 fails.
  /// </summary>
  public bool ReadOnly { get; init; }

  /// <summary>
  /// The largest memory limit the session may have, in bytes; 0, the default, sets no cap. The
  /// session's <see cref="ZoneTreeSqlSession.QueryMemoryLimit"/> reads as at most the cap, a session
  /// without a limit included, and setting it past the cap or to 0 (no limit), by the property or
  /// by PRAGMA query_memory_limit, fails rather than being clamped.
  /// </summary>
  public long MaxQueryMemoryLimit
  {
    get => maxQueryMemoryLimit;
    init
    {
      ArgumentOutOfRangeException.ThrowIfNegative(value);
      maxQueryMemoryLimit = value;
    }
  }

  /// <summary>
  /// The largest degree of parallelism the session may have; 0, the default, sets no cap. The
  /// session's <see cref="ZoneTreeSqlSession.MaxDegreeOfParallelism"/> reads as at most the cap, and
  /// setting it past the cap, by the property or by PRAGMA threads, fails rather than being clamped.
  /// </summary>
  public int MaxDegreeOfParallelism
  {
    get => maxDegreeOfParallelism;
    init
    {
      ArgumentOutOfRangeException.ThrowIfNegative(value);
      maxDegreeOfParallelism = value;
    }
  }

  internal static ZoneTreeSqlException NotAuthorized(string reason) => new(ZoneTreeSqlErrorCode.Auth, "not authorized: " + reason);

  static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

  /// <summary>Refuses a memory limit past the cap; 0 sets no limit, which is past any cap.</summary>
  internal void AuthorizeQueryMemoryLimit(long limit, string what)
  {
    var cap = maxQueryMemoryLimit;
    if (cap > 0 && (limit == 0 || limit > cap))
      throw NotAuthorized($"{what} {(limit == 0 ? "0 (no limit)" : Number(limit))} is past the session's maximum of {Number(cap)} bytes");
  }

  /// <summary>
  /// Refuses a degree of parallelism past the cap. PRAGMA threads counts the threads besides the
  /// statement's own, so its message shows them with an offset of 1.
  /// </summary>
  internal void AuthorizeDegreeOfParallelism(int degree, string what, int shown)
  {
    var cap = maxDegreeOfParallelism;
    if (cap > 0 && degree > cap)
      throw NotAuthorized($"{what} {Number((long)degree - shown)} is past the session's maximum of {Number((long)cap - shown)}");
  }

  /// <summary>
  /// Refuses a statement these restrictions do not allow: VACUUM INTO, and the pragmas that set a
  /// database-wide setting, leave read-only or pass a cap. Called when a statement is prepared and
  /// when it runs.
  /// </summary>
  internal void Authorize(Statement statement)
  {
    switch (statement)
    {
      case VacuumStatement { Into: not null } when NoFileAccess:
        throw NotAuthorized("VACUUM INTO writes a file outside the database");
      case PragmaStatement pragma:
        Execution.Pragmas.Authorize(this, pragma);
        break;
    }
  }
}
