using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

// Only the session thread executes statements. Workers read literals into separate
// buffers using the column types of one prepared INSERT.
internal sealed class InsertBatch : IDisposable
{
  public struct Row
  {
    public ReadOnlyMemory<char> Text;
    string sql;
    // The full parser and error reporting need owned text. Literal rows use the slice.
    public string Sql => sql ??= Text.ToString();
    public SqlValue[] Parameters;
    public InsertStatement Syntax;
  }

  const int Capacity = 256;
  const int MinimumParallelRows = 32;
  const int MaxBatchChars = 256 * 1024;
  static readonly UTF8Encoding StrictUtf8 = new(false, true);

  public readonly Row[] Rows = new Row[Capacity];
  readonly SqlValue[][] buffers = new SqlValue[Capacity][];
  readonly List<Token>[] tokens = new List<Token>[Math.Min(4, Environment.ProcessorCount)];
  readonly List<Token> prefixTokens = [];
  public int Count;
  int chars;
  char[] textBuffer;

  ZoneTreeSqlStatement template;
  string templatePrefix;
  SqlType[] templateTypes;

  public void Dispose() => EndRun();

  // A command between runs can change the schema, transaction or session.
  public void EndRun()
  {
    template?.Dispose();
    template = null;
    templatePrefix = null;
    templateTypes = null;
  }

  static bool CanFallBack(Exception e) => e is ZoneTreeSqlException or IOException or UnauthorizedAccessException
      or FormatException or NotSupportedException or InvalidOperationException or ArgumentException or OverflowException;

  public bool Full => Count == Rows.Length || chars >= MaxBatchChars;

  // The reader can reuse its input as soon as Add returns. Earlier slices keep
  // their original array alive through Clear, even if the buffer grows mid-batch.
  Memory<char> Reserve(int length)
  {
    var required = chars + length;
    if (textBuffer == null || textBuffer.Length < required)
      textBuffer = new char[Math.Max(32 * 1024, (int)BitOperations.RoundUpToPowerOf2((uint)required))];
    return textBuffer.AsMemory(chars, length);
  }

  public void Add(string sql)
  {
    Rows[Count++].Text = sql.AsMemory();
    chars += sql.Length;
  }

  public void Add(ReadOnlyMemory<char> sql)
  {
    // ScriptFile already owns a string for a line longer than its read buffer.
    if (sql.Length > MaxBatchChars - chars || MemoryMarshal.TryGetString(sql, out _, out _, out _))
    {
      Add(sql.ToString());
      return;
    }
    var text = Reserve(sql.Length);
    sql.CopyTo(text);
    Rows[Count++].Text = text;
    chars += sql.Length;
  }

  public void AddUtf8(ReadOnlySpan<byte> sql)
  {
    if (sql.Length > MaxBatchChars - chars)
    {
      Add(StrictUtf8.GetString(sql));
      return;
    }
    // UTF-8 needs at most one UTF-16 code unit per byte.
    var text = Reserve(sql.Length);
    var length = StrictUtf8.GetChars(sql, text.Span);
    Rows[Count++].Text = text[..length];
    chars += length;
  }

  public void Clear()
  {
    for (var i = 0; i < Count; ++i)
      if (buffers[i] != null)
        Array.Clear(buffers[i]);
    Array.Clear(Rows, 0, Count);
    Count = chars = 0;
  }

  // The first row establishes the target and column order. Its expressions need
  // not be literals (a leading sign is a unary expression). Check each row below.
  ZoneTreeSqlStatement Prepare(ZoneTreeSqlSession session, out string prefix, out SqlType[] types)
  {
    prefix = null;
    types = null;
    if (Count < MinimumParallelRows)
      return null;
    ZoneTreeSqlStatement statement = null;
    try
    {
      var sql = Rows[0].Sql;
      Lexer.Tokenize(sql, prefixTokens);
      var insert = Rows[0].Syntax = new Parser(sql, prefixTokens).ParseOne() as InsertStatement;
      if (insert is not { IsSimpleValuesRow: true })
        return null;
      var row = insert.Values[0];
      var head = sql.AsSpan(0, row[0].Start).TrimEnd();
      if (!head.EndsWith("("))
        return null;
      var start = head.ToString();
      statement = session.Prepare(start + string.Join(',', Enumerable.Repeat("?", row.Count)) + ")");
      if (statement.Syntax is not InsertStatement { Values: [var parameters] } ||
          statement.ParameterCount != row.Count || !parameters.TrueForAll(static p => p is ParameterExpr))
      {
        statement.Dispose();
        return null;
      }
      var parameterTypes = statement.InsertParameterTypes();
      var first = 0;
      while (prefixTokens[first].Start < start.Length)
        ++first;
      if (TryReadRow(0, CollectionsMarshal.AsSpan(prefixTokens)[first..], parameterTypes))
        Rows[0].Parameters = buffers[0];
      prefixTokens.RemoveRange(first, prefixTokens.Count - first);
      types = parameterTypes;
      prefix = start;
      return statement;
    }
    catch (Exception e) when (CanFallBack(e))
    {
      statement?.Dispose();
      return null; // Report errors against the original SQL in file order.
    }
  }

