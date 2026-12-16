using System.Globalization;
using System.Text;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Expressions;

/// <summary>
/// SQLite's date and time functions: date, time, datetime, julianday, unixepoch,
/// strftime and timediff, with SQLite's modifiers. They accept SQLite's text, integer
/// and real forms, and native DATE, TIME and TIMESTAMP values.
/// </summary>
internal static class DateTimeFunctions
{
  const long UnixEpochMilliseconds = 210_866_760_000_000;
  const long EndMilliseconds = 464_269_060_800_000; // First millisecond of year 10000.
  const int MillisecondsPerDay = 86_400_000;

  // SQLite's Julian epoch predates DateTime. Twelve Gregorian 400-year cycles preserve
  // weekdays and leap years while putting the early dates inside DateTime's range.
  const int CycleYears = 4_800;
  const long CycleMilliseconds = 12L * 146_097 * MillisecondsPerDay;
  const long FirstDateTime = UnixEpochMilliseconds - 62_135_596_800_000;

  readonly record struct Instant(DateTime Value, int YearOffset)
  {
    public int Year => Value.Year - YearOffset;
    public long Milliseconds => FirstDateTime + Value.Ticks / TimeSpan.TicksPerMillisecond -
        (YearOffset == 0 ? 0 : CycleMilliseconds);
    public double Julian => (double)Milliseconds / MillisecondsPerDay;
    public double UnixSeconds => (Milliseconds - UnixEpochMilliseconds) / 1000.0;

    public string Format(string pattern) => YearOffset == 0
        ? Value.ToString(pattern, Invariant)
        : Year.ToString("0000", Invariant) + Value.ToString(pattern[4..], Invariant);
  }

  static bool TryNumeric(double value, bool unix, out DateTime result, out int yearOffset)
  {
    // Round once at SQLite's millisecond precision, before converting to ticks.
    var ms = unix ? Math.Floor(value * 1000 + 0.5) + UnixEpochMilliseconds
                  : Math.Floor(value * MillisecondsPerDay + 0.5);
    result = default;
    yearOffset = 0;
    if (!(ms >= 0 && ms < EndMilliseconds))
      return false;
    var elapsed = (long)ms - FirstDateTime;
    if (elapsed < 0)
    {
      elapsed += CycleMilliseconds;
      yearOffset = CycleYears;
    }
    result = new DateTime(elapsed * TimeSpan.TicksPerMillisecond);
    return true;
  }

  static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

  public static void Register()
  {
    Functions.Register("date", 0, int.MaxValue, t => Make("date", t, static (d, _) => SqlValue.Text(d.Format("yyyy-MM-dd")), spells: SqlType.Date));
    Functions.Register("time", 0, int.MaxValue, t => Make("time", t, static (d, subsec) => SqlValue.Text(d.Value.ToString(subsec ? "HH:mm:ss.fff" : "HH:mm:ss", Invariant)), spells: SqlType.Time));
    Functions.Register("datetime", 0, int.MaxValue, t => Make("datetime", t, static (d, subsec) => SqlValue.Text(d.Format(subsec ? "yyyy-MM-dd HH:mm:ss.fff" : "yyyy-MM-dd HH:mm:ss")), spells: SqlType.Timestamp));
    Functions.Register("julianday", 0, int.MaxValue, t => Make("julianday", t, static (d, _) => SqlValue.Real(d.Julian), SqlType.Real));
    Functions.Register("unixepoch", 0, int.MaxValue, t => Make("unixepoch", t, static (d, subsec) =>
        subsec ? SqlValue.Real(d.UnixSeconds) : SqlValue.Integer((long)Math.Floor(d.UnixSeconds)),
        SqlType.Integer));
    Functions.Register("strftime", 1, int.MaxValue, t => new ScalarFunction
    {
      Name = "strftime",
      ReturnType = SqlType.Text,
      ArgumentTypes = [SqlType.Text, .. t[1..]],
      PropagatesNull = false,
      Deterministic = false,
      Stable = true,
      Invoke = static (a, c) =>
      {
        if (a[0].IsNull)
          return SqlValue.NullOf(SqlType.Text);
        if (!TryCompute(a[1..], c, out var d, out _))
          return SqlValue.NullOf(SqlType.Text);
        return SqlValue.Text(StrFTime(a[0].TextValue, d));
      },
    });
    Functions.Register("timediff", 2, 2, t => new ScalarFunction
    {
      Name = "timediff",
      ReturnType = SqlType.Text,
      ArgumentTypes = [.. t],
      PropagatesNull = true,
      Deterministic = false,
      Stable = true,
      Invoke = static (a, c) =>
      {
        if (!TryCompute(a[..1], c, out var x, out _) || !TryCompute(a[1..2], c, out var y, out _))
          return SqlValue.NullOf(SqlType.Text);
        var positive = x.Milliseconds >= y.Milliseconds;
        var sign = positive ? "+" : "-";
        var (later, earlier) = positive ? (x.Value, y.Value) : (y.Value, x.Value);
        var years = later.Year - earlier.Year;
        var months = later.Month - earlier.Month;
        var shifted = earlier.AddYears(years).AddMonths(months);
        if (shifted > later)
        {
          months -= 1;
          shifted = earlier.AddYears(years).AddMonths(months);
        }
        if (months < 0)
        {
          months += 12;
          years -= 1;
        }
        var rest = later - shifted;
        return SqlValue.Text(string.Create(Invariant, $"{sign}{years:0000}-{months:00}-{rest.Days:00} {rest.Hours:00}:{rest.Minutes:00}:{rest.Seconds:00}.{rest.Milliseconds:000}"));
      },
    });
  }

