using System.Buffers;
using System.Globalization;
using System.Reflection;
using System.Text;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Expressions;

internal delegate SqlValue ScalarInvoke(ReadOnlySpan<SqlValue> args, ExecContext context);

/// <summary>
/// A scalar function resolved for its argument types.
/// </summary>
internal sealed class ScalarFunction
{
  public string Name { get; init; }

  public SqlType ReturnType { get; init; }

  /// <summary>The type each argument is converted to; Null keeps the argument's type.</summary>
  public SqlType[] ArgumentTypes { get; init; }

  public bool Deterministic { get; init; } = true;

  /// <summary>
  /// Not deterministic, but the same for the same arguments throughout one statement: the date and
  /// time functions, whose 'now' is the statement's time (<see cref="Execution.ExecContext.StatementTime"/>).
  /// Such a call can bound an index seek, as SQLite allows; random() cannot.
  /// </summary>
  public bool Stable { get; init; }

  /// <summary>When true, a NULL argument gives a NULL result without calling Invoke.</summary>
  public bool PropagatesNull { get; init; } = true;

  public ScalarInvoke Invoke { get; init; }

  // The collation used inside a scalar comparison, independent of COLLATE on its result.
  public Catalog.Collation InputCollation { get; init; }

  /// <summary>Registered by the application on a database, not built in.</summary>
  public bool Registered { get; init; }

  /// <summary>Returns JSON text: as an argument of a JSON function it is JSON, not a string.</summary>
  public bool ProducesJson { get; init; }

  /// <summary>
  /// For date(), time() and datetime(): the type their TEXT result spells, DATE, TIME or TIMESTAMP. Beside a
  /// value of a date or time type, the result takes the type it spells, as a literal adapts.
  /// </summary>
  public SqlType Spells { get; init; }

  /// <summary>For JSON functions: the invoke for arguments of which some are JSON values.</summary>
  public Func<JsonArgument[], ScalarInvoke> WithJsonArguments { get; init; }
}

/// <summary>
/// Resolves a function for its argument types, or returns null when they do not fit.
/// </summary>
internal delegate ScalarFunction ScalarResolver(SqlType[] argumentTypes);

internal static class Functions
{
  /// <summary>
  /// ZoneTree.Sql's version as its package states it, such as 1.0.0: the informational version without
  /// the source revision that follows a '+'.
  /// </summary>
  public static readonly string EngineVersion = ReadEngineVersion();

  static string ReadEngineVersion()
  {
    var assembly = typeof(Functions).Assembly;
    var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    var plus = version.IndexOf('+');
    return plus >= 0 ? version[..plus] : version;
  }

  static readonly Dictionary<string, ScalarResolver> Scalars = new(StringComparer.OrdinalIgnoreCase);

  static readonly Dictionary<string, (int Min, int Max)> Arity = new(StringComparer.OrdinalIgnoreCase);

  static Functions()
  {
    RegisterBuiltIns();
    Alias("length", "char_length", "character_length");
    Alias("lower", "lcase");
    Alias("upper", "ucase");
    Alias("ifnull", "nvl");
    Alias("iif", "if");
    Alias("repeat", "replicate");
    DateTimeFunctions.Register();
    JsonFunctions.Register();
  }

  // Use the canonical resolver (including its typing and execution rules).
  static void Alias(string name, params string[] aliases)
  {
    var (min, max) = Arity[name];
    foreach (var alias in aliases)
      Register(alias, min, max, Scalars[name]);
  }

  public static void Register(string name, int minArgs, int maxArgs, ScalarResolver resolver)
  {
    Scalars[name] = resolver;
    Arity[name] = (minArgs, maxArgs);
  }

  public static bool Exists(string name) => Scalars.ContainsKey(name);

  public static bool IsConditional(string name) =>
      Scalars.TryGetValue(name, out var resolver) &&
      (resolver == Scalars["iif"] || resolver == Scalars["ifnull"] || resolver == Scalars["coalesce"]);

  public static ScalarFunction Resolve(string name, SqlType[] argumentTypes)
  {
    if (!Scalars.TryGetValue(name, out var resolver))
      return null;
    var (min, max) = Arity[name];
    if (argumentTypes.Length < min || argumentTypes.Length > max)
      throw ZoneTreeSqlException.Error($"wrong number of arguments to function {name}()");
    var function = resolver(argumentTypes);
    if (function == null)
      throw ZoneTreeSqlException.Error($"no such function: {name}({string.Join(", ", argumentTypes.Select(t => t.DeclaredName()))})");
    return function;
  }

  static ScalarFunction Make(string name, SqlType returnType, SqlType[] args, ScalarInvoke invoke, bool propagatesNull = true, bool deterministic = true) =>
      new()
      {
        Name = name,
        ReturnType = returnType,
        ArgumentTypes = args,
        Invoke = invoke,
        PropagatesNull = propagatesNull,
        Deterministic = deterministic,
      };

  /// <summary>The length of a blob a function makes: too big past SQLite's SQLITE_MAX_LENGTH.</summary>
  static int BlobLength(long length) =>
      length > Storage.Overflow.MaxLength ? throw Storage.Overflow.TooBig() : (int)Math.Max(length, 0);

  static SqlType[] Repeat(SqlType type, int n)
  {
    var a = new SqlType[n];
    Array.Fill(a, type);
    return a;
  }

