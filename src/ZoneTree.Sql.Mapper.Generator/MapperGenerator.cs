#nullable enable
using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace ZoneTree.Sql.Mapper.Generator;

[Generator(LanguageNames.CSharp)]
public sealed class MapperGenerator : IIncrementalGenerator
{
  static readonly string[] Queries = { "Query", "QuerySingle", "QuerySingleOrDefault", "QueryFirst", "QueryFirstOrDefault" };

  public void Initialize(IncrementalGeneratorInitializationContext context)
  {
    var sites = context.SyntaxProvider.CreateSyntaxProvider(
      static (node, _) => node is GenericNameSyntax name && IsQuery(name.Identifier.ValueText)
        || node is IdentifierNameSyntax { Identifier.ValueText: "QueryInto" or "QueryIntoAsync" or
          "ExecuteCommand" or "ExecuteCommandAsync" or "ExecuteMany" or "ExecuteManyAsync" },
      static (ctx, token) => CallSite.Analyze(ctx, token)).Where(static site => site != null);

    // Keep the extension methods available to IntelliSense even before the first query is typed.
    var hasClient = context.CompilationProvider.Select(static (c, _) =>
      c.GetTypeByMetadataName("ZoneTree.Sql.Client.ZoneTreeSqlClientSession") != null);
    context.RegisterSourceOutput(sites.Collect().Combine(hasClient), static (ctx, input) =>
    {
      var (calls, client) = input;
      foreach (var call in calls)
        foreach (var diagnostic in call!.Diagnostics) ctx.ReportDiagnostic(diagnostic);
      Emit(ctx, calls, server: false);
      if (client) Emit(ctx, calls, server: true);
    });
  }

  static bool IsQuery(string name)
  {
    if (name.EndsWith("Async", StringComparison.Ordinal)) name = name.Substring(0, name.Length - 5);
    return name is "Stream" or "QueryInto" or "ExecuteMany" or "QueryMultiple" || Array.IndexOf(Queries, name) >= 0;
  }

  static readonly SymbolDisplayFormat annotated = SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
    SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

  // Keep the CLR identity for typeof and dispatch. Public-facing parameters also
  // need the caller's nested nullable annotations, including tuple elements.
  internal static string TypeName(ITypeSymbol symbol, bool nullable = false) =>
    symbol is INamedTypeSymbol { IsTupleType: true } tuple
      ? "(" + string.Join(", ", tuple.TupleElements.Select(e => TypeName(e.Type, nullable))) + ")"
      : symbol.ToDisplayString(nullable ? annotated : SymbolDisplayFormat.FullyQualifiedFormat);

  static string Template(string name)
  {
    using var stream = typeof(MapperGenerator).Assembly.GetManifestResourceStream(name)!;
    using var template = new StreamReader(stream);
    return template.ReadToEnd();
  }

