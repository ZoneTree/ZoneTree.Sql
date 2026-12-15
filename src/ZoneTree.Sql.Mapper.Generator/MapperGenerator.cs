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
    var sessions = context.CompilationProvider.Select(static (c, _) =>
    {
      var local = c.GetTypeByMetadataName("ZoneTree.Sql.ZoneTreeSqlSession");
      var remote = c.GetTypeByMetadataName("ZoneTree.Sql.Client.ZoneTreeSqlClientSession");
      var statement = c.GetTypeByMetadataName("ZoneTree.Sql.Client.ZoneTreeSqlClientStatement");
      return (LocalCache: CanLease(local), Client: remote != null, RemoteCache: CanLease(remote),
        Results: statement?.GetMembers("NextResultAsync").Length > 0 && statement.GetMembers("ReadResultAsync").Length > 0);
    });
    context.RegisterSourceOutput(sites.Collect().Combine(sessions), static (ctx, input) =>
    {
      var (calls, capabilities) = input;
      foreach (var call in calls)
        foreach (var diagnostic in call!.Diagnostics) ctx.ReportDiagnostic(diagnostic);
      Emit(ctx, calls, server: false, capabilities.LocalCache);
      if (capabilities.Client) Emit(ctx, calls, server: true, capabilities.RemoteCache, capabilities.Results);
    });
  }

  // The mapper can ship independently of either native library.
  static bool CanLease(INamedTypeSymbol? session) =>
    session?.GetMembers("LeaseStatement").OfType<IMethodSymbol>().Any(m =>
      m.DeclaredAccessibility == Accessibility.Public && m.Parameters.Length == 1 &&
      m.Parameters[0].Type.SpecialType == SpecialType.System_String && m.ReturnType.Name == "StatementLease") == true;

  static bool IsQuery(string name)
  {
    if (name.EndsWith("Async", StringComparison.Ordinal)) name = name.Substring(0, name.Length - 5);
    return name is "Stream" or "QueryInto" or "ExecuteMany" or "QueryMultiple" || Array.IndexOf(Queries, name) >= 0;
  }

  // Named tuples with the same element types share a reader and a binder.
  internal static string TypeName(ITypeSymbol symbol) =>
    symbol is INamedTypeSymbol { IsTupleType: true } tuple
      ? "(" + string.Join(", ", tuple.TupleElements.Select(e => TypeName(e.Type))) + ")"
      : symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

  static string Template(string name)
  {
    using var stream = typeof(MapperGenerator).Assembly.GetManifestResourceStream(name)!;
    using var template = new StreamReader(stream);
    return template.ReadToEnd();
  }

  static void Emit(SourceProductionContext context, ImmutableArray<CallSite?> calls, bool server, bool canLease, bool results = false)
  {
    var models = new SortedDictionary<string, string>(StringComparer.Ordinal);
    var inputs = new SortedDictionary<string, Parameters>(StringComparer.Ordinal);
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
      if (call.Method is not ("ExecuteMany" or "ExecuteManyAsync"))
        overloads.Add(InputOverload(call.Method, call.Arity, call.Input.Type));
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
      (canLease ? "#define MAPPER_LEASE\n" : "#undef MAPPER_LEASE\n") +
      (results ? "#define MAPPER_RESULTS\n" : "#undef MAPPER_RESULTS\n") +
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
    var signature = new StringBuilder($"  internal static {result} {method}{args}(this Session session, string sql");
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
      code.AppendLine($"{signature}(this Session session, string sql, CancellationToken cancellationToken, {parameters})");
      code.AppendLine($"    => {call}({command}{flags}, cancellationToken);");
    }
    if (input != null) return;
    code.AppendLine($"{signature}(this Statement statement{(async ? ", CancellationToken cancellationToken = default" : "")})");
    code.AppendLine($"    => {call}(new Command(statement){flags}{(async ? ", cancellationToken" : "")});");
    code.AppendLine();
  }
}