  /// <summary>The common type of several arguments, ignoring NULL literals.</summary>
  public static SqlType CommonType(ReadOnlySpan<SqlType> types, bool allowText = false, bool provisional = false)
  {
    var result = SqlType.Null;
    foreach (var t in types)
    {
      if (t == SqlType.Null)
        continue;
      if (result == SqlType.Null)
      {
        result = t;
        continue;
      }
      if (result == t)
        continue;
      var common = Conversions.CommonNumericType(result, t);
      if (common == SqlType.Null && result is SqlType.Date or SqlType.Timestamp && t is SqlType.Date or SqlType.Timestamp)
        common = SqlType.Timestamp;
      // Conditional results can format a value as text. Never interpret binary
      // data as text or use a permissive explicit cast to reconcile set columns.
      if (common == SqlType.Null && allowText && result != SqlType.Blob && t != SqlType.Blob &&
          (result == SqlType.Text || t == SqlType.Text))
        common = SqlType.Text;
      if (common == SqlType.Null && provisional)
        return result;
      if (common == SqlType.Null)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Mismatch,
            $"No common type for {result.DeclaredName()} and {t.DeclaredName()}. Use an explicit CAST.");
      result = common;
    }
    return result;
  }

  static bool IsTextLike(SqlType t) => t is SqlType.Text or SqlType.Blob or SqlType.Null;

  static SqlValue NullIf(ReadOnlySpan<SqlValue> args, Catalog.Collation collation) =>
      !args[0].IsNull && !args[1].IsNull && Comparison.Compare(in args[0], in args[1], collation) == 0
          ? SqlValue.NullOf(args[0].Type) : args[0];

  static SqlValue MinMax(ReadOnlySpan<SqlValue> args, bool max, Catalog.Collation collation)
  {
    var best = args[0];
    for (var i = 1; i < args.Length; ++i)
    {
      var order = Comparison.Compare(in args[i], in best, collation);
      // Scalar min takes the last equal argument, max the first.
      if (max ? order > 0 : order <= 0)
        best = args[i];
    }
    return best;
  }

  public static ScalarFunction WithInputCollation(ScalarFunction function, Catalog.Collation collation)
  {
    var max = function.Name == "max";
    return new ScalarFunction
    {
      Name = function.Name,
      ReturnType = function.ReturnType,
      ArgumentTypes = function.ArgumentTypes,
      PropagatesNull = function.PropagatesNull,
      InputCollation = collation,
      Invoke = function.Name == "nullif"
          ? (a, _) => NullIf(a, collation)
          : (a, _) => MinMax(a, max, collation),
    };
  }

  static void RegisterBuiltIns()
  {
    Register("abs", 1, 1, t => t[0] switch
    {
      SqlType.Integer or SqlType.Boolean => Make("abs", SqlType.Integer, [SqlType.Integer], static (a, _) =>
      {
        var v = a[0].Int64;
        if (v == long.MinValue)
          throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Range, "integer overflow");
        return SqlValue.Integer(Math.Abs(v));
      }),
      SqlType.Real or SqlType.Null => Make("abs", SqlType.Real, [SqlType.Real], static (a, _) => SqlValue.Real(Math.Abs(a[0].Double))),
      SqlType.Decimal => Make("abs", SqlType.Decimal, [SqlType.Decimal], static (a, _) => SqlValue.Decimal(Math.Abs(a[0].DecimalValue))),
      SqlType.Text => Make("abs", SqlType.Real, [SqlType.Real], static (a, _) => SqlValue.Real(Math.Abs(a[0].Double))),
      _ => null,
    });

    Register("sign", 1, 1, t => t[0] switch
    {
      SqlType.Integer or SqlType.Boolean => Make("sign", SqlType.Integer, [SqlType.Integer], static (a, _) => SqlValue.Integer(Math.Sign(a[0].Int64))),
      SqlType.Real or SqlType.Null => Make("sign", SqlType.Integer, [SqlType.Real], static (a, _) => SqlValue.Integer(Math.Sign(a[0].Double))),
      SqlType.Decimal => Make("sign", SqlType.Integer, [SqlType.Decimal], static (a, _) => SqlValue.Integer(Math.Sign(a[0].DecimalValue))),
      _ => null,
    });

    foreach (var name in new[] { "coalesce", "ifnull" })
    {
      var n = name;
      Register(n, 2, n == "ifnull" ? 2 : int.MaxValue, t =>
      {
        var common = CommonType(t, allowText: true);
        return Make(n, common, Repeat(common, t.Length), static (a, _) =>
        {
          foreach (var v in a)
          {
            if (!v.IsNull)
              return v;
          }
          return a[^1];
        }, propagatesNull: false);
      });
    }

    Register("nullif", 2, 2, t =>
    {
      var common = CommonType(t);
      // Compare mixed INTEGER and REAL directly. Widening first can both
      // invent a match and corrupt the untouched first argument on a miss.
      var targets = (t[0], t[1]) is (SqlType.Integer, SqlType.Real) or (SqlType.Real, SqlType.Integer)
          ? t : [common, common];
      return Make("nullif", t[0] == SqlType.Null ? common : t[0], targets,
          static (a, _) => NullIf(a, Catalog.Collation.Binary), propagatesNull: false);
    });

    Register("iif", 3, 3, t =>
    {
      var common = CommonType(t[1..], allowText: true);
      return Make("iif", common, [SqlType.Boolean, common, common], static (a, _) =>
          !a[0].IsNull && a[0].Int64 != 0 ? a[1] : a[2], propagatesNull: false);
    });

    Register("typeof", 1, 1, t => Make("typeof", SqlType.Text, [SqlType.Null], static (a, _) =>
        SqlValue.Text(a[0].IsNull ? "null" : a[0].Type.Name()), propagatesNull: false));

    Register("length", 1, 1, t => t[0] switch
    {
      SqlType.Blob => Make("length", SqlType.Integer, [SqlType.Blob], static (a, _) => SqlValue.Integer(a[0].Span.Length)),
      _ => Make("length", SqlType.Integer, [SqlType.Text], static (a, _) => SqlValue.Integer(Utf8.CharCount(a[0].Span))),
    });

    Register("octet_length", 1, 1, t => Make("octet_length", SqlType.Integer, [t[0] == SqlType.Blob ? SqlType.Blob : SqlType.Text], static (a, _) => SqlValue.Integer(a[0].Span.Length)));

    Register("lower", 1, 1, t => Make("lower", SqlType.Text, [SqlType.Text], static (a, _) => SqlValue.Text(Utf8.AsciiLower(a[0].Span))));
    Register("upper", 1, 1, t => Make("upper", SqlType.Text, [SqlType.Text], static (a, _) => SqlValue.Text(Utf8.AsciiUpper(a[0].Span))));

    Register("left", 2, 2, _ => Make("left", SqlType.Text, [SqlType.Text, SqlType.Integer], static (a, _) =>
        SqlValue.Text(Utf8.Ends(a[0].Bytes, a[1].Int64, right: false))));
    Register("right", 2, 2, _ => Make("right", SqlType.Text, [SqlType.Text, SqlType.Integer], static (a, _) =>
        SqlValue.Text(Utf8.Ends(a[0].Bytes, a[1].Int64, right: true))));
    Register("reverse", 1, 1, _ => Make("reverse", SqlType.Text, [SqlType.Text], static (a, _) =>
        SqlValue.Text(Utf8.Reverse(a[0].Span))));
    Register("repeat", 2, 2, _ => Make("repeat", SqlType.Text, [SqlType.Text, SqlType.Integer], static (a, _) =>
        SqlValue.Text(Utf8.Repeat(a[0].Bytes, a[1].Int64))));
    Register("unistr", 1, 1, _ => Make("unistr", SqlType.Text, [SqlType.Text], static (a, _) =>
        a[0].Span.Contains((byte)'\\') ? SqlValue.Text(UnicodeLiterals.Decode(a[0].TextValue)) : a[0]));

    foreach (var name in new[] { "substr", "substring" })
    {
      Register(name, 2, 3, t =>
      {
        var blob = t[0] == SqlType.Blob;
        return Make("substr", blob ? SqlType.Blob : SqlType.Text, t.Length == 2 ? [blob ? SqlType.Blob : SqlType.Text, SqlType.Integer] : [blob ? SqlType.Blob : SqlType.Text, SqlType.Integer, SqlType.Integer],
            blob
                ? static (a, _) => SqlValue.Blob(Utf8.Substring(a[0].Bytes, a[1].Int64, a.Length > 2 ? a[2].Int64 : (long?)null, bytes: true))
                : static (a, _) => SqlValue.Text(Utf8.Substring(a[0].Bytes, a[1].Int64, a.Length > 2 ? a[2].Int64 : (long?)null, bytes: false)));
      });
    }

    foreach (var (name, mode) in new[] { ("trim", 3), ("ltrim", 1), ("rtrim", 2) })
    {
      var m = mode;
      Register(name, 1, 2, t => Make(name, SqlType.Text, t.Length == 1 ? [SqlType.Text] : [SqlType.Text, SqlType.Text], (a, _) =>
          SqlValue.Text(Utf8.Trim(a[0].Bytes, a.Length > 1 ? a[1].Span : " "u8, (m & 1) != 0, (m & 2) != 0))));
    }

    Register("replace", 3, 3, t => Make("replace", SqlType.Text, [SqlType.Text, SqlType.Text, SqlType.Text], static (a, _) =>
        SqlValue.Text(Utf8.Replace(a[0].Bytes, a[1].Span, a[2].Span))));

    Register("instr", 2, 2, t =>
    {
      var blob = t[0] == SqlType.Blob;
      return Make("instr", SqlType.Integer, [blob ? SqlType.Blob : SqlType.Text, blob ? SqlType.Blob : SqlType.Text], blob
          ? static (a, _) =>
          {
            var i = a[0].Span.IndexOf(a[1].Span);
            return SqlValue.Integer(i + 1);
          }
          : static (a, _) =>
          {
            var span = a[0].Span;
            var i = span.IndexOf(a[1].Span);
            return SqlValue.Integer(i < 0 ? 0 : Utf8.CharCount(span[..i]) + 1);
          });
    });

    Register("hex", 1, 1, t => Make("hex", SqlType.Text, [t[0] == SqlType.Blob ? SqlType.Blob : SqlType.Text], static (a, _) =>
    {
      var bytes = a[0].Span;
      if (bytes.IsEmpty)
        return SqlValue.Text(Array.Empty<byte>());
      var utf8 = GC.AllocateUninitializedArray<byte>(BlobLength(2L * bytes.Length));
      Convert.TryToHexString(bytes, utf8, out var written);
      return SqlValue.Text(utf8, 0, written);
    }));

    Register("unhex", 1, 2, t => Make("unhex", SqlType.Blob, t.Length == 1 ? [SqlType.Text] : [SqlType.Text, SqlType.Text], static (a, _) =>
    {
      var s = a[0].TextValue;
      if (a.Length > 1)
      {
        var ignore = a[1].TextValue;
        s = new string(s.Where(c => !ignore.Contains(c)).ToArray());
      }
      try
      {
        return SqlValue.Blob(Convert.FromHexString(s));
      }
      catch (FormatException)
      {
        return SqlValue.NullOf(SqlType.Blob);
      }
    }));

    Register("quote", 1, 1, _ => Make("quote", SqlType.Text, [SqlType.Null], static (a, _) =>
        SqlValue.Text(Quote(a[0])), propagatesNull: false));
    Register("unistr_quote", 1, 1, _ => Make("unistr_quote", SqlType.Text, [SqlType.Null], static (a, _) =>
        a[0] is { Type: SqlType.Text, IsNull: false } && UnicodeLiterals.NeedsEscapes(a[0].Span)
            ? SqlValue.Text(UnicodeLiterals.Quote(a[0].Span)) : SqlValue.Text(Quote(a[0])),
        propagatesNull: false));

    Register("round", 1, 2, t =>
    {
      if (t[0] == SqlType.Decimal)
        return Make("round", SqlType.Decimal, t.Length == 1 ? [SqlType.Decimal] : [SqlType.Decimal, SqlType.Integer], static (a, _) =>
            SqlValue.Decimal(Math.Round(a[0].DecimalValue, a.Length > 1 ? (int)Math.Clamp(a[1].Int64, 0, 28) : 0, MidpointRounding.AwayFromZero)));
      return Make("round", SqlType.Real, t.Length == 1 ? [SqlType.Real] : [SqlType.Real, SqlType.Integer], static (a, _) =>
      {
        var digits = a.Length > 1 ? (int)Math.Clamp(a[1].Int64, 0, 30) : 0;
        var x = a[0].Double;
        if (digits > 15)
          return SqlValue.Real(x);
        return SqlValue.Real(Math.Round(x, digits, MidpointRounding.AwayFromZero));
      });
    });

    foreach (var name in new[] { "max", "min" })
    {
      var isMax = name == "max";
      Register(name, 2, int.MaxValue, t =>
      {
        var common = CommonType(t);
        return Make(name, common, Repeat(common, t.Length), (a, _) => MinMax(a, isMax, Catalog.Collation.Binary));
      });
    }

    Register("random", 0, 0, t => Make("random", SqlType.Integer, [], static (_, _) => SqlValue.Integer(Random.Shared.NextInt64(long.MinValue, long.MaxValue)), deterministic: false));
    // A blob longer than SQLite's SQLITE_MAX_LENGTH is too big, as in SQLite.
    Register("randomblob", 1, 1, t => Make("randomblob", SqlType.Blob, [SqlType.Integer], static (a, _) =>
    {
      var b = new byte[Math.Max(1, BlobLength(a[0].Int64))];
      Random.Shared.NextBytes(b);
      return SqlValue.Blob(b);
    }, deterministic: false));
    Register("zeroblob", 1, 1, t => Make("zeroblob", SqlType.Blob, [SqlType.Integer], static (a, _) =>
        SqlValue.Blob(new byte[Math.Max(0, BlobLength(a[0].Int64))])));

    Register("char", 0, int.MaxValue, t => Make("char", SqlType.Text, Repeat(SqlType.Integer, t.Length), static (a, _) =>
    {
      var sb = new StringBuilder();
      foreach (var v in a)
      {
        if (v.IsNull)
          continue;
        var cp = v.Int64;
        if (cp is >= 0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF))
          sb.Append(char.ConvertFromUtf32((int)cp));
        else
          sb.Append('�');
      }
      return SqlValue.Text(sb.ToString());
    }, propagatesNull: false));

    Register("unicode", 1, 1, t => Make("unicode", SqlType.Integer, [SqlType.Text], static (a, _) =>
    {
      var span = a[0].Span;
      if (span.IsEmpty)
        return SqlValue.NullOf(SqlType.Integer);
      Rune.DecodeFromUtf8(span, out var rune, out var consumed);
      return SqlValue.Integer(rune.Value);
    }));

    Register("concat", 1, int.MaxValue, t => Make("concat", SqlType.Text, Repeat(SqlType.Text, t.Length), static (a, _) =>
    {
      var total = 0;
      foreach (var v in a)
      {
        if (!v.IsNull)
          total += v.Span.Length;
      }
      var result = new byte[total];
      var p = 0;
      foreach (var v in a)
      {
        if (v.IsNull)
          continue;
        v.Span.CopyTo(result.AsSpan(p));
        p += v.Span.Length;
      }
      return SqlValue.Text(result);
    }, propagatesNull: false));

    Register("concat_ws", 2, int.MaxValue, t => Make("concat_ws", SqlType.Text, Repeat(SqlType.Text, t.Length), static (a, _) =>
    {
      if (a[0].IsNull)
        return SqlValue.NullOf(SqlType.Text);
      var sep = a[0].TextValue;
      return SqlValue.Text(string.Join(sep, a[1..].ToArray().Where(x => !x.IsNull).Select(x => x.TextValue)));
    }, propagatesNull: false));

    foreach (var name in new[] { "likely", "unlikely" })
      Register(name, 1, 1, t => Make(name, t[0], [t[0]], static (a, _) => a[0], propagatesNull: false));
    Register("likelihood", 2, 2, t => Make("likelihood", t[0], [t[0], SqlType.Real], static (a, _) => a[0], propagatesNull: false));

    Register("last_insert_rowid", 0, 0, t => Make("last_insert_rowid", SqlType.Integer, [], static (_, c) => SqlValue.Integer(c.Session.LastInsertRowid), deterministic: false));
    Register("changes", 0, 0, t => Make("changes", SqlType.Integer, [], static (_, c) => SqlValue.Integer(c.Session.Changes), deterministic: false));
    Register("total_changes", 0, 0, t => Make("total_changes", SqlType.Integer, [], static (_, c) => SqlValue.Integer(c.Session.TotalChanges), deterministic: false));
    Register("sqlite_version", 0, 0, t => Make("sqlite_version", SqlType.Text, [], static (_, _) => SqlValue.Text("3.46.0")));
    Register("zonetree_sql_version", 0, 0, t => Make("zonetree_sql_version", SqlType.Text, [], static (_, _) => SqlValue.Text(EngineVersion)));

    Register("printf", 0, int.MaxValue, t => Make("printf", SqlType.Text, Repeat(SqlType.Null, t.Length), static (a, _) => Printf.Format(a), propagatesNull: false));
    Register("format", 0, int.MaxValue, t => Make("format", SqlType.Text, Repeat(SqlType.Null, t.Length), static (a, _) => Printf.Format(a), propagatesNull: false));

    RegisterMath();
  }

  static string Quote(in SqlValue v) => v.IsNull ? "NULL" : v.Type switch
  {
    SqlType.Text => "'" + v.TextValue.Replace("'", "''") + "'",
    SqlType.Blob => "X'" + Convert.ToHexString(v.Span) + "'",
    SqlType.Integer or SqlType.Real or SqlType.Decimal or SqlType.Boolean => v.ToString(),
    _ => "'" + v.ToString() + "'",
  };

  static void RegisterMath()
  {
    void Unary(string name, Func<double, double> f)
    {
      Register(name, 1, 1, _ => Make(name, SqlType.Real, [SqlType.Real], (a, _) =>
      {
        var r = f(a[0].Double);
        return SqlValue.Real(r);
      }));
    }

    Unary("acos", Math.Acos);
    Unary("acosh", Math.Acosh);
    Unary("asin", Math.Asin);
    Unary("asinh", Math.Asinh);
    Unary("atan", Math.Atan);
    Unary("atanh", Math.Atanh);
    Unary("cos", Math.Cos);
    Unary("cosh", Math.Cosh);
    Unary("sin", Math.Sin);
    Unary("sinh", Math.Sinh);
    Unary("tan", Math.Tan);
    Unary("tanh", Math.Tanh);
    Unary("exp", Math.Exp);
    Unary("ln", static x => x > 0 ? Math.Log(x) : double.NaN);
    Unary("log10", static x => x > 0 ? Math.Log10(x) : double.NaN);
    Unary("log2", static x => x > 0 ? Math.Log2(x) : double.NaN);
    Unary("sqrt", Math.Sqrt);
    Unary("degrees", x => x * 180.0 / Math.PI);
    Unary("radians", x => x * Math.PI / 180.0);

    foreach (var name in new[] { "ceil", "ceiling", "floor", "trunc" })
    {
      Func<double, double> f = name switch { "floor" => Math.Floor, "trunc" => Math.Truncate, _ => Math.Ceiling };
      Func<decimal, decimal> fd = name switch { "floor" => decimal.Floor, "trunc" => decimal.Truncate, _ => decimal.Ceiling };
      Register(name, 1, 1, t => t[0] switch
      {
        SqlType.Integer or SqlType.Boolean => Make(name, SqlType.Integer, [SqlType.Integer], static (a, _) => a[0]),
        SqlType.Decimal => Make(name, SqlType.Decimal, [SqlType.Decimal], (a, _) => SqlValue.Decimal(fd(a[0].DecimalValue))),
        _ => Make(name, SqlType.Real, [SqlType.Real], (a, _) => SqlValue.Real(f(a[0].Double))),
      });
    }

    Register("log", 1, 2, t => t.Length == 1
        ? Make("log", SqlType.Real, [SqlType.Real], static (a, _) =>
            a[0].Double > 0 ? SqlValue.Real(Math.Log10(a[0].Double)) : SqlValue.NullOf(SqlType.Real))
        : Make("log", SqlType.Real, [SqlType.Real, SqlType.Real], static (a, _) =>
            a[0].Double > 1 && a[1].Double > 0
                ? SqlValue.Real(Math.Log(a[1].Double) / Math.Log(a[0].Double)) : SqlValue.NullOf(SqlType.Real)));
    foreach (var name in new[] { "pow", "power" })
      Register(name, 2, 2, _ => Make(name, SqlType.Real, [SqlType.Real, SqlType.Real], static (a, _) => SqlValue.Real(Math.Pow(a[0].Double, a[1].Double))));
    Register("atan2", 2, 2, _ => Make("atan2", SqlType.Real, [SqlType.Real, SqlType.Real], static (a, _) => SqlValue.Real(Math.Atan2(a[0].Double, a[1].Double))));
    Register("mod", 2, 2, t => Make("mod", SqlType.Real, [SqlType.Real, SqlType.Real], static (a, _) =>
        a[1].Double == 0 ? SqlValue.NullOf(SqlType.Real) : SqlValue.Real(Math.IEEERemainder(a[0].Double, a[1].Double) is var r && Math.Sign(r) != Math.Sign(a[0].Double) && r != 0 ? r + Math.Abs(a[1].Double) * Math.Sign(a[0].Double) : r)));
    Register("pi", 0, 0, _ => Make("pi", SqlType.Real, [], static (_, _) => SqlValue.Real(Math.PI)));
  }
}