  static ScalarFunction Make(string name, SqlType[] types, Func<Instant, bool, SqlValue> format, SqlType returnType = SqlType.Text,
      SqlType spells = SqlType.Null) => new()
  {
    Name = name,
    ReturnType = returnType,
    Spells = spells,
    ArgumentTypes = [.. types],
    PropagatesNull = false,
    // 'now' makes the result depend on the time of the statement.
    Deterministic = false,
    Stable = true,
    Invoke = (a, c) =>
    {
      if (!TryCompute(a, c, out var d, out var subsec))
        return SqlValue.NullOf(returnType);
      return format(d, subsec);
    },
  };

  /// <summary>Applies a time value and its modifiers, as SQLite does.</summary>
  static bool TryCompute(ReadOnlySpan<SqlValue> args, ExecContext context, out Instant instant, out bool subsec)
  {
    subsec = false;
    instant = default;
    var result = default(DateTime);
    var yearOffset = 0;
    var numeric = double.NaN;
    if (args.Length == 0)
      result = context?.StatementTime ?? DateTime.UtcNow;
    else
    {
      var v = args[0];
      if (v.IsNull)
        return false;
      switch (v.Type)
      {
        case SqlType.Date:
          result = v.DateValue.ToDateTime(TimeOnly.MinValue);
          break;
        case SqlType.Time:
          result = new DateTime(2000, 1, 1).Add(v.TimeValue.ToTimeSpan());
          break;
        case SqlType.Timestamp:
          result = v.TimestampValue;
          break;
        case SqlType.Integer:
        case SqlType.Boolean:
          numeric = v.Int64;
          break;
        case SqlType.Real:
          numeric = v.Double;
          break;
        case SqlType.Decimal:
          numeric = (double)v.DecimalValue;
          break;
        default:
          {
            var s = v.TextValue.Trim();
            if (s.Equals("now", StringComparison.OrdinalIgnoreCase))
              result = context?.StatementTime ?? DateTime.UtcNow;
            else if (double.TryParse(s, NumberStyles.Float, Invariant, out var n))
            {
              if (!double.IsFinite(n))
                return false;
              numeric = n;
            }
            else if (!TryParseText(s, out result))
              return false;
            break;
          }
      }
    }
    var modifiers = args.Length > 1 ? args[1..] : [];
    var unix = false;
    if (!modifiers.IsEmpty && !modifiers[0].IsNull)
    {
      // Numeric interpretations apply to the original input only.
      var first = modifiers[0].ToString();
      if (first.Equals("unixepoch", StringComparison.OrdinalIgnoreCase) ||
          first.Equals("julianday", StringComparison.OrdinalIgnoreCase))
      {
        if (double.IsNaN(numeric))
          return false;
        unix = first[0] is 'u' or 'U';
        modifiers = modifiers[1..];
      }
      else if (first.Equals("auto", StringComparison.OrdinalIgnoreCase))
      {
        unix = numeric < 0 || numeric >= 5373484.5;
        modifiers = modifiers[1..];
      }
    }
    if (!double.IsNaN(numeric) && !TryNumeric(numeric, unix, out result, out yearOffset))
      return false;
    foreach (var m in modifiers)
    {
      if (m.IsNull)
        return false;
      var s = m.ToString().TrimEnd().ToLowerInvariant();
      if (s.Length == 0 || char.IsWhiteSpace(s[0]))
        return false;
      if (s is "localtime" or "utc")
        continue;
      if (s is "subsec" or "subsecond")
      {
        subsec = true;
        continue;
      }
      if (s == "start of month")
      {
        result = new DateTime(result.Year, result.Month, 1);
        continue;
      }
      if (s == "start of year")
      {
        result = new DateTime(result.Year, 1, 1);
        continue;
      }
      if (s == "start of day")
      {
        result = result.Date;
        continue;
      }
      if (s.StartsWith("weekday ", StringComparison.Ordinal))
      {
        if (!int.TryParse(s.AsSpan(8), NumberStyles.Integer, Invariant, out var weekday) || weekday is < 0 or > 6)
          return false;
        var days = (weekday - (int)result.DayOfWeek + 7) % 7;
        if (result > DateTime.MaxValue.AddDays(-days))
          return false;
        result = result.AddDays(days);
        continue;
      }
      if (!ApplyShift(s, ref result))
        return false;
    }
    instant = new Instant(result, yearOffset);
    return instant.Milliseconds is >= 0 and < EndMilliseconds;
  }

