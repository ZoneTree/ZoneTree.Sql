#nullable enable
using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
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
      static (ctx, token) => CallSite.Analyze((SimpleNameSyntax)ctx.Node, ctx.SemanticModel, token))
      .Where(static site => site != null).Select(static (site, _) => site!);

    // Keep the extension methods available to IntelliSense even before the first query is typed.
    context.RegisterSourceOutput(sites.Collect().Combine(context.CompilationProvider), static (ctx, input) =>
    {
      var (sites, compilation) = input;
      bool client = compilation.GetTypeByMetadataName("ZoneTree.Sql.Client.ZoneTreeSqlClientSession") != null;
      var calls = ResolveInputs(sites, compilation, client, ctx.CancellationToken);
      foreach (var call in calls)
        foreach (var diagnostic in call.Diagnostics) ctx.ReportDiagnostic(diagnostic);
      ctx.AddSource("EmbeddedQueries.g.cs", SourceText.From(Render(calls, false, ctx.ReportDiagnostic), Encoding.UTF8));
      if (client) ctx.AddSource("ServerQueries.g.cs", SourceText.From(Render(calls, true, ctx.ReportDiagnostic), Encoding.UTF8));
    });
  }

  // Generated queries are invisible to the initial semantic model. Let Roslyn
  // infer dependent expressions (indexers, LINQ, foreach, etc.) with the known
  // overloads in scope. Never settle for an unrelated base-type binder.
  static ImmutableArray<CallSite> ResolveInputs(ImmutableArray<CallSite> calls, Compilation compilation,
    bool client, CancellationToken token)
  {
    if (!calls.Any(c => c.Pending)) return calls;
    var options = (CSharpParseOptions)compilation.SyntaxTrees.First().Options;
    string? embedded = null, remote = null;
    // A competing extension can initially give a local a valid but different
    // type. Revisit its consumers too, until the generated API stops changing.
    for (int pass = 0; ; ++pass)
    {
      token.ThrowIfCancellationRequested();
      var nextEmbedded = Render(calls, false);
      var nextRemote = client ? Render(calls, true) : null;
      if (embedded == nextEmbedded && remote == nextRemote) return calls;
      if (pass > calls.Length) break;
      embedded = nextEmbedded;
      remote = nextRemote;
      SyntaxTree Preview(string text) => CSharpSyntaxTree.ParseText(text, options, cancellationToken: token);
      var preview = compilation.AddSyntaxTrees(Preview(embedded));
      if (remote != null) preview = preview.AddSyntaxTrees(Preview(remote));
      var resolved = calls.ToBuilder();
      SemanticModel? model = null;
      for (int i = 0; i < calls.Length; ++i)
      {
        var name = calls[i].Name;
        if (model?.SyntaxTree != name.SyntaxTree) model = preview.GetSemanticModel(name.SyntaxTree);
        resolved[i] = CallSite.Analyze(name, model, token) ?? CallSite.Deferred(name);
      }
      calls = resolved.ToImmutable();
    }
    // Cyclic overload inference must never pick a binder based on pass order.
    var site = calls.First();
    site.Diagnostics.Add(Diagnostic.Create(CallSite.InvalidInput, site.Name.GetLocation(), site.Method,
      "overload resolution did not stabilize. Specify concrete local types or qualify competing extensions"));
    return calls;
  }

  static bool IsQuery(string name)
  {
    if (name.EndsWith("Async", StringComparison.Ordinal)) name = name.Substring(0, name.Length - 5);
    return name is "Stream" or "QueryInto" or "ExecuteMany" or "QueryMultiple" || Array.IndexOf(Queries, name) >= 0;
  }

  // Tuple names do not participate in overload identity, even when nested in
  // a generic model or an array. Expand those tuples to their ValueTuple types.
  static readonly SymbolDisplayFormat identity = SymbolDisplayFormat.FullyQualifiedFormat
    .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.ExpandValueTuple);
  static readonly SymbolDisplayFormat annotated = identity
    .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

  // Keep the CLR identity for typeof and dispatch. Public-facing parameters also
  // need the caller's nested nullable annotations, including tuple elements.
  internal static string TypeName(ITypeSymbol symbol, bool nullable = false) =>
    symbol is INamedTypeSymbol { IsTupleType: true, TupleElements.Length: > 1 } tuple
      ? "(" + string.Join(", ", tuple.TupleElements.Select(e => TypeName(e.Type, nullable))) + ")"
      : symbol.ToDisplayString(nullable ? annotated : identity);

  static string Oblivious(string type) => $"\n#nullable disable annotations\n{type}\n#nullable enable annotations\n";

  // Token<string> and Token<string?> share a converter and a single positional
  // overload. Leave nested annotations open, keeping the outer NULL rule explicit.
  internal static string ConverterType(ITypeSymbol type, ITypeSymbol? element = null)
  {
    var name = TypeName(type);
    return RowReader.Underlying(element ?? type) is INamedTypeSymbol { IsGenericType: true } ? Oblivious(name) : name;
  }

  static string Template(string name)
  {
    using var stream = typeof(MapperGenerator).Assembly.GetManifestResourceStream(name)!;
    using var template = new StreamReader(stream);
    return template.ReadToEnd();
  }

  static string Render(ImmutableArray<CallSite> calls, bool server, Action<Diagnostic>? report = null)
  {
    var models = new SortedDictionary<string, string>(StringComparer.Ordinal);
    var inputs = new SortedDictionary<string, Parameters>(StringComparer.Ordinal);
    var signatures = new Dictionary<(string Method, int Arity, string Type), string?>();
    // A private scalar cannot appear in a generated signature. For this method
    // prefer the native SqlArg conversion, keeping all competing model overloads
    // at equal priority so an exact model still wins over an implicit conversion.
    var fallbacks = calls.Where(c => c.Server == server && c.HiddenScalar)
      .Select(c => (c.Method, c.ResultArity)).ToImmutableHashSet();
    var overloads = new SortedSet<string>(StringComparer.Ordinal);
    var arities = new SortedSet<int> { 2 };
    // Named input overloads are emitted in both cancellation forms. Match by
    // the number of SQL values, independently of the optional token.
    var exact = calls.Where(c => c.Server == server && c.HasImplicitConversion)
      .Select(c => c.OverloadKey).ToImmutableHashSet();
    foreach (var call in calls)
    {
      if (call.PendingReceiver || call.Server != server) continue;
      foreach (var reader in call.Readers)
      {
        // Nullable reference annotations are erased by typeof(T). Never let
        // source order silently decide whether a tuple accepts NULL.
        if (models.TryGetValue(reader.Type, out var previous) && previous != reader.Reader)
          report?.Invoke(Diagnostic.Create(CallSite.InvalidResult, reader.Location, reader.Type,
            "use consistent nullability for this result type, or use distinct records"));
        else models[reader.Type] = reader.Reader;
      }
      if (call.Method is "QueryMultiple" or "QueryMultipleAsync" && call.Arity >= 2)
        arities.Add(call.Arity);
      if (call.Positional is { } args)
      {
        // An int can convert to both a domain ID and SqlArg. Emit exact native
        // parameters only for signatures where such a converter is in scope.
        bool specialize = exact.Contains(call.OverloadKey);
        if (args.Any(a => a.Value != null || specialize && a.Type != null))
          overloads.Add(PositionalOverload(call, specialize,
            call.ModelOverload && fallbacks.Contains((call.Method, call.ResultArity))));
      }
      if (call.Input == null) continue;
      inputs[call.Input.Type] = call.Input;
      if (call.Method is "ExecuteMany" or "ExecuteManyAsync") continue;
      var key = (call.Method, call.ResultArity, call.Input.Type);
      var signature = call.Input.Signature;
      signatures[key] = signatures.TryGetValue(key, out var prior) && prior != signature ? null : signature;
    }
    foreach (var entry in signatures)
    {
      // C# cannot overload on nullability. If both annotations occur for one CLR
      // type, leave just that parameter oblivious so either can bind without a warning.
      var (method, arity, type) = entry.Key;
      var signature = entry.Value ?? Oblivious(type);
      overloads.Add(InputOverload(method, arity, signature, fallbacks.Contains((method, arity))));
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
    return (server ? "#define MAPPER_SERVER\n" : "#undef MAPPER_SERVER\n") +
      Template("Queries.cs").Replace("  // Generated methods and row readers", code.ToString());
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
  const string TokenPriority = "  [OverloadResolutionPriority(2)]";
  const string FallbackTokenPriority = "  [OverloadResolutionPriority(1)]";
  const string FallbackPriority = "  [OverloadResolutionPriority(-1)]";

  static string PositionalOverload(CallSite site, bool specialize, bool fallback)
  {
    string method = site.Method;
    var parameters = site.Positional!;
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
    if (name == "QueryMultiple") (args, result) = MultipleTypes(site.Arity);
    if (async) result = $"ValueTask<{result}>";
    var signature = new StringBuilder();
    if (site.WithToken) signature.AppendLine(fallback ? FallbackTokenPriority : TokenPriority);
    else if (fallback) signature.AppendLine(FallbackPriority);
    signature.Append($"  internal static {result} {method}{args}(this Session session, string sql");
    var call = new StringBuilder($"    => {method}{args}(session, sql");
    if (name == "QueryInto")
    {
      signature.Append(", List<T> destination");
      call.Append(", destination");
    }
    if (site.WithToken)
    {
      signature.Append(", CancellationToken cancellationToken");
      call.Append(", cancellationToken");
    }
    call.Append(name == "QueryMultiple" ? ", (SqlArg[])[" : ", (ReadOnlySpan<SqlArg>)[");
    for (int i = 0; i < parameters.Length; ++i)
    {
      string parameter = parameters.Length == 1 ? "parameters" : "arg" + i;
      var (type, value, _) = parameters[i];
      if (value == null && !specialize) type = null;
      signature.Append($", {type ?? "SqlArg"} {parameter}");
      if (i != 0) call.Append(", ");
      call.Append(value ?? parameter);
    }
    return signature.AppendLine(")").Append(call).AppendLine("]);").ToString();
  }

  static string InputOverload(string method, int arity, string input, bool fallback)
  {
    var code = new StringBuilder();
    bool async = method.EndsWith("Async", StringComparison.Ordinal);
    string name = async ? method.Substring(0, method.Length - 5) : method;
    if (Array.IndexOf(Queries, name) >= 0)
    {
      AppendOverloads(code, name, async, input, fallback);
      return code.ToString();
    }
    string args = name == "ExecuteCommand" ? "" : "<T>";
    string result = name == "ExecuteCommand" ? "long" : "List<T>";
    if (name == "QueryMultiple") (args, result) = MultipleTypes(arity);
    if (async) result = $"ValueTask<{result}>";
    string destination = name == "QueryInto" ? ", List<T> destination" : "";
    string signature = $"  internal static {result} {method}{args}(this Session session, string sql{destination}";
    if (fallback) code.AppendLine(FallbackPriority);
    if (async)
    {
      code.AppendLine($"{signature}, {input} parameters)");
      code.AppendLine($"    => {method}{args}(session, sql{(destination == "" ? "" : ", destination")}, default, parameters);");
      code.AppendLine(fallback ? FallbackTokenPriority : TokenPriority);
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

  static void AppendOverloads(StringBuilder code, string query, bool async, string? input = null, bool fallback = false)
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
    if (fallback) code.AppendLine(FallbackPriority);
    code.AppendLine($"{signature}(this Session session, string sql, {parameters})");
    code.AppendLine($"    => {call}({command}{flags}{(async ? ", default" : "")});");
    if (async)
    {
      code.AppendLine(fallback ? FallbackTokenPriority : TokenPriority);
      code.AppendLine($"{signature}(this Session session, string sql, CancellationToken cancellationToken, {parameters})");
      code.AppendLine($"    => {call}({command}{flags}, cancellationToken);");
    }
    if (input != null) return;
    code.AppendLine($"{signature}(this Statement statement{(async ? ", CancellationToken cancellationToken = default" : "")})");
    code.AppendLine($"    => {call}(new Command(statement){flags}{(async ? ", cancellationToken" : "")});");
    code.AppendLine();
  }
}