/// <summary>
/// UTF-8 helpers with SQLite's semantics: case folding is ASCII only.
/// </summary>
internal static class Utf8
{
  public static int CharCount(ReadOnlySpan<byte> s)
  {
    var count = 0;
    foreach (var b in s)
    {
      if ((b & 0xC0) != 0x80)
        ++count;
    }
    return count;
  }

  public static byte[] AsciiLower(ReadOnlySpan<byte> s)
  {
    var r = s.ToArray();
    for (var i = 0; i < r.Length; ++i)
    {
      var b = r[i];
      if (b is >= (byte)'A' and <= (byte)'Z')
        r[i] = (byte)(b | 0x20);
    }
    return r;
  }

  public static byte[] AsciiUpper(ReadOnlySpan<byte> s)
  {
    var r = s.ToArray();
    for (var i = 0; i < r.Length; ++i)
    {
      var b = r[i];
      if (b is >= (byte)'a' and <= (byte)'z')
        r[i] = (byte)(b & ~0x20);
    }
    return r;
  }

  /// <summary>The byte offset of the character at a 0-based index, or the length.</summary>
  public static int ByteOffset(ReadOnlySpan<byte> s, long index)
  {
    var chars = 0L;
    for (var i = 0; i < s.Length; ++i)
    {
      if ((s[i] & 0xC0) != 0x80)
      {
        if (chars == index)
          return i;
        ++chars;
      }
    }
    return s.Length;
  }