  SqlValue[] Buffer(int i, int width)
  {
    if (buffers[i]?.Length != width)
      buffers[i] = new SqlValue[width];
    return buffers[i];
  }

  bool TryReadRow(int index, ReadOnlySpan<Token> tokens, SqlType[] types)
  {
    var sql = Rows[index].Text.Span;
    // Each value is one token, optionally preceded by a sign. The last three
    // tokens are the closing parenthesis, semicolon and end of input.
    if (types.Length == 0 || tokens.Length < 2 * types.Length + 2 || tokens[^3].Kind != TokenKind.RightParen ||
        tokens[^2].Kind != TokenKind.Semicolon)
      return false;
    var buffer = Buffer(index, types.Length);
    var position = 0;
    for (var i = 0; i < types.Length; ++i)
    {
      if (i > 0 && tokens[position++].Kind != TokenKind.Comma)
        return false;
      var token = tokens[position++];
      var negative = token.Kind == TokenKind.Minus;
      if (negative || token.Kind == TokenKind.Plus)
      {
        token = tokens[position++];
        if (token.Kind is not (TokenKind.Integer or TokenKind.Real))
          return false;
      }
      if (!Binder.TryBindToken(sql, token, types[i], negative, out buffer[i]))
        return false;
    }
    return position == tokens.Length - 3;
  }

  void Parse(InsertStatement target, string prefix, SqlType[] types, int degree)
  {
    if (Count < MinimumParallelRows)
      return;
    var workers = Math.Min(tokens.Length, degree);
    Parallel.For(0, workers, worker =>
    {
      var scratch = tokens[worker] ??= [];
      var end = Count * (worker + 1) / workers;
      for (var i = Count * worker / workers; i < end; i++)
      {
        ref var row = ref Rows[i];
        try
        {
          if (row.Parameters != null)
            continue;
          if (row.Syntax == null)
          {
            if (prefix != null && row.Text.Span.StartsWith(prefix, StringComparison.Ordinal))
            {
              Lexer.Tokenize(row.Text.Span, scratch, prefix.Length);
              if (TryReadRow(i, CollectionsMarshal.AsSpan(scratch), types))
              {
                row.Parameters = buffers[i];
                continue;
              }
              // The prefix is identical, so all token offsets still refer to this SQL.
              scratch.InsertRange(0, prefixTokens);
              row.Syntax = new Parser(row.Sql, scratch).ParseOne() as InsertStatement;
            }
            else
              row.Syntax = SqlParser.ParseOne(row.Sql) as InsertStatement;
          }
          if (row.Syntax is not { } insert)
            continue;
          if (!insert.IsLiteralRow)
          {
            // This syntax belongs to one row and cannot hit the session's identity cache.
            insert.SkipSessionCache = true;
            continue;
          }
          if (target == null || !insert.SameTarget(target) || insert.Values[0].Count != types.Length)
            continue;
          // Same target with different spacing or more complex literals (e.g. blobs).
          var values = Buffer(i, types.Length);
          for (var j = 0; j < types.Length; j++)
            values[j] = Binder.BindConstant((LiteralExpr)insert.Values[0][j], types[j]).Value;
          row.Parameters = values;
        }
        catch (Exception e) when (CanFallBack(e))
        {
          // Let the normal statement path report the error in file order, respecting --bail.
        }
      }
    });
  }

  // Consecutive INSERTs in a single transaction can share a template across
  // batches. Every row still has to match the prefix or parsed target.
  public ZoneTreeSqlStatement PrepareStreamBatch(ZoneTreeSqlSession session)
  {
    if (template == null || !Rows[0].Text.Span.StartsWith(templatePrefix, StringComparison.Ordinal))
    {
      EndRun();
      template = Prepare(session, out templatePrefix, out templateTypes);
    }
    Parse((InsertStatement)template?.Syntax, templatePrefix, templateTypes, session.MaxDegreeOfParallelism);
    return template;
  }

  public bool TryBind(int index, ZoneTreeSqlStatement statement)
  {
    var parameters = Rows[index].Parameters;
    if (parameters == null)
      return false;
    for (var j = 0; j < parameters.Length; ++j)
      statement.Bind(j + 1, parameters[j]);
    return true;
  }
}
