using System.Diagnostics;
using System.Globalization;

namespace ZoneTree.Sql.Execution;

/// <summary>
/// What EXPLAIN ANALYZE measures of an operator: the rows it returned, how often it opened, and the time it took,
/// its inputs' time included. Under a parallel operator, the workers' copies add up, so times can exceed the
/// statement's.
/// </summary>
internal sealed class OperatorProfile
{
  public long Rows;

  public long Loops;

  /// <summary>Stopwatch ticks.</summary>
  public long Ticks;

  public void Add(OperatorProfile other)
  {
    Rows += other.Rows;
    Loops += other.Loops;
    Ticks += other.Ticks;
  }

  public static double ToMilliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

  /// <summary>The measurements as EXPLAIN ANALYZE shows them after an operator's description.</summary>
  public static string Describe(OperatorProfile profile) =>
      profile == null
          ? "(never executed)"
          : string.Create(CultureInfo.InvariantCulture, $"(rows={profile.Rows} loops={profile.Loops} time={ToMilliseconds(profile.Ticks):0.###} ms)");
}