  // LEFT and RIGHT count Unicode code points. A negative count drops
  // characters from the opposite end, including for long.MinValue.
  public static BytesRef Ends(BytesRef value, long count, bool right)
  {
    var total = CharCount(value.Span);
    var take = count < 0 ? Math.Max(0, total + count) : Math.Min(count, total);
    if (take == total)
      return value;
    if (take == 0)
      return BytesRef.Empty;
    var at = ByteOffset(value.Span, right ? total - take : take);
    return right ? new BytesRef(value.Array, value.Offset + at, value.Length - at)
                 : new BytesRef(value.Array, value.Offset, at);
  }

  public static byte[] Reverse(ReadOnlySpan<byte> text)
  {
    var result = new byte[text.Length];
    for (var start = 0; start < text.Length;)
    {
      var end = start + 1;
      while (end < text.Length && (text[end] & 0xC0) == 0x80)
        ++end;
      text[start..end].CopyTo(result.AsSpan(text.Length - end));
      start = end;
    }
    return result;
  }

  public static BytesRef Repeat(BytesRef value, long count)
  {
    if (count <= 0 || value.Length == 0)
      return BytesRef.Empty;
    if (count == 1)
      return value;
    if (count > Storage.Overflow.MaxLength / value.Length)
      throw Storage.Overflow.TooBig();
    var result = new byte[value.Length * (int)count];
    value.Span.CopyTo(result);
    for (var n = value.Length; n < result.Length; n *= 2)
      result.AsSpan(0, Math.Min(n, result.Length - n)).CopyTo(result.AsSpan(n));
    return new BytesRef(result);
  }

