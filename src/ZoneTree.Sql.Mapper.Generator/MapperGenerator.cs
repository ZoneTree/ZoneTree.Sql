using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace ZoneTree.Sql.Mapper.Generator;

[Generator(LanguageNames.CSharp)]
public sealed class MapperGenerator : IIncrementalGenerator
{
  static readonly DiagnosticDescriptor InvalidResult = new(
    "ZTM001", "Cannot generate SQL row reader", "Cannot map '{0}': {1}",
    "ZoneTree.Sql.Mapper", DiagnosticSeverity.Error, isEnabledByDefault: true);

  static readonly string[] Queries = { "Query", "QuerySingle", "QuerySingleOrDefault", "QueryFirst", "QueryFirstOrDefault" };

  public void Initialize(IncrementalGeneratorInitializationContext context)
  {
    var sites = context.SyntaxProvider.CreateSyntaxProvider(
      static (node, _) => node is GenericNameSyntax { Arity: 1 } name && IsQuery(name.Identifier.ValueText)
        || node is IdentifierNameSyntax { Identifier.ValueText: "QueryInto" or "QueryIntoAsync" },
      static (ctx, token) => Analyze(ctx, token)).Where(static site => site != null);

    // Keep the extension methods available to IntelliSense even before the first query is typed.
    var sessions = context.CompilationProvider.Select(static (c, _) =>
    {
      var local = c.GetTypeByMetadataName("ZoneTree.Sql.ZoneTreeSqlSession");
      var remote = c.GetTypeByMetadataName("ZoneTree.Sql.Client.ZoneTreeSqlClientSession");
      return (LocalCache: CanLease(local), Client: remote != null, RemoteCache: CanLease(remote));
    });
    context.RegisterSourceOutput(sites.Collect().Combine(sessions), static (ctx, input) =>
    {
      var (calls, capabilities) = input;
      foreach (var call in calls)
        if (call!.Error != null)
          ctx.ReportDiagnostic(call.Error);
      Emit(ctx, calls, server: false, capabilities.LocalCache);
      if (capabilities.Client) Emit(ctx, calls, server: true, capabilities.RemoteCache);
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
    return name is "Stream" or "QueryInto" || Array.IndexOf(Queries, name) >= 0;
  }

  sealed class Site(bool server, string type, string? reader, Diagnostic? error)
  {
    public readonly bool Server = server;
    public readonly string Type = type;
    public readonly string? Reader = reader;
    public readonly Diagnostic? Error = error;
  }

  static Site? Analyze(GeneratorSyntaxContext context, CancellationToken token)
  {
    var name = (SimpleNameSyntax)context.Node;
    var receiver = name.Parent switch
    {
      MemberAccessExpressionSyntax member when member.Name == name => member.Expression,
      MemberBindingExpressionSyntax binding => binding.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression,
      _ => null
    };
    if (receiver == null) return null;
    var model = context.SemanticModel;
    var source = model.GetTypeInfo(receiver, token).Type?.ToDisplayString();
    if (source is null) return null;
    source = source.TrimEnd('?');
    bool server = source is "ZoneTree.Sql.Client.ZoneTreeSqlClientSession" or "ZoneTree.Sql.Client.ZoneTreeSqlClientStatement";
    if (!server && source is not ("ZoneTree.Sql.ZoneTreeSqlSession" or "ZoneTree.Sql.ZoneTreeSqlStatement")) return null;

    var argument = name is GenericNameSyntax generic
      ? generic.TypeArgumentList.Arguments[0]
      : Destination(name, source.EndsWith("Session", StringComparison.Ordinal));
    if (argument == null) return null;
    var symbol = model.GetTypeInfo(argument, token).Type;
    if (name is IdentifierNameSyntax)
    {
      var list = symbol as INamedTypeSymbol;
      var definition = model.Compilation.GetTypeByMetadataName("System.Collections.Generic.List`1");
      while (list != null && !SymbolEqualityComparer.Default.Equals(list.OriginalDefinition, definition))
        list = list.BaseType;
      if (list == null) return null;
      symbol = list.TypeArguments[0];
    }
    if (symbol == null || symbol.TypeKind == TypeKind.Error) return null;
    var type = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    try
    {
      return new Site(server, type, RowReader.Generate(symbol, type, model.Compilation), null);
    }
    catch (NotSupportedException error)
    {
      return new Site(server, type, null, Diagnostic.Create(InvalidResult, argument.GetLocation(), type, error.Message));
    }
  }

  static ExpressionSyntax? Destination(SimpleNameSyntax name, bool session)
  {
    if (name.Parent?.Parent is not InvocationExpressionSyntax invocation) return null;
    var args = invocation.ArgumentList.Arguments;
    return (args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == "destination")
        ?? args.ElementAtOrDefault(session ? 1 : 0))?.Expression;
  }

  static void Emit(SourceProductionContext context, ImmutableArray<Site?> calls, bool server, bool canLease)
  {
    var models = new SortedDictionary<string, string>(StringComparer.Ordinal);
    foreach (var call in calls)
      if (call!.Server == server && call.Reader != null)
        models[call.Type] = call.Reader;

    var code = new StringBuilder();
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
    using var stream = typeof(MapperGenerator).Assembly.GetManifestResourceStream("Queries.cs")!;
    using var template = new StreamReader(stream);
    var source = (server ? "#define MAPPER_SERVER\n" : "#undef MAPPER_SERVER\n") +
      (canLease ? "#define MAPPER_LEASE\n" : "#undef MAPPER_LEASE\n") +
      template.ReadToEnd().Replace("  // Generated methods and row readers", code.ToString());
    context.AddSource(server ? "ServerQueries.g.cs" : "EmbeddedQueries.g.cs", SourceText.From(source, Encoding.UTF8));
  }

  static void AppendOverloads(StringBuilder code, string query, bool async)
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
    code.AppendLine($"{signature}(this Session session, string sql, params ReadOnlySpan<SqlArg> args)");
    code.AppendLine($"    => {call}(new Command(session, sql, args){flags}{(async ? ", default" : "")});");
    if (async)
    {
      code.AppendLine($"{signature}(this Session session, string sql, CancellationToken cancellationToken, params ReadOnlySpan<SqlArg> args)");
      code.AppendLine($"    => {call}(new Command(session, sql, args){flags}, cancellationToken);");
    }
    code.AppendLine($"{signature}(this Statement statement{(async ? ", CancellationToken cancellationToken = default" : "")})");
    code.AppendLine($"    => {call}(new Command(statement){flags}{(async ? ", cancellationToken" : "")});");
    code.AppendLine();
  }
}