  static void Emit(SourceProductionContext context, ImmutableArray<CallSite?> calls, bool server)
  {
    var models = new SortedDictionary<string, string>(StringComparer.Ordinal);
    var inputs = new SortedDictionary<string, Parameters>(StringComparer.Ordinal);
    var signatures = new Dictionary<(string Method, int Arity, string Type), string?>();
    var overloads = new SortedSet<string>(StringComparer.Ordinal);
    var arities = new SortedSet<int> { 2 };
    foreach (var call in calls)
    {
      if (call!.Server != server) continue;
      foreach (var reader in call.Readers)
      {
        // Nullable reference annotations are erased by typeof(T). Never let
        // source order silently decide whether a tuple accepts NULL.
        if (models.TryGetValue(reader.Type, out var previous) && previous != reader.Reader)
          context.ReportDiagnostic(Diagnostic.Create(CallSite.InvalidResult, reader.Location, reader.Type,
            "use consistent nullability for this result type, or use distinct records"));
        else models[reader.Type] = reader.Reader;
      }
      if (call.Method is "QueryMultiple" or "QueryMultipleAsync" && call.Arity >= 2)
        arities.Add(call.Arity);
      if (call.Positional != null) overloads.Add(call.Positional);
      if (call.Input == null) continue;
      inputs[call.Input.Type] = call.Input;
      if (call.Method is "ExecuteMany" or "ExecuteManyAsync") continue;
      var key = (call.Method, call.Arity, call.Input.Type);
      var signature = call.Input.Signature;
      signatures[key] = signatures.TryGetValue(key, out var prior) && prior != signature ? null : signature;
    }
    foreach (var entry in signatures)
    {
      // C# cannot overload on nullability. If both annotations occur for one CLR
      // type, leave just that parameter oblivious so either can bind without a warning.
      var (method, arity, type) = entry.Key;
      var signature = entry.Value ?? $"\n#nullable disable annotations\n{type}\n#nullable enable annotations\n";
      overloads.Add(InputOverload(method, arity, signature));
    }

    var code = new StringBuilder();
    code.AppendLine(Template("Commands.cs"));
    code.AppendLine(Template("Multiple.cs"));
    foreach (var arity in arities) Multiple(code, arity);
    foreach (var overload in overloads) code.AppendLine(overload);
    code.AppendLine("  static Inputs<T> CreateInputs<T>(string sql)");
    code.AppendLine("  {");
    int binder = 0;
    foreach (var input in inputs.Keys)
      code.AppendLine($"    if (typeof(T) == typeof({input})) return (Inputs<T>)(object)new Parameters{binder++}(sql);");
    code.AppendLine("    throw new NotSupportedException(\"Call the mapper extension with a concrete parameter type.\");");
    code.AppendLine("  }");
    binder = 0;
    foreach (var input in inputs.Values) input.Emit(code, binder++);

    foreach (var query in Queries)
    {
      AppendOverloads(code, query, async: false);
      AppendOverloads(code, query, async: true);
    }
    code.AppendLine("  static Rows<T> Create<T>()");
    code.AppendLine("  {");
    int id = 0;
    foreach (var entry in models)
    {
      // The exact type test makes this a reference cast of the cached query executor.
      // No value or row is ever passed as object.
      code.AppendLine($"    if (typeof(T) == typeof({entry.Key})) return (Rows<T>)(object)new Rows<{entry.Key}, Reader{id++}>();");
    }
    code.AppendLine("    throw new NotSupportedException(\"Call the mapper extension with a concrete result type.\");");
    code.AppendLine("  }");
    id = 0;
    foreach (var entry in models)
    {
      code.AppendLine();
      code.AppendLine($"  record struct Reader{id++} : IReader<{entry.Key}>");
      code.AppendLine("  {");
      code.Append(entry.Value);
      code.AppendLine("  }");
    }
    var source = (server ? "#define MAPPER_SERVER\n" : "#undef MAPPER_SERVER\n") +
      Template("Queries.cs").Replace("  // Generated methods and row readers", code.ToString());
    context.AddSource(server ? "ServerQueries.g.cs" : "EmbeddedQueries.g.cs", SourceText.From(source, Encoding.UTF8));
  }

  static (string Args, string Result) MultipleTypes(int count)
  {
    var types = Enumerable.Range(1, count).Select(i => "T" + i);
    return ("<" + string.Join(", ", types) + ">", "(" + string.Join(", ", types.Select(t => $"List<{t}>")) + ")");
  }

  static void Multiple(StringBuilder code, int count)
  {
    var (args, result) = MultipleTypes(count);
    code.AppendLine($"  internal static {result} QueryMultiple{args}(this Session session, string sql, params SqlArg[] args)");
    code.AppendLine($"    => Wait(QueryMultipleAsync{args}(session, sql, default, args));");
    code.AppendLine($"  internal static ValueTask<{result}> QueryMultipleAsync{args}(this Session session, string sql, params SqlArg[] args)");
    code.AppendLine($"    => QueryMultipleAsync{args}(session, sql, default, args);");
    code.AppendLine("  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]");
    code.AppendLine(TokenPriority);
    code.AppendLine($"  internal static async ValueTask<{result}> QueryMultipleAsync{args}(this Session session, string sql, CancellationToken cancellationToken, params SqlArg[] args)");
    code.AppendLine("  {");
    code.AppendLine("    cancellationToken.ThrowIfCancellationRequested();");
    code.AppendLine($"    var batch = new Multiple(session, sql, {count}, args);");
    code.AppendLine("    try");
    code.AppendLine("    {");
    for (int i = 1; i <= count; ++i)
      code.AppendLine($"      var rows{i} = await batch.ReadAsync<T{i}>({i - 1}, cancellationToken).ConfigureAwait(false);");
    code.AppendLine($"      return ({string.Join(", ", Enumerable.Range(1, count).Select(i => "rows" + i))});");
    code.AppendLine("    }");
    code.AppendLine("    finally { await batch.CloseAsync().ConfigureAwait(false); }");
    code.AppendLine("  }");
  }

  // Prefer the cancellation overload for a bare default, even if another call
  // in the project generated an overload with a SqlArg in the same position.
  const string TokenPriority = "  [OverloadResolutionPriority(1)]";