  /// <summary>SQLite's substr(X, Y, Z), counting characters for text and bytes for blobs.</summary>
  public static BytesRef Substring(BytesRef value, long start, long? length, bool bytes)
  {
    var s = value.Span;
    long total = bytes ? s.Length : CharCount(s);
    long p1 = start;
    long p2;
    var negativeLength = false;
    if (length.HasValue)
    {
      p2 = length.Value;
      if (p2 < 0)
      {
        p2 = -p2;
        negativeLength = true;
      }
    }
    else
      p2 = long.MaxValue / 2;
    if (p1 < 0)
    {
      p1 += total;
      if (p1 < 0)
      {
        p2 += p1;
        if (p2 < 0)
          p2 = 0;
        p1 = 0;
      }
    }
    else if (p1 > 0)
      --p1;
    else if (p2 > 0)
      --p2;
    if (negativeLength)
    {
      p1 -= p2;
      if (p1 < 0)
      {
        p2 += p1;
        p1 = 0;
      }
    }
    if (p1 + p2 > total)
      p2 = Math.Max(0, total - p1);
    if (p2 <= 0 || p1 >= total)
      return BytesRef.Empty;
    if (bytes)
      return new BytesRef(value.Array, value.Offset + (int)p1, (int)p2);
    var from = ByteOffset(s, p1);
    var to = ByteOffset(s, p1 + p2);
    return new BytesRef(value.Array, value.Offset + from, to - from);
  }

