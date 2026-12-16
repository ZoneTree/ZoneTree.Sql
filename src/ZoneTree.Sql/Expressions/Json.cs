using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Expressions;

// Only a conditional with both plain text and JSON arms needs a per-row tag.
internal enum JsonArgument : byte { Plain, Document, Conditional }

/// <summary>
/// SQLite's JSON functions over JSON text, with System.Text.Json's document model.
/// </summary>
/// <remarks>
/// Output is minified, with UTF-8 written raw and numbers kept as they were written, as
/// SQLite's. Values extracted to SQL are TEXT: types are strict, and a JSON value's type
/// is known only when the document is read (docs/differences.md); CAST converts them.
/// </remarks>
internal static class Json
{
  static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, SkipValidation = true };

  static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 1000 };

  /// <summary>A parsed document: the root node, which is null for the JSON literal null.</summary>
  internal readonly struct Document(JsonNode root)
  {
    public readonly JsonNode Root = root;
  }

  /// <summary>
  /// An SQL value as JSON text, in UTF-8: the bytes of TEXT and of a BLOB, and the text of another type, as
  /// SQLite reads a number as JSON.
  /// </summary>
  public static ReadOnlySpan<byte> TextOf(in SqlValue value) =>
      value.Type.Physical() == PhysicalType.Bytes ? value.Span : Encoding.UTF8.GetBytes(value.ToString());

  public static Document Parse(in SqlValue text)
  {
    if (text.Type == SqlType.Blob)
      throw ZoneTreeSqlException.Error("JSON cannot hold BLOB values");
    if (!TryParse(TextOf(text), out var root, out _))
      throw ZoneTreeSqlException.Error("malformed JSON");
    return new Document(root);
  }

  public static bool TryParse(ReadOnlySpan<byte> text, out JsonNode root, out long errorPosition)
  {
    // JSON text is UTF-8. System.Text.Json reads a string's bytes as UTF-8 only when the string is taken, a
    // value or a key, and fails there: text that is not UTF-8 is malformed from its first byte that is not.
    if (!System.Text.Unicode.Utf8.IsValid(text))
    {
      root = null;
      errorPosition = InvalidUtf8Position(text);
      return false;
    }
    try
    {
      root = JsonNode.Parse(text, nodeOptions: null, documentOptions: DocumentOptions);
      errorPosition = 0;
      return true;
    }
    catch (JsonException e)
    {
      root = null;
      errorPosition = ErrorPosition(text, e);
      return false;
    }
  }

  /// <summary>The 1-based character position of the first byte that is not UTF-8, as json_error_position reports it.</summary>
  static long InvalidUtf8Position(ReadOnlySpan<byte> text)
  {
    long characters = 0;
    while (Rune.DecodeFromUtf8(text, out var rune, out var consumed) == OperationStatus.Done)
    {
      characters += rune.Utf16SequenceLength;
      text = text[consumed..];
    }
    return characters + 1;
  }

  /// <summary>The 1-based character position of a parse error, as json_error_position reports.</summary>
  static long ErrorPosition(ReadOnlySpan<byte> text, JsonException e)
  {
    var line = e.LineNumber ?? 0;
    var column = e.BytePositionInLine ?? 0;
    var offset = 0;
    for (long l = 0; l < line && offset < text.Length; ++offset)
    {
      if (text[offset] == (byte)'\n')
        ++l;
    }
    var bytes = (int)Math.Min(text.Length, offset + column);
    return Encoding.UTF8.GetCharCount(text[..bytes]) + 1;
  }

  public static byte[] Write(JsonNode node)
  {
    var buffer = new ArrayBufferWriter<byte>(64);
    using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
    {
      if (node == null)
        writer.WriteNullValue();
      else
        node.WriteTo(writer);
    }
    return buffer.WrittenSpan.ToArray();
  }

  public static SqlValue Text(JsonNode node) => SqlValue.Text(Write(node));

  /// <summary>The JSON type name of a node, as json_type returns it.</summary>
  public static string TypeName(JsonNode node)
  {
    switch (node?.GetValueKind())
    {
      case null:
      case JsonValueKind.Null:
        return "null";
      case JsonValueKind.True:
        return "true";
      case JsonValueKind.False:
        return "false";
      case JsonValueKind.Object:
        return "object";
      case JsonValueKind.Array:
        return "array";
      case JsonValueKind.String:
        return "text";
      default:
        var raw = Write(node);
        return raw.AsSpan().IndexOfAny("."u8) >= 0 || raw.AsSpan().IndexOfAny("eE"u8) >= 0 ? "real" : "integer";
    }
  }

  /// <summary>
  /// A node as an SQL value, in TEXT: strings unquoted, numbers as SQL formats them, true
  /// and false as 1 and 0, null as NULL, arrays and objects as JSON text.
  /// </summary>
  public static SqlValue ToSqlText(JsonNode node)
  {
    switch (node?.GetValueKind())
    {
      case null:
      case JsonValueKind.Null:
        return SqlValue.NullOf(SqlType.Text);
      case JsonValueKind.True:
        return SqlValue.Text("1");
      case JsonValueKind.False:
        return SqlValue.Text("0");
      case JsonValueKind.String:
        return SqlValue.Text(node.GetValue<string>());
      case JsonValueKind.Number:
        {
          var raw = Encoding.UTF8.GetString(Write(node));
          if (long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
            return SqlValue.Text(l.ToString(CultureInfo.InvariantCulture));
          if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return SqlValue.Text(SqlValue.Real(d).ToString());
          return SqlValue.Text(raw);
        }
      default:
        return Text(node);
    }
  }

  // For a mixed CASE or COALESCE directly inside a JSON value argument,
  // carry the selected arm's kind with its UTF-8 bytes through sorting and
  // spill. This private representation never becomes a stored column.
  static readonly ScalarFunction TagDocument = CreateTag(JsonArgument.Document);
  static readonly ScalarFunction TagText = CreateTag(JsonArgument.Plain);

  public static ScalarFunction Tag(JsonArgument kind) => kind == JsonArgument.Document ? TagDocument : TagText;

  static ScalarFunction CreateTag(JsonArgument kind) => new()
  {
    Name = kind == JsonArgument.Document ? "$json_document" : "$json_text",
    ArgumentTypes = [SqlType.Text],
    ReturnType = SqlType.Text,
    Invoke = (args, _) =>
    {
      var text = args[0].Span;
      var tagged = new byte[text.Length + 1];
      tagged[0] = (byte)kind;
      text.CopyTo(tagged.AsSpan(1));
      return SqlValue.Text(tagged);
    },
  };

  public static SqlValue Untag(in SqlValue v)
  {
    var bytes = v.Bytes;
    return SqlValue.Text(bytes.Array, bytes.Offset + 1, bytes.Length - 1);
  }

  /// <summary>An SQL value as a JSON node.</summary>
  public static JsonNode FromSql(in SqlValue v, JsonArgument kind)
  {
    if (v.IsNull)
      return null;
    if (kind == JsonArgument.Conditional)
      return FromSql(Untag(v), v.Span[0] == (byte)JsonArgument.Document ? JsonArgument.Document : JsonArgument.Plain);
    switch (v.Type)
    {
      case SqlType.Integer:
        return JsonValue.Create(v.Int64);
      case SqlType.Boolean:
        return JsonValue.Create(v.Int64 != 0);
      case SqlType.Real:
        {
          var d = v.Double;
          if (double.IsNaN(d) || double.IsInfinity(d))
            return null;
          return JsonNode.Parse(Encoding.UTF8.GetBytes(v.ToString()));
        }
      case SqlType.Decimal:
        return JsonNode.Parse(Encoding.UTF8.GetBytes(v.ToString()));
      case SqlType.Blob:
        throw ZoneTreeSqlException.Error("JSON cannot hold BLOB values");
      case SqlType.Text when kind == JsonArgument.Document:
        return Parse(v).Root;
      default:
        return JsonValue.Create(v.Type == SqlType.Text ? Encoding.UTF8.GetString(v.Span) : v.ToString());
    }
  }

  // ───────────────────────────── Paths ─────────────────────────────

  /// <summary>A step of a JSON path: an object key, or an array index.</summary>
  internal readonly record struct Step(string Key, int Index, bool FromEnd, bool Append)
  {
    public bool IsKey => Key != null;
  }

  /// <summary>Parses a path: $, then .key, ."quoted key", [N], [#-N] or [#].</summary>
  public static Step[] ParsePath(string path)
  {
    if (path.Length == 0 || path[0] != '$')
      throw BadPath(path);
    var steps = new List<Step>();
    var i = 1;
    while (i < path.Length)
    {
      if (path[i] == '.')
      {
        ++i;
        string key;
        if (i < path.Length && path[i] == '"')
        {
          var end = path.IndexOf('"', i + 1);
          if (end < 0)
            throw BadPath(path);
          key = path[(i + 1)..end];
          i = end + 1;
        }
        else
        {
          var start = i;
          while (i < path.Length && path[i] != '.' && path[i] != '[')
            ++i;
          if (i == start)
            throw BadPath(path);
          key = path[start..i];
        }
        steps.Add(new Step(key, 0, false, false));
        continue;
      }
      if (path[i] == '[')
      {
        var end = path.IndexOf(']', i);
        if (end < 0)
          throw BadPath(path);
        var inner = path[(i + 1)..end].Trim();
        i = end + 1;
        if (inner == "#")
        {
          steps.Add(new Step(null, 0, false, true));
          continue;
        }
        if (inner.StartsWith('#'))
        {
          var rest = inner[1..].Trim();
          if (!rest.StartsWith('-') || !int.TryParse(rest[1..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var back))
            throw BadPath(path);
          steps.Add(new Step(null, back, true, false));
          continue;
        }
        if (!int.TryParse(inner, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
          throw BadPath(path);
        steps.Add(new Step(null, index, false, false));
        continue;
      }
      throw BadPath(path);
    }
    return [.. steps];
  }

  static ZoneTreeSqlException BadPath(string path) => ZoneTreeSqlException.Error($"bad JSON path: '{path}'");

  /// <summary>The path of an -> or ->> operand: a path, an object key, or an array index (negative from the end).</summary>
  public static Step[] OperatorPath(in SqlValue v)
  {
    if (v.Type is SqlType.Integer)
    {
      var n = v.Int64;
      return n < 0 ? [new Step(null, (int)-n, true, false)] : [new Step(null, (int)n, false, false)];
    }
    var text = v.ToString();
    return text.StartsWith('$') ? ParsePath(text) : [new Step(text, 0, false, false)];
  }

  /// <summary>Follows a path; false when it leads nowhere. The node found may be null for JSON null.</summary>
  public static bool TryFind(JsonNode root, Step[] steps, out JsonNode node)
  {
    node = root;
    foreach (var step in steps)
    {
      if (!TryChild(node, step, out node))
        return false;
    }
    return true;
  }

  static bool TryChild(JsonNode node, in Step step, out JsonNode child)
  {
    child = null;
    if (step.IsKey)
      return node is JsonObject o && o.TryGetPropertyValue(step.Key, out child);
    if (node is not JsonArray a || step.Append)
      return false;
    var index = step.FromEnd ? a.Count - step.Index : step.Index;
    if (index < 0 || index >= a.Count)
      return false;
    child = a[index];
    return true;
  }

  public enum SetMode
  {
    Insert,
    Replace,
    Set,
  }

  /// <summary>
  /// Writes a value at a path, as json_insert, json_replace or json_set do. Missing
  /// objects on the way are created when the value may be inserted. Returns the new root.
  /// </summary>
  public static JsonNode SetPath(JsonNode root, Step[] steps, JsonNode value, SetMode mode)
  {
    if (steps.Length == 0)
      return mode == SetMode.Insert ? root : value;
    var node = root;
    for (var s = 0; s < steps.Length - 1; ++s)
    {
      if (TryChild(node, steps[s], out var child) && child != null)
      {
        node = child;
        continue;
      }
      if (mode == SetMode.Replace || !steps[s].IsKey || node is not JsonObject parent)
        return root;
      var created = new JsonObject();
      parent[steps[s].Key] = created;
      node = created;
    }
    var last = steps[^1];
    if (last.IsKey)
    {
      if (node is not JsonObject o)
        return root;
      var exists = o.ContainsKey(last.Key);
      if (exists ? mode != SetMode.Insert : mode != SetMode.Replace)
        o[last.Key] = value;
      return root;
    }
    if (node is not JsonArray a)
      return root;
    if (last.Append)
    {
      if (mode != SetMode.Replace)
        a.Add(value);
      return root;
    }
    var index = last.FromEnd ? a.Count - last.Index : last.Index;
    if (index >= 0 && index < a.Count)
    {
      if (mode != SetMode.Insert)
        a[index] = value;
    }
    else if (index == a.Count && mode != SetMode.Replace)
      a.Add(value);
    return root;
  }

  /// <summary>Removes the node at a path; null when the path is the root.</summary>
  public static JsonNode RemovePath(JsonNode root, Step[] steps)
  {
    if (steps.Length == 0)
      return null;
    if (!TryFind(root, steps[..^1], out var parent))
      return root;
    var last = steps[^1];
    if (last.IsKey)
      (parent as JsonObject)?.Remove(last.Key);
    else if (parent is JsonArray a && !last.Append)
    {
      var index = last.FromEnd ? a.Count - last.Index : last.Index;
      if (index >= 0 && index < a.Count)
        a.RemoveAt(index);
    }
    return root;
  }

  /// <summary>RFC 7396 merge patch, as json_patch.</summary>
  public static JsonNode Patch(JsonNode target, JsonNode patch)
  {
    if (patch is not JsonObject p)
      return patch?.DeepClone();
    var result = target as JsonObject ?? new JsonObject();
    foreach (var (key, value) in p.ToList())
    {
      if (value == null)
      {
        result.Remove(key);
        continue;
      }
      result.TryGetPropertyValue(key, out var existing);
      var merged = Patch(existing, value);
      result[key] = merged == existing ? existing : merged;
    }
    return result;
  }

  /// <summary>The path text of a step list, as json_each and json_tree report.</summary>
  public static string PathText(IEnumerable<Step> steps)
  {
    var sb = new StringBuilder("$");
    foreach (var s in steps)
    {
      if (s.IsKey)
      {
        if (s.Key.Length > 0 && s.Key.All(c => char.IsLetterOrDigit(c) || c == '_'))
          sb.Append('.').Append(s.Key);
        else
          sb.Append(".\"").Append(s.Key).Append('"');
      }
      else
        sb.Append('[').Append(s.Index).Append(']');
    }
    return sb.ToString();
  }
}

/// <summary>The JSON scalar functions and the -> and ->> operators.</summary>
internal static class JsonFunctions
{
  static SqlType[] Any(int n) => Enumerable.Repeat(SqlType.Null, n).ToArray();

  static ScalarFunction Make(string name, SqlType returns, int arguments, ScalarInvoke invoke, bool propagatesNull = true,
      bool producesJson = false, Func<JsonArgument[], ScalarInvoke> withJsonArguments = null) => new()
      {
        Name = name,
        ReturnType = returns,
        ArgumentTypes = Any(arguments),
        Invoke = invoke,
        PropagatesNull = propagatesNull,
        ProducesJson = producesJson,
        WithJsonArguments = withJsonArguments,
      };

  static string PathText(in SqlValue v) => v.IsNull ? null : v.ToString();

  public static void Register()
  {
    Functions.Register("json", 1, 1, t => Make("json", SqlType.Text, 1, static (a, _) => Json.Text(Json.Parse(a[0]).Root), producesJson: true));
    Functions.Register("json_valid", 1, 2, t => Make("json_valid", SqlType.Integer, t.Length,
        static (a, c) => SqlValue.Integer(a[0].Type != SqlType.Blob && Json.TryParse(Json.TextOf(a[0]), out _, out _) ? 1 : 0)));
    Functions.Register("json_error_position", 1, 1, t => Make("json_error_position", SqlType.Integer, 1,
        static (a, c) => SqlValue.Integer(Json.TryParse(Json.TextOf(a[0]), out _, out var p) ? 0 : p)));
    Functions.Register("json_type", 1, 2, t => Make("json_type", SqlType.Text, t.Length, static (a, _) =>
    {
      var root = Json.Parse(a[0]).Root;
      if (a.Length > 1 && !Json.TryFind(root, Json.ParsePath(PathText(a[1])), out root))
        return SqlValue.NullOf(SqlType.Text);
      return SqlValue.Text(Json.TypeName(root));
    }));
    Functions.Register("json_array_length", 1, 2, t => Make("json_array_length", SqlType.Integer, t.Length, static (a, _) =>
    {
      var root = Json.Parse(a[0]).Root;
      if (a.Length > 1 && !Json.TryFind(root, Json.ParsePath(PathText(a[1])), out root))
        return SqlValue.NullOf(SqlType.Integer);
      return SqlValue.Integer(root is JsonArray array ? array.Count : 0);
    }));
    Functions.Register("json_extract", 2, int.MaxValue, t => Make("json_extract", SqlType.Text, t.Length, static (a, _) =>
    {
      // A NULL document or a NULL path makes the result NULL, as in SQLite.
      foreach (var argument in a)
      {
        if (argument.IsNull)
          return SqlValue.NullOf(SqlType.Text);
      }
      var root = Json.Parse(a[0]).Root;
      if (a.Length == 2)
        return Json.TryFind(root, Json.ParsePath(PathText(a[1])), out var node) ? Json.ToSqlText(node) : SqlValue.NullOf(SqlType.Text);
      var results = new JsonArray();
      for (var i = 1; i < a.Length; ++i)
        results.Add(Json.TryFind(root, Json.ParsePath(PathText(a[i])), out var node) ? node?.DeepClone() : null);
      return Json.Text(results);
    }, propagatesNull: false));
    Functions.Register("->", 2, 2, t => Make("->", SqlType.Text, 2, static (a, _) =>
        Json.TryFind(Json.Parse(a[0]).Root, Json.OperatorPath(a[1]), out var node) ? Json.Text(node) : SqlValue.NullOf(SqlType.Text),
        producesJson: true));
    Functions.Register("->>", 2, 2, t => Make("->>", SqlType.Text, 2, static (a, _) =>
        Json.TryFind(Json.Parse(a[0]).Root, Json.OperatorPath(a[1]), out var node) ? Json.ToSqlText(node) : SqlValue.NullOf(SqlType.Text)));
    Functions.Register("json_quote", 1, 1, t => Make("json_quote", SqlType.Text, 1, Quote([JsonArgument.Plain]), propagatesNull: false, producesJson: true, withJsonArguments: Quote));
    Functions.Register("json_array", 0, int.MaxValue, t => Make("json_array", SqlType.Text, t.Length, Array(new JsonArgument[t.Length]),
        propagatesNull: false, producesJson: true, withJsonArguments: Array));
    Functions.Register("json_object", 0, int.MaxValue, t =>
    {
      if (t.Length % 2 != 0)
        throw ZoneTreeSqlException.Error("json_object() requires an even number of arguments");
      return Make("json_object", SqlType.Text, t.Length, Object(new JsonArgument[t.Length]), propagatesNull: false, producesJson: true, withJsonArguments: Object);
    });
    foreach (var (name, mode) in new[] { ("json_insert", Json.SetMode.Insert), ("json_replace", Json.SetMode.Replace), ("json_set", Json.SetMode.Set) })
    {
      Functions.Register(name, 1, int.MaxValue, t =>
      {
        if (t.Length % 2 != 1)
          throw ZoneTreeSqlException.Error($"{name}() needs an odd number of arguments");
        return Make(name, SqlType.Text, t.Length, Set(mode, new JsonArgument[t.Length]), propagatesNull: false, producesJson: true, withJsonArguments: f => Set(mode, f));
      });
    }
    Functions.Register("json_remove", 1, int.MaxValue, t => Make("json_remove", SqlType.Text, t.Length, static (a, _) =>
    {
      if (a[0].IsNull)
        return SqlValue.NullOf(SqlType.Text);
      var root = Json.Parse(a[0]).Root;
      for (var i = 1; i < a.Length; ++i)
      {
        if (a[i].IsNull)
          return SqlValue.NullOf(SqlType.Text);
        var steps = Json.ParsePath(PathText(a[i]));
        if (steps.Length == 0)
          return SqlValue.NullOf(SqlType.Text);
        root = Json.RemovePath(root, steps);
      }
      return Json.Text(root);
    }, propagatesNull: false, producesJson: true));
    Functions.Register("json_patch", 2, 2, t => Make("json_patch", SqlType.Text, 2,
        static (a, _) => Json.Text(Json.Patch(Json.Parse(a[0]).Root, Json.Parse(a[1]).Root)), producesJson: true));
  }

  static ScalarInvoke Quote(JsonArgument[] json) => (a, _) => Json.Text(Json.FromSql(a[0], json[0]));

  static ScalarInvoke Array(JsonArgument[] json) => (a, _) =>
  {
    var array = new JsonArray();
    for (var i = 0; i < a.Length; ++i)
      array.Add(Json.FromSql(a[i], json[i]));
    return Json.Text(array);
  };

  static ScalarInvoke Object(JsonArgument[] json) => (a, _) =>
  {
    var o = new JsonObject();
    for (var i = 0; i < a.Length; i += 2)
    {
      if (a[i].Type != SqlType.Text || a[i].IsNull)
        throw ZoneTreeSqlException.Error("json_object() labels must be TEXT");
      o[a[i].ToString()] = Json.FromSql(a[i + 1], json[i + 1]);
    }
    return Json.Text(o);
  };

  static ScalarInvoke Set(Json.SetMode mode, JsonArgument[] json) => (a, _) =>
  {
    if (a[0].IsNull)
      return SqlValue.NullOf(SqlType.Text);
    var root = Json.Parse(a[0]).Root;
    for (var i = 1; i + 1 < a.Length; i += 2)
    {
      if (a[i].IsNull)
        return SqlValue.NullOf(SqlType.Text);
      root = Json.SetPath(root, Json.ParsePath(PathText(a[i])), Json.FromSql(a[i + 1], json[i + 1]), mode);
    }
    return Json.Text(root);
  };
}