  internal static string PositionalOverload(string method, int arity, bool withToken, int count,
    Dictionary<int, (string Type, string Value)> converted)
  {
    bool async = method.EndsWith("Async", StringComparison.Ordinal);
    string name = async ? method.Substring(0, method.Length - 5) : method;
    string args = name == "ExecuteCommand" ? "" : "<T>";
    string result = name switch
    {
      "ExecuteCommand" => "long",
      "Query" or "QueryInto" => "List<T>",
      "QuerySingleOrDefault" or "QueryFirstOrDefault" => "T?",
      _ => "T"
    };
    if (name == "QueryMultiple") (args, result) = MultipleTypes(arity);
    if (async) result = $"ValueTask<{result}>";
    var signature = new StringBuilder();
    if (withToken) signature.AppendLine(TokenPriority);
    signature.Append($"  internal static {result} {method}{args}(this Session session, string sql");
    var call = new StringBuilder($"    => {method}{args}(session, sql");
    if (name == "QueryInto")
    {
      signature.Append(", List<T> destination");
      call.Append(", destination");
    }
    if (withToken)
    {
      signature.Append(", CancellationToken cancellationToken");
      call.Append(", cancellationToken");
    }
    call.Append(name == "QueryMultiple" ? ", (SqlArg[])[" : ", (ReadOnlySpan<SqlArg>)[");
    for (int i = 0; i < count; ++i)
    {
      string parameter = count == 1 ? "parameters" : "arg" + i;
      if (!converted.TryGetValue(i, out var item)) item = ("SqlArg", parameter);
      signature.Append($", {item.Type} {parameter}");
      if (i != 0) call.Append(", ");
      call.Append(item.Value);
    }
    return signature.AppendLine(")").Append(call).AppendLine("]);").ToString();
  }

  static string InputOverload(string method, int arity, string input)
  {
    var code = new StringBuilder();
    bool async = method.EndsWith("Async", StringComparison.Ordinal);
    string name = async ? method.Substring(0, method.Length - 5) : method;
    if (Array.IndexOf(Queries, name) >= 0)
    {
      AppendOverloads(code, name, async, input);
      return code.ToString();
    }
    string args = name == "ExecuteCommand" ? "" : "<T>";
    string result = name == "ExecuteCommand" ? "long" : "List<T>";
    if (name == "QueryMultiple") (args, result) = MultipleTypes(arity);
    if (async) result = $"ValueTask<{result}>";
    string destination = name == "QueryInto" ? ", List<T> destination" : "";
    string signature = $"  internal static {result} {method}{args}(this Session session, string sql{destination}";
    if (async)
    {
      code.AppendLine($"{signature}, {input} parameters)");
      code.AppendLine($"    => {method}{args}(session, sql{(destination == "" ? "" : ", destination")}, default, parameters);");
      code.AppendLine(TokenPriority);
      signature += ", CancellationToken cancellationToken";
    }
    code.AppendLine($"{signature}, {input} parameters)");
    code.AppendLine("  {");
    if (destination != "") code.AppendLine("    ArgumentNullException.ThrowIfNull(destination);");
    string command = "BoundCommand(session, sql, parameters)";
    string token = async ? ", cancellationToken" : "";
    string suffix = async ? "Async" : "";
    string call = name switch
    {
      "ExecuteCommand" => $"Run{suffix}({command}{token})",
      "QueryMultiple" => $"{method}{args}(session, sql{token}, Inputs<{input}>.For(sql).Values(parameters))",
      _ => $"Cache<T>.Instance.All{suffix}({command}{token}, destination)"
    };
    code.AppendLine($"    return {call};");
    code.AppendLine("  }");
    return code.ToString();
  }

  static void AppendOverloads(StringBuilder code, string query, bool async, string? input = null)
  {
    bool many = query == "Query";
    bool optional = query.EndsWith("OrDefault", StringComparison.Ordinal);
    string result = many ? "List<T>" : optional ? "T?" : "T";
    string method = many ? "All" : "One";
    string flags = many ? "" : (query.StartsWith("QuerySingle", StringComparison.Ordinal) ? ", true" : ", false") + (optional ? ", true" : ", false");
    if (async)
    {
      result = $"ValueTask<{result}>";
      method += "Async";
      query += "Async";
    }
    string signature = $"  internal static {result} {query}<T>";
    string call = $"Cache<{(optional ? "T?" : "T")}>.Instance.{method}";
    string parameters = input == null ? "params ReadOnlySpan<SqlArg> args" : $"{input} parameters";
    string command = input == null ? "new Command(session, sql, args)" : "BoundCommand(session, sql, parameters)";
    code.AppendLine($"{signature}(this Session session, string sql, {parameters})");
    code.AppendLine($"    => {call}({command}{flags}{(async ? ", default" : "")});");
    if (async)
    {
      code.AppendLine(TokenPriority);
      code.AppendLine($"{signature}(this Session session, string sql, CancellationToken cancellationToken, {parameters})");
      code.AppendLine($"    => {call}({command}{flags}, cancellationToken);");
    }
    if (input != null) return;
    code.AppendLine($"{signature}(this Statement statement{(async ? ", CancellationToken cancellationToken = default" : "")})");
    code.AppendLine($"    => {call}(new Command(statement){flags}{(async ? ", cancellationToken" : "")});");
    code.AppendLine();
  }
}