  public static BytesRef Trim(BytesRef value, ReadOnlySpan<byte> characters, bool left, bool right)
  {
    if (characters.IsEmpty || value.Length == 0)
      return value;
    var s = value.Span;
    var start = 0;
    var end = s.Length;
    if (characters.Length == 1)
    {
      var c = characters[0];
      if (left)
        while (start < end && s[start] == c)
          ++start;
      if (right)
        while (end > start && s[end - 1] == c)
          --end;
    }
    else
    {
      // Match complete code points. A set of UTF-16 chars can remove only
      // half of a supplementary character that shares a surrogate.
      while (left && start < end)
      {
        Rune.DecodeFromUtf8(s[start..end], out _, out var size);
        if (characters.IndexOf(s.Slice(start, size)) < 0)
          break;
        start += size;
      }
      while (right && start < end)
      {
        Rune.DecodeLastFromUtf8(s[start..end], out _, out var size);
        if (characters.IndexOf(s.Slice(end - size, size)) < 0)
          break;
        end -= size;
      }
    }
    return new BytesRef(value.Array, value.Offset + start, end - start);
  }

  public static BytesRef Replace(BytesRef value, ReadOnlySpan<byte> find, ReadOnlySpan<byte> replacement)
  {
    var s = value.Span;
    var i = find.IsEmpty ? -1 : s.IndexOf(find);
    if (i < 0)
      return value;
    var writer = new ArrayBufferWriter<byte>(s.Length);
    do
    {
      writer.Write(s[..i]);
      writer.Write(replacement);
      s = s[(i + find.Length)..];
      i = s.IndexOf(find);
    } while (i >= 0);
    writer.Write(s);
    return new BytesRef(writer.WrittenSpan.ToArray());
  }
}

/// <summary>
/// SQLite's printf(): %d %i %u %f %e %g %s %q %Q %x %X %o %c %%, with flags, width and precision.
/// </summary>
internal static class Printf
{
  // Text field widths and precisions are UTF-8 byte counts unless ! is
  // specified. Always end a truncated field at a code point boundary.
  sealed class Output
  {
    byte[] bytes = new byte[32];

    public int Length { get; private set; }

    public Span<byte> Extend(int count)
    {
      if ((uint)count > Storage.Overflow.MaxLength - Length)
        throw Storage.Overflow.TooBig();
      var start = Length;
      Length += count;
      if (Length > bytes.Length)
        Array.Resize(ref bytes, Math.Max(Length, Math.Min(Storage.Overflow.MaxLength, bytes.Length * 2)));
      return bytes.AsSpan(start, count);
    }

    public Output Append(char ascii, int count = 1)
    {
      if (count != 0)
        Extend(count).Fill((byte)ascii);
      return this;
    }

    public Output Append(ReadOnlySpan<char> ascii)
    {
      Ascii.FromUtf16(ascii, Extend(ascii.Length), out _);
      return this;
    }

    public SqlValue Result() => SqlValue.Text(bytes, 0, Length);
  }

  static ReadOnlySpan<byte> Text(in SqlValue value)
  {
    if (value.Type == SqlType.Text)
      return value.Span;
    if (value.Type != SqlType.Blob)
      return Encoding.UTF8.GetBytes(value.ToString());
    if (!System.Text.Unicode.Utf8.IsValid(value.Span))
      throw ZoneTreeSqlException.Error("format requires UTF-8 text. Use hex() for binary data.");
    return value.Span;
  }

  public static SqlValue Format(ReadOnlySpan<SqlValue> args)
  {
    if (args.Length == 0 || args[0].IsNull)
      return SqlValue.NullOf(SqlType.Text);
    var format = Text(args[0]);
    var sb = new Output();
    var next = 1;
    var i = 0;
    while (i < format.Length)
    {
      if (format[i] != '%')
      {
        var count = format[i..].IndexOf((byte)'%');
        if (count < 0)
          count = format.Length - i;
        format.Slice(i, count).CopyTo(sb.Extend(count));
        i += count;
        continue;
      }
      ++i;
      var alternate = false;
      var bang = false;
      var group = false;
      var leftAlign = false;
      var plus = false;
      var zero = false;
      var space = false;
      while (i < format.Length && "-+0 #,!".Contains((char)format[i]))
      {
        switch ((char)format[i])
        {
          case '!':
            bang = true;
            break;
          case '#':
            alternate = true;
            break;
          case ',':
            group = true;
            break;
          case '-':
            leftAlign = true;
            break;
          case '+':
            plus = true;
            break;
          case '0':
            zero = true;
            break;
          case ' ':
            space = true;
            break;
        }
        ++i;
      }
      var width = ReadSize(format, ref i, args, ref next);
      if (width < 0)
      {
        width = -width;
        leftAlign = true;
      }
      var precision = -1;
      if (i < format.Length && format[i] == '.')
      {
        ++i;
        precision = Math.Abs(ReadSize(format, ref i, args, ref next));
      }
      if (width > Storage.Overflow.MaxLength - sb.Length)
        throw Storage.Overflow.TooBig();
      while (i < format.Length && format[i] == 'l')
        ++i;
      if (i >= format.Length)
        throw ZoneTreeSqlException.Error("incomplete format directive. Use %% for a literal percent sign.");
      var conversion = (char)format[i++];
      // Neither a literal percent nor SQLite's no-op %n consumes a value.
      if (conversion == 'n')
        continue;
      if (conversion == '%')
      {
        var pad = Math.Max(0, width - 1);
        sb.Append(' ', leftAlign ? 0 : pad).Append('%').Append(' ', leftAlign ? pad : 0);
        continue;
      }
      var arg = next < args.Length ? args[next++] : SqlValue.Null;
      switch (conversion)
      {
        case 'd':
        case 'i':
        case 'u':
        case 'r':
        case 'p':
        case 'x':
        case 'X':
        case 'o':
          AppendInteger(sb, arg.IsNull ? 0 : ToInteger(arg), conversion, width, precision,
              leftAlign, zero, plus, space, alternate, group);
          continue;
        case 'f':
        case 'F':
        case 'e':
        case 'E':
        case 'g':
        case 'G':
          AppendReal(sb, arg.IsNull ? 0 : ToReal(arg), conversion, width, precision,
              leftAlign, zero, plus, space, alternate, group, bang);
          continue;
        case 'c':
          AppendCharacter(sb, arg, width, precision, leftAlign);
          break;
        case 's':
        case 'z':
        case 'q':
        case 'Q':
        case 'w':
          AppendText(sb, arg, conversion, width, precision, leftAlign, bang, alternate);
          break;
        default:
          throw ZoneTreeSqlException.Error($"invalid format directive at byte {i}");
      }
    }
    return sb.Result();
  }

