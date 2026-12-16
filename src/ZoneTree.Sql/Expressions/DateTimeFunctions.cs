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
    Functions.Register("unixepoch", 0, int.MaxValue, t => Make("unixepoch", t,
        static (d, _) => SqlValue.Integer((long)Math.Floor(d.UnixSeconds)), SqlType.Integer));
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
        var formatted = StrFTime(a[0].TextValue, d);
        return formatted == null ? SqlValue.NullOf(SqlType.Text) : SqlValue.Text(formatted);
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
        // timediff(A,B) describes the shift from B to A. Month-end overflow
        // makes that operation directional, so work from B for either sign.
        var delta = (x.Year - y.Year) * 12 + x.Value.Month - y.Value.Month;
        var shifted = ShiftMonths(y, delta, out _);
        while (positive ? shifted.Milliseconds > x.Milliseconds : shifted.Milliseconds < x.Milliseconds)
        {
          delta += positive ? -1 : 1;
          shifted = ShiftMonths(y, delta, out _);
        }
        var years = Math.Abs(delta) / 12;
        var months = Math.Abs(delta) % 12;
        var rest = TimeSpan.FromTicks(Math.Abs(x.Milliseconds - shifted.Milliseconds) * TimeSpan.TicksPerMillisecond);
        return SqlValue.Text(string.Create(Invariant, $"{sign}{years:0000}-{months:00}-{rest.Days:00} {rest.Hours:00}:{rest.Minutes:00}:{rest.Seconds:00}.{rest.Milliseconds:000}"));
      },
    });
  }

  // A dynamic modifier can select subsecond precision per row. Keep the
  // vector REAL throughout, including rows requesting integral seconds.
  internal static ScalarFunction FractionalUnixEpoch(SqlType[] types) => Make("unixepoch", types,
      static (d, subsec) => SqlValue.Real(subsec ? d.UnixSeconds : Math.Floor(d.UnixSeconds)), SqlType.Real);

  internal static bool IsSubsecond(string text) => text.Equals("subsec", StringComparison.OrdinalIgnoreCase) ||
      text.Equals("subsecond", StringComparison.OrdinalIgnoreCase);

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
            else if (IsSubsecond(s))
            {
              result = context?.StatementTime ?? DateTime.UtcNow;
              subsec = true;
            }
            else if (double.TryParse(s, NumberStyles.Float, Invariant, out var n))
            {
              if (!double.IsFinite(n))
                return false;
              numeric = n;
            }
            else if (!TryParseText(s, out result, out yearOffset))
              return false;
            break;
          }
      }
    }
    var modifiers = args.Length > 1 ? args[1..] : [];
    var unix = false;
    string first = null;
    if (!modifiers.IsEmpty && !modifiers[0].IsNull)
    {
      // Numeric interpretations apply to the original input only.
      first = modifiers[0].ToString();
      if (first.Equals("unixepoch", StringComparison.OrdinalIgnoreCase) ||
          first.Equals("julianday", StringComparison.OrdinalIgnoreCase))
      {
        if (double.IsNaN(numeric))
          return false;
        unix = first[0] is 'u' or 'U';
        first = null;
        modifiers = modifiers[1..];
      }
      else if (first.Equals("auto", StringComparison.OrdinalIgnoreCase))
      {
        unix = numeric < 0 || numeric >= 5373484.5;
        first = null;
        modifiers = modifiers[1..];
      }
    }
    if (!double.IsNaN(numeric) && !TryNumeric(numeric, unix, out result, out yearOffset))
      return false;
    var overflow = 0;
    foreach (var m in modifiers)
    {
      if (m.IsNull)
        return false;
      var s = (first ?? m.ToString()).TrimEnd().ToLowerInvariant();
      first = null;
      if (s.Length == 0 || char.IsWhiteSpace(s[0]))
        return false;
      if (s == "floor" && !AddMilliseconds(ref result, -overflow * (long)MillisecondsPerDay))
        return false;
      overflow = 0;
      if (s is "localtime" or "utc" or "floor" or "ceiling")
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
      if (!ApplyShift(s, ref result, ref yearOffset, out overflow))
        return false;
    }
    instant = new Instant(result, yearOffset);
    return instant.Milliseconds is >= 0 and < EndMilliseconds;
  }

  // The target month must be in range. Normalize an overflowing day forward
  // by default, keeping the excess for an immediately following floor modifier.
  static Instant ShiftMonths(Instant source, int months, out int overflow)
  {
    var index = (source.Year + CycleYears) * 12 + source.Value.Month - 1 + months;
    var year = index / 12 - CycleYears;
    var month = index % 12 + 1;
    var offset = year <= 0 ? CycleYears : 0;
    var start = new DateTime(year + offset, month, 1);
    var day = source.Value.Day;
    overflow = Math.Max(0, day - DateTime.DaysInMonth(start.Year, month));
    return new Instant(start.AddDays(day - 1).AddTicks(source.Value.TimeOfDay.Ticks), offset);
  }

  static bool ApplyShift(ReadOnlySpan<char> s, ref DateTime value, ref int yearOffset, out int overflow)
  {
    overflow = 0;
    var space = s.IndexOf(' ');
    if (space < 0)
    {
      var clock = s;
      var negative = clock[0] == '-';
      if (negative || clock[0] == '+')
        clock = clock[1..];
      return TryClock(ref clock, out var ms) && clock.IsEmpty && AddMilliseconds(ref value, negative ? -ms : ms);
    }
    if (!double.TryParse(s[..space], NumberStyles.Float, Invariant, out var n) || !double.IsFinite(n))
      return false;
    var unit = s[(space + 1)..].Trim();
    if (unit.EndsWith("s", StringComparison.Ordinal))
      unit = unit[..^1];
    double amount;
    switch (unit)
    {
      case "day":
        amount = n * MillisecondsPerDay;
        break;
      case "hour":
        amount = n * 3_600_000;
        break;
      case "minute":
        amount = n * 60_000;
        break;
      case "second":
        amount = n * 1000;
        break;
      case "month":
      case "year":
        if (Math.Abs(n) > 180_000)
          return false;
        var years = unit[0] == 'y';
        var whole = (int)n;
        var months = years ? whole * 12 : whole;
        var index = (value.Year - yearOffset) * 12 + value.Month - 1 + months;
        if (index < -4713 * 12 || index >= 10000 * 12)
          return false;
        var shifted = ShiftMonths(new Instant(value, yearOffset), months, out overflow);
        value = shifted.Value;
        yearOffset = shifted.YearOffset;
        amount = (n - whole) * (years ? 365 : 30) * MillisecondsPerDay;
        break;
      default:
        return false;
    }
    return Math.Abs(amount) < EndMilliseconds &&
        AddMilliseconds(ref value, (long)Math.Round(amount, MidpointRounding.AwayFromZero));
  }

  static bool AddMilliseconds(ref DateTime value, long ms)
  {
    if (ms > (DateTime.MaxValue.Ticks - value.Ticks) / TimeSpan.TicksPerMillisecond ||
        ms < -value.Ticks / TimeSpan.TicksPerMillisecond)
      return false;
    value = value.AddTicks(ms * TimeSpan.TicksPerMillisecond);
    return true;
  }

  static int Pair(ReadOnlySpan<char> text) =>
      char.IsAsciiDigit(text[0]) && char.IsAsciiDigit(text[1]) ? (text[0] - '0') * 10 + text[1] - '0' : -1;

  static bool TryClock(ref ReadOnlySpan<char> text, out int milliseconds)
  {
    milliseconds = 0;
    if (text.Length < 5 || text[2] != ':')
      return false;
    var hour = Pair(text);
    var minute = Pair(text[3..]);
    if (hour is < 0 or > 24 || minute is < 0 or > 59 || hour == 24 && minute != 0)
      return false;
    milliseconds = (hour * 60 + minute) * 60_000;
    text = text[5..];
    if (text.IsEmpty || text[0] != ':')
      return true;
    var second = text.Length < 3 ? -1 : Pair(text[1..]);
    if (second is < 0 or > 59 || hour == 24 && second != 0)
      return false;
    milliseconds += second * 1000;
    text = text[3..];
    if (text.IsEmpty || text[0] != '.')
      return true;
    if (text.Length < 2 || !char.IsAsciiDigit(text[1]))
      return false;
    var fraction = 0;
    var i = 1;
    for (; i < text.Length && char.IsAsciiDigit(text[i]); ++i)
    {
      if (hour == 24 && text[i] != '0')
        return false;
      if (i <= 3)
        fraction = fraction * 10 + text[i] - '0';
      else if (i == 4 && text[i] >= '5' && fraction < 999)
        ++fraction;
    }
    milliseconds += i == 2 ? fraction * 100 : i == 3 ? fraction * 10 : fraction;
    text = text[i..];
    return true;
  }

  // SQLite date functions normalize a calendar day up to 31 and accept a
  // sequence of spaces and T separators. Stored TIMESTAMPs use the strict parser.
  static bool TryParseText(ReadOnlySpan<char> text, out DateTime value, out int yearOffset)
  {
    value = default;
    yearOffset = 0;
    var negative = text.StartsWith("-");
    if (negative)
      text = text[1..];
    if (text.Length >= 10 && text[4] == '-' && text[7] == '-')
    {
      if (!int.TryParse(text[..4], NumberStyles.None, Invariant, out var year))
        return false;
      if (negative)
        year = -year;
      var month = Pair(text[5..]);
      var day = Pair(text[8..]);
      if (year < -4713 || month is < 1 or > 12 || day is < 1 or > 31)
        return false;
      yearOffset = year <= 0 ? CycleYears : 0;
      value = new DateTime(year + yearOffset, month, 1).AddDays(day - 1);
      text = text[10..];
      if (!text.IsEmpty && text[0] != 'T' && !char.IsWhiteSpace(text[0]))
        return false;
      while (!text.IsEmpty && (text[0] == 'T' || char.IsWhiteSpace(text[0])))
        text = text[1..];
      if (text.IsEmpty)
        return true;
    }
    else if (!negative)
      value = new DateTime(2000, 1, 1);
    else
      return false;
    if (!TryClock(ref text, out var ms))
      return false;
    text = text.TrimStart();
    if (!text.IsEmpty && !text.Equals("Z", StringComparison.OrdinalIgnoreCase))
    {
      if (text.Length != 6 || text[0] is not ('+' or '-') || text[3] != ':')
        return false;
      var hours = Pair(text[1..]);
      var minutes = Pair(text[4..]);
      if (hours is < 0 or > 14 || minutes is < 0 or > 59)
        return false;
      ms -= (text[0] == '-' ? -1 : 1) * (hours * 60 + minutes) * 60_000;
    }
    return AddMilliseconds(ref value, ms);
  }

  static string StrFTime(string format, Instant instant)
  {
    var d = instant.Value;
    var sb = new StringBuilder();
    for (var i = 0; i < format.Length; ++i)
    {
      var c = format[i];
      if (c != '%')
      {
        sb.Append(c);
        continue;
      }
      if (++i == format.Length)
        return null;
      var f = format[i];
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
          sb.Append(instant.Julian.ToString("G16", Invariant));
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
          return null;
      }
    }
    return sb.ToString();
  }
}
