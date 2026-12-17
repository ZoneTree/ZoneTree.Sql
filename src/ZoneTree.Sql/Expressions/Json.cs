using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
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

  /// <summary>
  /// An SQL value as JSON text, in UTF-8: the bytes of TEXT and of a BLOB, and the text of another type, as
  /// SQLite reads a number as JSON.
  /// </summary>
  public static ReadOnlySpan<byte> TextOf(in SqlValue value) =>
      value.Type.Physical() == PhysicalType.Bytes ? value.Span : Encoding.UTF8.GetBytes(value.ToString());

  public static JsonElement Parse(in SqlValue text)
  {
    if (text.Type == SqlType.Blob)
      throw ZoneTreeSqlException.Error("JSON cannot hold BLOB values");
    if (!TryParse(TextOf(text), out var root, out _))
      throw ZoneTreeSqlException.Error("malformed JSON");
    return root;
  }

  public static bool TryParse(ReadOnlySpan<byte> text, out JsonElement root, out long errorPosition)
  {
    // JSON text is UTF-8. System.Text.Json reads a string's bytes as UTF-8 only when the string is taken, a
    // value or a key, and fails there: text that is not UTF-8 is malformed from its first byte that is not.
    if (!System.Text.Unicode.Utf8.IsValid(text))
    {
      root = default;
      errorPosition = CharacterPosition(text);
      return false;
    }
    try
    {
      root = JsonElement.Parse(text, DocumentOptions);
      var invalid = InvalidSurrogate(text);
      if (invalid >= 0)
      {
        root = default;
        errorPosition = CharacterPosition(text[..invalid]);
        return false;
      }
      errorPosition = 0;
      return true;
    }
    catch (JsonException e)
    {
      root = default;
      errorPosition = ErrorPosition(text, e);
      return false;
    }
  }

  // JsonElement checks surrogate pairs only when reading a string or property.
  // Check escapes after parsing, when every \u is known to have four hex digits.
  static int InvalidSurrogate(ReadOnlySpan<byte> text)
  {
    for (var i = 0; i < text.Length;)
    {
      var next = text[i..].IndexOf((byte)'\\');
      if (next < 0)
        break;
      i += next;
      if (text[i + 1] != 'u')
      {
        i += 2;
        continue;
      }
      var first = CodeUnit(text[(i + 2)..]);
      if (!char.IsSurrogate(first))
        i += 6;
      else if (text[(i + 6)..].StartsWith("\\u"u8) && char.IsSurrogatePair(first, CodeUnit(text[(i + 8)..])))
        i += 12;
      else
        return i;
    }
    return -1;

    static char CodeUnit(ReadOnlySpan<byte> digits) =>
        (char)ushort.Parse(digits[..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
  }

  /// <summary>The 1-based position after the valid UTF-8 prefix, counting Unicode scalar values.</summary>
  static long CharacterPosition(ReadOnlySpan<byte> text)
  {
    long characters = 0;
    while (Rune.DecodeFromUtf8(text, out _, out var consumed) == OperationStatus.Done)
    {
      ++characters;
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
    return CharacterPosition(text[..bytes]);
  }

  public static SqlValue Text(JsonElement node)
  {
    var buffer = new ArrayBufferWriter<byte>(64);
    using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
      node.WriteTo(writer);
    return SqlValue.Text(buffer.WrittenSpan.ToArray());
  }

  /// <summary>The JSON type name of a node, as json_type returns it.</summary>
  public static string TypeName(JsonElement node)
  {
    switch (node.ValueKind)
    {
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
        return node.GetRawText().AsSpan().IndexOfAny('.', 'e', 'E') >= 0 ? "real" : "integer";
    }
  }

  /// <summary>
  /// A node as an SQL value, in TEXT: strings unquoted, numbers as SQL formats them, true
  /// and false as 1 and 0, null as NULL, arrays and objects as JSON text.
  /// </summary>
  public static SqlValue ToSqlText(JsonElement node)
  {
    switch (node.ValueKind)
    {
      case JsonValueKind.Null:
        return SqlValue.NullOf(SqlType.Text);
      case JsonValueKind.True:
        return SqlValue.Text("1");
      case JsonValueKind.False:
        return SqlValue.Text("0");
      case JsonValueKind.String:
        return SqlValue.Text(node.GetString());
      case JsonValueKind.Number:
        {
          var raw = node.GetRawText();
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

  // Object labels may repeat. Keep members in input order and edit the first match.
  // Read-only paths use JsonElement directly. Edits expand only the containers they visit.
  internal sealed class Node
  {
    readonly JsonElement original;
    readonly string text;
    readonly long integer;
    readonly JsonValueKind kind;
    List<(string Key, Node Value)> children;

    public Node(JsonElement original)
    {
      this.original = original;
      kind = original.ValueKind;
    }

    public Node(long integer) => this.integer = integer;

    public Node(string text) => this.text = text;

    public static readonly Node Null = new(JsonElement.Parse("null"u8));
    public static readonly Node True = new(JsonElement.Parse("true"u8));
    public static readonly Node False = new(JsonElement.Parse("false"u8));

    public Node(bool isObject)
    {
      kind = isObject ? JsonValueKind.Object : JsonValueKind.Array;
      children = [];
    }

    public bool IsObject => kind == JsonValueKind.Object;

    // Plain text is decoded to a string. Estimate the storage of a parsed
    // document by its input bytes without serializing the element again.
    public long PayloadBytes(in SqlValue source) => text != null ? 2L * text.Length
        : source.Type == SqlType.Text && !source.IsNull ? source.Span.Length : 0;

    public List<(string Key, Node Value)> Children
    {
      get
      {
        if (children != null)
          return children;
        if (IsObject)
        {
          children = new(original.GetPropertyCount());
          foreach (var member in original.EnumerateObject())
            children.Add((member.Name, new Node(member.Value)));
        }
        else if (kind == JsonValueKind.Array)
        {
          children = new(original.GetArrayLength());
          foreach (var item in original.EnumerateArray())
            children.Add((null, new Node(item)));
        }
        return children;
      }
    }

    // Count denotes an insertable slot. A negative result means the step cannot be taken.
    public int Position(in Step step)
    {
      if (step.IsKey != IsObject || Children == null)
        return -1;
      if (step.IsKey)
      {
        for (var i = 0; i < children.Count; ++i)
          if (children[i].Key == step.Key)
            return i;
        return children.Count;
      }
      var index = step.Offset(children.Count);
      return index <= children.Count ? index : -1;
    }

    public SqlValue Text()
    {
      var buffer = new ArrayBufferWriter<byte>(64);
      using var writer = new Utf8JsonWriter(buffer, WriterOptions);
      try
      {
        WriteTo(writer);
      }
      catch (InvalidOperationException) when (writer.CurrentDepth >= DocumentOptions.MaxDepth)
      {
        throw ZoneTreeSqlException.Error("JSON exceeds the maximum nesting depth");
      }
      writer.Flush();
      return SqlValue.Text(buffer.WrittenSpan.ToArray());
    }

    void WriteTo(Utf8JsonWriter writer)
    {
      if (children == null)
      {
        if (original.ValueKind != JsonValueKind.Undefined)
          original.WriteTo(writer);
        else if (text != null)
          writer.WriteStringValue(text);
        else
          writer.WriteNumberValue(integer);
        return;
      }
      Parsing.SqlDepth.EnsureStack();
      if (IsObject)
        writer.WriteStartObject();
      else
        writer.WriteStartArray();
      foreach (var (key, value) in children)
      {
        if (IsObject)
          writer.WritePropertyName(key);
        value.WriteTo(writer);
      }
      if (IsObject)
        writer.WriteEndObject();
      else
        writer.WriteEndArray();
    }
  }

  /// <summary>An SQL value as a JSON node.</summary>
  public static Node FromSql(in SqlValue v, JsonArgument kind)
  {
    if (v.IsNull)
      return Node.Null;
    if (kind == JsonArgument.Conditional)
      return FromSql(Untag(v), v.Span[0] == (byte)JsonArgument.Document ? JsonArgument.Document : JsonArgument.Plain);
    return v.Type switch
    {
      SqlType.Integer => new Node(v.Int64),
      SqlType.Boolean => v.Int64 != 0 ? Node.True : Node.False,
      SqlType.Real when !double.IsFinite(v.Double) => Node.Null,
      SqlType.Real or SqlType.Decimal => new Node(JsonElement.Parse(v.ToString())),
      SqlType.Blob => throw ZoneTreeSqlException.Error("JSON cannot hold BLOB values"),
      SqlType.Text when kind == JsonArgument.Document => new Node(Parse(v)),
      _ => new Node(v.Type == SqlType.Text ? Encoding.UTF8.GetString(v.Span) : v.ToString()),
    };
  }

  // ───────────────────────────── Paths ─────────────────────────────

  /// <summary>A step of a JSON path: an object key, or an array index.</summary>
  internal readonly record struct Step(string Key, int Index, bool FromEnd, bool Append)
  {
    public bool IsKey => Key != null;

    public int Offset(int count) => Append ? count : FromEnd ? count - Index : Index;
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
          var end = i + 1;
          while (end < path.Length && path[end] != '"')
          {
            if (path[end] == '\\')
              ++end;
            ++end;
          }
          if (end >= path.Length)
            throw BadPath(path);
          try
          {
            key = JsonElement.Parse(path.AsSpan(i, end - i + 1)).GetString();
          }
          catch (Exception e) when (e is JsonException or InvalidOperationException)
          {
            throw BadPath(path);
          }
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
        var inner = path.AsSpan(i + 1, end - i - 1).Trim();
        i = end + 1;
        if (inner.SequenceEqual("#"))
        {
          steps.Add(new Step(null, 0, false, true));
          continue;
        }
        if (inner.StartsWith("#", StringComparison.Ordinal))
        {
          var rest = inner[1..].Trim();
          if (rest.IsEmpty || rest[0] != '-')
            throw BadPath(path);
          steps.Add(new Step(null, ArrayIndex(rest[1..].Trim(), path), true, false));
          continue;
        }
        steps.Add(new Step(null, ArrayIndex(inner, path), false, false));
        continue;
      }
      throw BadPath(path);
    }
    return [.. steps];
  }

  // A sequence of digits is valid even when it exceeds every possible
  // array length. Saturate without wrapping, still validating every digit.
  static int ArrayIndex(ReadOnlySpan<char> digits, string path)
  {
    if (digits.IsEmpty)
      throw BadPath(path);
    var index = 0;
    foreach (var c in digits)
    {
      if (!char.IsAsciiDigit(c))
        throw BadPath(path);
      index = (int)Math.Min(int.MaxValue, index * 10L + (c - '0'));
    }
    return index;
  }

  static ZoneTreeSqlException BadPath(string path) => ZoneTreeSqlException.Error($"bad JSON path: '{path}'");

  /// <summary>The path of an -> or ->> operand: a path, an object key, or an array index (negative from the end).</summary>
  public static Step[] OperatorPath(in SqlValue v)
  {
    if (v.Type is SqlType.Integer)
    {
      var n = v.Int64;
      if (n is > int.MaxValue or < -int.MaxValue)
        return [new Step(null, int.MaxValue, false, false)];
      return n < 0 ? [new Step(null, (int)-n, true, false)] : [new Step(null, (int)n, false, false)];
    }
    var text = v.ToString();
    return text.StartsWith('$') ? ParsePath(text) : [new Step(text, 0, false, false)];
  }

  /// <summary>A missing path is distinct from a JSON null.</summary>
  public static bool TryFind(JsonElement root, Step[] steps, out JsonElement node)
  {
    node = root;
    foreach (var step in steps)
    {
      if (!TryChild(node, step, out node))
        return false;
    }
    return true;
  }

  static bool TryChild(JsonElement node, in Step step, out JsonElement child)
  {
    if (step.IsKey && node.ValueKind == JsonValueKind.Object)
    {
      // TryGetProperty selects the last duplicate. SQL paths select the first.
      foreach (var property in node.EnumerateObject())
        if (property.NameEquals(step.Key))
        {
          child = property.Value;
          return true;
        }
    }
    else if (!step.IsKey && node.ValueKind == JsonValueKind.Array)
    {
      var count = node.GetArrayLength();
      var index = step.Offset(count);
      if ((uint)index < (uint)count)
      {
        child = node[index];
        return true;
      }
    }
    child = default;
    return false;
  }

  public enum SetMode
  {
    Insert,
    Replace,
    Set,
  }

  /// <summary>Apply a path edit without leaving partial containers on an unreachable path.</summary>
  public static Node SetPath(Node root, Step[] steps, Node value, SetMode mode)
  {
    if (steps.Length == 0)
      return mode == SetMode.Insert ? root : value;
    var node = root;
    for (var i = 0; i < steps.Length; ++i)
    {
      var pos = node.Position(steps[i]);
      if (pos < 0)
        return root;
      var children = node.Children;
      if (pos == children.Count)
      {
        if (mode == SetMode.Replace)
          return root;
        // A new array can only start at index zero. Build the suffix off-tree
        // so an invalid index cannot change the original document.
        for (var j = steps.Length - 1; j > i; --j)
        {
          var step = steps[j];
          if (!step.IsKey && step.Offset(0) != 0)
            return root;
          var parent = new Node(step.IsKey);
          parent.Children.Add((step.Key, value));
          value = parent;
        }
        children.Add((steps[i].Key, value));
        return root;
      }
      if (i == steps.Length - 1 && mode != SetMode.Insert)
        children[pos] = (steps[i].Key, value);
      node = children[pos].Value;
    }
    return root;
  }

  public static void RemovePath(Node root, Step[] steps)
  {
    var node = root;
    for (var i = 0; i < steps.Length; ++i)
    {
      var pos = node.Position(steps[i]);
      if (pos < 0 || pos == node.Children.Count)
        return;
      if (i == steps.Length - 1)
      {
        node.Children.RemoveAt(pos);
        return;
      }
      node = node.Children[pos].Value;
    }
  }

  /// <summary>RFC 7396 merge patch, as json_patch.</summary>
  public static Node Patch(Node target, JsonElement patch)
  {
    if (patch.ValueKind != JsonValueKind.Object)
      return new Node(patch);
    Parsing.SqlDepth.EnsureStack();
    var result = target?.IsObject == true ? target : new Node(isObject: true);
    var members = result.Children;
    foreach (var property in patch.EnumerateObject())
    {
      var key = property.Name;
      var pos = result.Position(new Step(key, 0, false, false));
      if (property.Value.ValueKind == JsonValueKind.Null)
      {
        if (pos < members.Count)
          members.RemoveAt(pos);
      }
      else if (pos == members.Count)
        members.Add((key, Patch(null, property.Value)));
      else
        members[pos] = (key, Patch(members[pos].Value, property.Value));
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
          sb.Append(".\"").Append(JsonEncodedText.Encode(s.Key, WriterOptions.Encoder)).Append('"');
      }
      else if (s.Append)
        sb.Append("[#]");
      else
        sb.Append(s.FromEnd ? "[#-" : "[").Append(s.Index).Append(']');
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
    Functions.Register("json", 1, 1, t => Make("json", SqlType.Text, 1, static (a, _) => Json.Text(Json.Parse(a[0])), producesJson: true));
    Functions.Register("json_valid", 1, 2, t => Make("json_valid", SqlType.Integer, t.Length,
        static (a, c) =>
        {
          var flags = 1L;
          if (a.Length == 2)
          {
            if (a[1].IsNull || a[1].Type != SqlType.Integer || a[1].Int64 is < 1 or > 15)
              throw ZoneTreeSqlException.Error("json_valid() flags must be an integer between 1 and 15");
            flags = a[1].Int64;
          }
          if (a[0].IsNull)
            return SqlValue.NullOf(SqlType.Integer);
          if (a[0].Type == SqlType.Blob)
          {
            if ((flags & 12) != 0)
              throw ZoneTreeSqlException.Error("json_valid() does not support SQLite JSONB");
            return SqlValue.Integer(0);
          }
          if ((flags & 2) != 0)
            throw ZoneTreeSqlException.Error("json_valid() does not support JSON5");
          return SqlValue.Integer((flags & 1) != 0 && Json.TryParse(Json.TextOf(a[0]), out _, out _) ? 1 : 0);
        }, propagatesNull: false));
    Functions.Register("json_error_position", 1, 1, t => Make("json_error_position", SqlType.Integer, 1,
        static (a, c) => SqlValue.Integer(Json.TryParse(Json.TextOf(a[0]), out _, out var p) ? 0 : p)));
    Functions.Register("json_type", 1, 2, t => Make("json_type", SqlType.Text, t.Length, static (a, _) =>
    {
      var root = Json.Parse(a[0]);
      if (a.Length > 1 && !Json.TryFind(root, Json.ParsePath(PathText(a[1])), out root))
        return SqlValue.NullOf(SqlType.Text);
      return SqlValue.Text(Json.TypeName(root));
    }));
    Functions.Register("json_array_length", 1, 2, t => Make("json_array_length", SqlType.Integer, t.Length, static (a, _) =>
    {
      var root = Json.Parse(a[0]);
      if (a.Length > 1 && !Json.TryFind(root, Json.ParsePath(PathText(a[1])), out root))
        return SqlValue.NullOf(SqlType.Integer);
      return SqlValue.Integer(root.ValueKind == JsonValueKind.Array ? root.GetArrayLength() : 0);
    }));
    Functions.Register("json_extract", 2, int.MaxValue, t => Make("json_extract", SqlType.Text, t.Length, static (a, _) =>
    {
      // A NULL document or a NULL path makes the result NULL, as in SQLite.
      foreach (var argument in a)
      {
        if (argument.IsNull)
          return SqlValue.NullOf(SqlType.Text);
      }
      var root = Json.Parse(a[0]);
      if (a.Length == 2)
        return Json.TryFind(root, Json.ParsePath(PathText(a[1])), out var node) ? Json.ToSqlText(node) : SqlValue.NullOf(SqlType.Text);
      var results = new Json.Node(isObject: false);
      for (var i = 1; i < a.Length; ++i)
      {
        var found = Json.TryFind(root, Json.ParsePath(PathText(a[i])), out var node);
        results.Children.Add((null, found ? new Json.Node(node) : Json.Node.Null));
      }
      return results.Text();
    }, propagatesNull: false, producesJson: t.Length > 2));
    Functions.Register("->", 2, 2, t => Make("->", SqlType.Text, 2, static (a, _) =>
        Json.TryFind(Json.Parse(a[0]), Json.OperatorPath(a[1]), out var node) ? Json.Text(node) : SqlValue.NullOf(SqlType.Text),
        producesJson: true));
    Functions.Register("->>", 2, 2, t => Make("->>", SqlType.Text, 2, static (a, _) =>
        Json.TryFind(Json.Parse(a[0]), Json.OperatorPath(a[1]), out var node) ? Json.ToSqlText(node) : SqlValue.NullOf(SqlType.Text)));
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
      var root = new Json.Node(Json.Parse(a[0]));
      for (var i = 1; i < a.Length; ++i)
      {
        if (a[i].IsNull)
          return SqlValue.NullOf(SqlType.Text);
        var steps = Json.ParsePath(PathText(a[i]));
        if (steps.Length == 0)
          return SqlValue.NullOf(SqlType.Text);
        Json.RemovePath(root, steps);
      }
      return root.Text();
    }, propagatesNull: false, producesJson: true));
    Functions.Register("json_patch", 2, 2, t => Make("json_patch", SqlType.Text, 2,
        static (a, _) => Json.Patch(new Json.Node(Json.Parse(a[0])), Json.Parse(a[1])).Text(), producesJson: true));
  }

  static ScalarInvoke Quote(JsonArgument[] json) => (a, _) => Json.FromSql(a[0], json[0]).Text();

  static ScalarInvoke Array(JsonArgument[] json) => (a, _) =>
  {
    var array = new Json.Node(isObject: false);
    for (var i = 0; i < a.Length; ++i)
      array.Children.Add((null, Json.FromSql(a[i], json[i])));
    return array.Text();
  };

  static ScalarInvoke Object(JsonArgument[] json) => (a, _) =>
  {
    var o = new Json.Node(isObject: true);
    for (var i = 0; i < a.Length; i += 2)
    {
      if (a[i].Type != SqlType.Text || a[i].IsNull)
        throw ZoneTreeSqlException.Error("json_object() labels must be TEXT");
      o.Children.Add((a[i].ToString(), Json.FromSql(a[i + 1], json[i + 1])));
    }
    return o.Text();
  };

  static ScalarInvoke Set(Json.SetMode mode, JsonArgument[] json) => (a, _) =>
  {
    if (a[0].IsNull)
      return SqlValue.NullOf(SqlType.Text);
    var root = new Json.Node(Json.Parse(a[0]));
    for (var i = 1; i + 1 < a.Length; i += 2)
    {
      if (a[i].IsNull)
        return SqlValue.NullOf(SqlType.Text);
      root = Json.SetPath(root, Json.ParsePath(PathText(a[i])), Json.FromSql(a[i + 1], json[i + 1]), mode);
    }
    return root.Text();
  };
}