  static void AppendCharacter(Output sb, in SqlValue arg, int width, int precision, bool left)
  {
    var text = arg.IsNull ? default : Text(arg);
    var first = text.IsEmpty ? "\0"u8 : text[..Utf8.ByteOffset(text, 1)];
    var repeat = Math.Max(1, precision);
    var padding = Math.Max(0, width - repeat);
    if (repeat > (Storage.Overflow.MaxLength - sb.Length - padding) / first.Length)
      throw Storage.Overflow.TooBig();
    if (!left)
      sb.Append(' ', padding);
    var field = sb.Extend(repeat * first.Length);
    first.CopyTo(field);
    for (var n = first.Length; n < field.Length; n *= 2)
      field[..Math.Min(n, field.Length - n)].CopyTo(field[n..]);
    if (left)
      sb.Append(' ', padding);
  }

  static void AppendText(Output sb, in SqlValue arg, char conversion, int width, int precision, bool left, bool bang, bool alternate)
  {
    var text = arg.IsNull ? conversion switch
    {
      'q' or 'w' => "(NULL)"u8,
      'Q' => "NULL"u8,
      _ => default,
    } : Text(arg);
    if (precision >= 0 && precision < text.Length)
    {
      var end = bang ? Utf8.ByteOffset(text, precision) : precision;
      if (!bang)
        while (end > 0 && (text[end] & 0xC0) == 0x80)
          --end;
      text = text[..end];
    }
    var quote = conversion == 'Q' && !arg.IsNull;
    var escape = conversion switch { 'q' or 'Q' => (byte)'\'', 'w' => (byte)'"', _ => (byte)0 };
    var unicode = alternate && (conversion == 'q' || quote && UnicodeLiterals.NeedsEscapes(text));
    if (escape != 0 && !unicode && text.Contains((byte)0))
    {
      // Only %Q supplies the whole SQL expression needed to represent a NUL.
      if (!quote)
        throw ZoneTreeSqlException.Error("format cannot quote an embedded NUL in a SQL fragment. Use %Q for a text value.");
      unicode = true;
    }
    var extra = unicode ? UnicodeLiterals.EscapedLength(text, quote) - text.Length :
        (quote ? 2 : 0) + (escape == 0 ? 0 : text.Count(escape));
    if (extra > Storage.Overflow.MaxLength - sb.Length - text.Length)
      throw Storage.Overflow.TooBig();
    var padding = Math.Max(0, width - extra - (bang && width > 0 ? Utf8.CharCount(text) : text.Length));
    if (!left)
      sb.Append(' ', padding);
    if (unicode)
      UnicodeLiterals.Escape(text, sb.Extend(text.Length + extra), quote);
    else
      AppendQuoted(sb, text, quote, escape);
    if (left)
      sb.Append(' ', padding);
  }

  static void AppendQuoted(Output sb, ReadOnlySpan<byte> text, bool quote, byte escape)
  {
    if (quote)
      sb.Append('\'');
    if (escape != 0)
    {
      int pos;
      while ((pos = text.IndexOf(escape)) >= 0)
      {
        text[..(pos + 1)].CopyTo(sb.Extend(pos + 1));
        sb.Append((char)escape);
        text = text[(pos + 1)..];
      }
    }
    text.CopyTo(sb.Extend(text.Length));
    if (quote)
      sb.Append('\'');
  }

  static int ReadSize(ReadOnlySpan<byte> format, ref int i, ReadOnlySpan<SqlValue> args, ref int next)
  {
    long value = 0;
    if (i < format.Length && format[i] == '*')
    {
      ++i;
      if (next < args.Length)
      {
        var arg = args[next++];
        value = arg.IsNull ? 0 : ToInteger(arg);
      }
    }
    else
    {
      while (i < format.Length && char.IsAsciiDigit((char)format[i]))
      {
        value = value * 10 + (format[i++] - '0');
        if (value > Storage.Overflow.MaxLength)
          throw Storage.Overflow.TooBig();
      }
    }
    if (value is < -Storage.Overflow.MaxLength or > Storage.Overflow.MaxLength)
      throw Storage.Overflow.TooBig();
    return (int)value;
  }

