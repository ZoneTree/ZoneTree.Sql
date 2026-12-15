using System.Globalization;

namespace ZoneTree.Sql.Parsing;

internal static class ShutdownTimeout
{
  /// <summary>The longest SHUTDOWN WITH TIMEOUT, in seconds: int.MaxValue milliseconds, the range of a busy timeout.</summary>
  public const double MaxSeconds = int.MaxValue / 1000.0;

  public static readonly string Range =
      $"SHUTDOWN WITH TIMEOUT takes seconds, from 0 to {MaxSeconds.ToString(CultureInfo.InvariantCulture)}";

  /// <summary>SHUTDOWN's seconds as a timeout, to the millisecond; false out of range, NaN included.</summary>
  public static bool TryConvert(double seconds, out TimeSpan timeout)
  {
    timeout = default;
    if (!(seconds >= 0 && seconds <= MaxSeconds))
      return false;
    timeout = TimeSpan.FromMilliseconds(Math.Round(seconds * 1000));
    return true;
  }
}