  static bool ApplyShift(string s, ref DateTime value)
  {
    var space = s.IndexOf(' ');
    if (space < 0)
    {
      // ±HH:MM[:SS]
      if (TimeSpan.TryParse(s.TrimStart('+'), Invariant, out var span))
      {
        if (span.Ticks > DateTime.MaxValue.Ticks - value.Ticks || span.Ticks < -value.Ticks)
          return false;
        value = value.Add(span);
        return true;
      }
      return false;
    }
    if (!double.TryParse(s.AsSpan(0, space), NumberStyles.Float, Invariant, out var n))
      return false;
    var unit = s[(space + 1)..].Trim();
    if (unit.EndsWith('s'))
      unit = unit[..^1];
    try
    {
      switch (unit)
      {
        case "day":
          value = value.AddDays(n);
          return true;
        case "hour":
          value = value.AddHours(n);
          return true;
        case "minute":
          value = value.AddMinutes(n);
          return true;
        case "second":
          value = value.AddSeconds(n);
          return true;
        case "month":
          value = value.AddMonths((int)n);
          return true;
        case "year":
          value = value.AddYears((int)n);
          return true;
        default:
          return false;
      }
    }
    catch (ArgumentOutOfRangeException)
    {
      return false;
    }
  }

  static bool TryParseText(string s, out DateTime value)
  {
    if (Conversions.TryParseTimestamp(s, out value))
      return true;
    if (TimeOnly.TryParseExact(s, ["HH:mm", "HH:mm:ss", "HH:mm:ss.FFFFFFF"], Invariant, DateTimeStyles.None, out var time))
    {
      value = new DateTime(2000, 1, 1).Add(time.ToTimeSpan());
      return true;
    }
    return false;
  }

  static string StrFTime(string format, Instant instant)
  {
    var d = instant.Value;
    var sb = new StringBuilder();
    for (var i = 0; i < format.Length; ++i)
    {
      var c = format[i];
      if (c != '%' || i + 1 >= format.Length)
      {
        sb.Append(c);
        continue;
      }
      var f = format[++i];
      switch (f)
      {
        case 'd':
          sb.Append(d.Day.ToString("00", Invariant));
          break;
        case 'e':
          sb.Append(d.Day.ToString(Invariant).PadLeft(2));
          break;
        case 'f':
          sb.Append((d.Second + d.Millisecond / 1000.0).ToString("00.000", Invariant));
          break;
        case 'F':
          sb.Append(instant.Format("yyyy-MM-dd"));
          break;
        case 'H':
          sb.Append(d.Hour.ToString("00", Invariant));
          break;
        case 'I':
          sb.Append(((d.Hour + 11) % 12 + 1).ToString("00", Invariant));
          break;
        case 'j':
          sb.Append(d.DayOfYear.ToString("000", Invariant));
          break;
        case 'J':
          sb.Append(instant.Julian.ToString("0.0#########", Invariant));
          break;
        case 'k':
          sb.Append(d.Hour.ToString(Invariant).PadLeft(2));
          break;
        case 'l':
          sb.Append(((d.Hour + 11) % 12 + 1).ToString(Invariant).PadLeft(2));
          break;
        case 'm':
          sb.Append(d.Month.ToString("00", Invariant));
          break;
        case 'M':
          sb.Append(d.Minute.ToString("00", Invariant));
          break;
        case 'p':
          sb.Append(d.Hour < 12 ? "AM" : "PM");
          break;
        case 'P':
          sb.Append(d.Hour < 12 ? "am" : "pm");
          break;
        case 'R':
          sb.Append(d.ToString("HH:mm", Invariant));
          break;
        case 's':
          sb.Append(((long)Math.Floor(instant.UnixSeconds)).ToString(Invariant));
          break;
        case 'S':
          sb.Append(d.Second.ToString("00", Invariant));
          break;
        case 'T':
          sb.Append(d.ToString("HH:mm:ss", Invariant));
          break;
        case 'u':
          sb.Append(d.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)d.DayOfWeek);
          break;
        case 'w':
          sb.Append((int)d.DayOfWeek);
          break;
        case 'W':
          sb.Append(((d.DayOfYear + 6 - ((int)d.DayOfWeek + 6) % 7) / 7).ToString("00", Invariant));
          break;
        case 'U':
          sb.Append(((d.DayOfYear + 6 - (int)d.DayOfWeek) / 7).ToString("00", Invariant));
          break;
        case 'Y':
          sb.Append(instant.Year.ToString("0000", Invariant));
          break;
        case 'G':
          sb.Append((ISOWeek.GetYear(d) - instant.YearOffset).ToString("0000", Invariant));
          break;
        case 'g':
          sb.Append((ISOWeek.GetYear(d) % 100).ToString("00", Invariant));
          break;
        case 'V':
          sb.Append(ISOWeek.GetWeekOfYear(d).ToString("00", Invariant));
          break;
        case '%':
          sb.Append('%');
          break;
        default:
          sb.Append('%').Append(f);
          break;
      }
    }
    return sb.ToString();
  }
}