  static void AppendInteger(Output sb, long value, char conversion, int width, int precision,
      bool left, bool zero, bool plus, bool space, bool alternate, bool group)
  {
    var signed = conversion is 'd' or 'i' or 'r';
    var negative = signed && value < 0;
    var sign = !signed ? "" : negative ? "-" : plus ? "+" : space ? " " : "";
    var prefix = !alternate || value == 0 ? "" : conversion switch
    {
      'x' or 'p' => "0x", 'X' => "0X", 'o' => "0", _ => "",
    };
    var number = negative ? unchecked((ulong)-value) : unchecked((ulong)value);
    Span<char> digits = stackalloc char[22]; // 64 bits in base eight
    if (conversion == 'o')
    {
      var start = digits.Length;
      do
      {
        digits[--start] = (char)('0' + (number & 7));
        number >>= 3;
      } while (number != 0);
      digits = digits[start..];
    }
    else
    {
      number.TryFormat(digits, out var length, conversion switch { 'x' => "x", 'X' or 'p' => "X", _ => "D" }, CultureInfo.InvariantCulture);
      digits = digits[..length];
    }
    var suffix = conversion != 'r' ? "" : number % 100 is >= 11 and <= 13 ? "th" :
        (number % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
    var count = Math.Max(precision - suffix.Length, digits.Length);
    if (zero)
      count = Math.Max(count, width - sign.Length - suffix.Length);
    var commas = group && conversion is 'd' or 'i' or 'u' ? (count - 1) / 3 : 0;
    var total = count + sign.Length + prefix.Length + suffix.Length + commas;
    if (total > Storage.Overflow.MaxLength - sb.Length)
      throw Storage.Overflow.TooBig();
    var pad = Math.Max(width - total, 0);
    if (!left)
      sb.Append(' ', pad);
    sb.Append(sign).Append(prefix);
    if (commas == 0)
      sb.Append('0', count - digits.Length).Append(digits);
    else
      for (var remaining = count; remaining > 0; --remaining)
      {
        if (remaining < count && remaining % 3 == 0)
          sb.Append(',');
        sb.Append(remaining > digits.Length ? '0' : digits[^remaining]);
      }
    if (suffix.Length != 0)
      sb.Append(suffix);
    if (left)
      sb.Append(' ', pad);
  }

  static void AppendReal(Output sb, double value, char conversion, int width, int precision,
      bool left, bool zero, bool plus, bool space, bool alternate, bool group, bool bang)
  {
    var sign = value < 0 ? "-" : plus ? "+" : space ? " " : "";
    if (!double.IsFinite(value))
    {
      var text = double.IsNaN(value) ? "NaN" : sign + "Inf";
      var pad = Math.Max(width - text.Length, 0);
      sb.Append(' ', left ? 0 : pad).Append(text).Append(' ', left ? pad : 0);
      return;
    }
    // A fixed-size scientific representation keeps the scratch space
    // independent of field width. Round once, before choosing g's notation.
    Span<char> buffer = stackalloc char[36];
    Math.Abs(value).TryFormat(buffer, out var length, "E26", CultureInfo.InvariantCulture);
    var exponent = int.Parse(buffer[(length - 4)..length], CultureInfo.InvariantCulture);
    buffer[2..(length - 5)].CopyTo(buffer[1..]);
    var digits = buffer[..27];
    var general = conversion is 'g' or 'G';
    var fixedPoint = conversion is 'f' or 'F';
    if (precision < 0)
      precision = 6;
    if (general && precision == 0)
      precision = 1;
    var keep = general ? precision : precision + 1 + (fixedPoint ? exponent : 0);
    keep = Math.Min(keep, bang ? 26 : 16);
    if (keep >= 0 && digits[keep] >= '5')
    {
      var j = keep - 1;
      while (j >= 0 && digits[j] == '9')
        digits[j--] = '0';
      if (j >= 0)
        ++digits[j];
      else
      {
        digits[0] = '1';
        ++exponent;
        keep = 1;
      }
    }
    if (keep <= 0)
    {
      digits[0] = '0';
      keep = 1;
      exponent = 0;
    }
    var scientific = general ? exponent < -4 || exponent >= precision : !fixedPoint;
    var point = scientific ? 1 : exponent + 1;
    var fraction = general ? precision - point : precision;
    if (general && !alternate || bang)
    {
      while (keep > 1 && digits[keep - 1] == '0')
        --keep;
      fraction = Math.Max(bang ? 1 : 0, Math.Min(fraction, keep - point));
    }
    var dot = fraction > 0 || alternate || bang;
    var commas = group && point > 0 ? (point - 1) / 3 : 0;
    var size = sign.Length + Math.Max(1, point) + commas + (dot ? 1 : 0) + fraction +
        (scientific ? Math.Abs(exponent) >= 100 ? 5 : 4 : 0);
    if (size > Storage.Overflow.MaxLength - sb.Length)
      throw Storage.Overflow.TooBig();
    var padding = Math.Max(width - size, 0);
    if (!left && !zero)
      sb.Append(' ', padding);
    sb.Append(sign);
    if (!left && zero)
      sb.Append('0', padding);
    if (point <= 0)
      sb.Append('0');
    for (var i = 0; i < point; ++i)
    {
      if (group && i > 0 && (point - i) % 3 == 0)
        sb.Append(',');
      sb.Append(i < keep ? digits[i] : '0');
    }
    if (dot)
      sb.Append('.');
    var leading = Math.Min(fraction, Math.Max(0, -point));
    var offset = Math.Clamp(point, 0, keep);
    var written = Math.Min(fraction - leading, keep - offset);
    sb.Append('0', leading).Append(digits.Slice(offset, written)).Append('0', fraction - leading - written);
    if (scientific)
    {
      sb.Append(conversion is 'g' or 'e' ? 'e' : 'E').Append(exponent < 0 ? '-' : '+');
      Math.Abs(exponent).TryFormat(buffer, out length, "D2", CultureInfo.InvariantCulture);
      sb.Append(buffer[..length]);
    }
    if (left)
      sb.Append(' ', padding);
  }

  static long ToInteger(in SqlValue v) => v.Type switch
  {
    SqlType.Integer or SqlType.Boolean => v.Int64,
    SqlType.Real => Conversions.RealToInteger(v.Double),
    SqlType.Decimal => (long)v.DecimalValue,
    _ => Conversions.TextToInteger(v.ToString()),
  };

  static double ToReal(in SqlValue v) => v.Type switch
  {
    SqlType.Integer or SqlType.Boolean => v.Int64,
    SqlType.Real => v.Double,
    SqlType.Decimal => (double)v.DecimalValue,
    _ => Conversions.TextToReal(v.ToString()),
  };
}
