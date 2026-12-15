#nullable enable
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.Mapper.Generator;

sealed class CallSite(bool server, string method, int arity)
{
  const string Category = "ZoneTree.Sql.Mapper";
  internal static readonly DiagnosticDescriptor InvalidResult = new(
    "ZTM001", "Cannot generate SQL row reader", "Cannot map '{0}': {1}", Category, DiagnosticSeverity.Error, true);
  static readonly DiagnosticDescriptor InvalidSql = new(
    "ZTM002", "Invalid constant SQL", "{0}", Category, DiagnosticSeverity.Warning, true);
  static readonly DiagnosticDescriptor ParameterCount = new(
    "ZTM003", "SQL argument count mismatch", "Expected {0} SQL arguments and received {1}. Use SqlArg.Null for an intentional NULL.",
    Category, DiagnosticSeverity.Warning, true);
  static readonly DiagnosticDescriptor InvalidInput = new(
    "ZTM004", "Cannot generate SQL parameter binder", "Cannot bind '{0}': {1}", Category, DiagnosticSeverity.Error, true);
  static readonly DiagnosticDescriptor InvalidOperation = new(
    "ZTM005", "SQL does not match the Mapper method", "{0}", Category, DiagnosticSeverity.Warning, true);

  internal readonly bool Server = server;
  internal readonly string Method = method;
  internal readonly int Arity = arity;
  internal readonly List<(string Type, string Reader, Location Location)> Readers = new();
  internal readonly List<Diagnostic> Diagnostics = new();
  internal Parameters? Input;
  internal string? Positional;
  bool?[]? shapes;

  internal static ITypeSymbol? Element(Compilation compilation, ITypeSymbol? type, bool batch)
  {
    if (batch && type is IArrayTypeSymbol array) return array.ElementType;
    var definition = compilation.GetTypeByMetadataName(batch
      ? "System.Collections.Generic.IReadOnlyList`1" : "System.Collections.Generic.List`1");
    var list = type as INamedTypeSymbol;
    if (batch && list != null && !SymbolEqualityComparer.Default.Equals(list.OriginalDefinition, definition))
      list = list.AllInterfaces.FirstOrDefault(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, definition));
    while (list != null && !SymbolEqualityComparer.Default.Equals(list.OriginalDefinition, definition))
      list = list.BaseType;
    return list?.TypeArguments[0];
  }

  void Read(ITypeSymbol? symbol, ExpressionSyntax argument, Compilation compilation)
  {
    if (symbol == null || symbol.TypeKind == TypeKind.Error) return;
    var type = MapperGenerator.TypeName(symbol);
    try
    {
      Readers.Add((type, RowReader.Generate(symbol, type, compilation), argument.GetLocation()));
    }
    catch (NotSupportedException error)
    {
      Diagnostics.Add(Diagnostic.Create(InvalidResult, argument.GetLocation(), type, error.Message));
    }
  }

  internal static CallSite? Analyze(GeneratorSyntaxContext context, CancellationToken token)
  {
    var name = (SimpleNameSyntax)context.Node;
    var receiver = name.Parent switch
    {
      MemberAccessExpressionSyntax member when member.Name == name => member.Expression,
      MemberBindingExpressionSyntax binding => binding.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression,
      _ => null
    };
    if (receiver == null || name.Parent?.Parent is not InvocationExpressionSyntax invocation) return null;
    var model = context.SemanticModel;
    ITypeSymbol? Type(ExpressionSyntax node) => model.GetTypeInfo(node, token).Type;
    var source = Type(receiver)?.ToDisplayString().TrimEnd('?');
    bool server = source is "ZoneTree.Sql.Client.ZoneTreeSqlClientSession" or "ZoneTree.Sql.Client.ZoneTreeSqlClientStatement";
    if (!server && source is not ("ZoneTree.Sql.ZoneTreeSqlSession" or "ZoneTree.Sql.ZoneTreeSqlStatement")) return null;

    bool session = source!.EndsWith("Session", StringComparison.Ordinal);
    string method = name.Identifier.ValueText;
    bool batch = method is "ExecuteMany" or "ExecuteManyAsync";
    bool into = method is "QueryInto" or "QueryIntoAsync";
    var result = new CallSite(server, method, name.Arity);
    var args = invocation.ArgumentList.Arguments;
    ExpressionSyntax? Argument(string key, int index) =>
      (args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == key) ?? args.ElementAtOrDefault(index))?.Expression;

    if (!batch && name is GenericNameSyntax generic)
      foreach (var argument in generic.TypeArgumentList.Arguments)
        result.Read(Type(argument), argument, model.Compilation);
    if (into && name is IdentifierNameSyntax && Argument("destination", session ? 1 : 0) is { } destination)
      result.Read(Element(model.Compilation, Type(destination), false), destination, model.Compilation);
    if (!session || Argument("sql", 0) is not { } text) return result;
    if (method is "QueryMultiple" or "QueryMultipleAsync" && name.Arity < 2)
    {
      result.Diagnostics.Add(Diagnostic.Create(InvalidOperation, name.GetLocation(),
        "Specify a result type for each query, for example QueryMultiple<int, string>"));
      return result;
    }

    int start = into ? 2 : 1;
    bool withToken = !batch && method.EndsWith("Async", StringComparison.Ordinal) && args.Count > start &&
        Type(args[start].Expression)?.ToDisplayString() == "System.Threading.CancellationToken";
    if (withToken) ++start;
    int? count = args.Count - start;
    if (!batch && count > 0)
    {
      result.shapes = new bool?[count.Value];
      // Domain scalars and collections need a typed positional overload.
      // Ordinary arguments still use the existing SqlArg conversions.
      Dictionary<int, (string Type, string Value)>? converted = null;
      for (int i = start; i < args.Count; ++i)
      {
        var expression = args[i].Expression;
        var type = Type(expression);
        if (type == null) continue;
        try
        {
          var index = i - start;
          string parameter = count == 1 ? "parameters" : "arg" + index;
          var converter = Converter.Find(type, model.Compilation);
          var value = converter?.Write(type, parameter, index) ?? Parameters.Collection(type, parameter, model.Compilation);
          result.shapes[index] = Parameters.Shape(type, converter == null && value != null);
          if (value == null) continue;
          var declared = MapperGenerator.TypeName(type);
          // Both string[] and string?[] bind NULL elements. Generate a single
          // signature accepting both, regardless of which call appeared first.
          if (type is IArrayTypeSymbol { ElementType: { IsReferenceType: true } element })
            declared = MapperGenerator.TypeName(element) + "?[]";
          if (type.IsReferenceType) declared += "?";
          (converted ??= new())[index] = (declared, value);
        }
        catch (NotSupportedException error)
        {
          result.Diagnostics.Add(Diagnostic.Create(InvalidInput, expression.GetLocation(), type.ToDisplayString(), error.Message));
          return result;
        }
      }
      if (converted != null)
        result.Positional = MapperGenerator.PositionalOverload(method, name.Arity, withToken, count.Value, converted);
    }
    ExpressionSyntax? input = null;
    ITypeSymbol? inputType = null;
    if (batch)
    {
      count = null;
      if (name is GenericNameSyntax typed)
      {
        input = typed.TypeArgumentList.Arguments[0];
        inputType = Type(input);
      }
      else if (Argument("rows", 1) is { } rows)
      {
        input = rows;
        inputType = Element(model.Compilation, Type(rows), true);
        // Collection expressions have no target type until the generated extension is visible.
        if (inputType == null && rows is CollectionExpressionSyntax collection)
        {
          foreach (var item in collection.Elements.OfType<ExpressionElementSyntax>())
          {
            var element = Type(item.Expression);
            if (element == null) continue;
            if (inputType != null && !SymbolEqualityComparer.Default.Equals(inputType, element))
            {
              inputType = null;
              break;
            }
            inputType = element;
          }
        }
        if (inputType == null || inputType.TypeKind == TypeKind.Error)
          result.Diagnostics.Add(Diagnostic.Create(InvalidInput, rows.GetLocation(), rows.ToString(),
            $"specify the row type explicitly with {method}<TRow>"));
      }
    }
    else if (result.Positional == null && (count == 1 || args.Any(a => a.NameColon?.Name.Identifier.ValueText == "parameters")))
    {
      input = Argument("parameters", start)!;
      var candidate = Type(input);
      if (candidate == null || candidate.TypeKind == TypeKind.Error ||
          candidate is IArrayTypeSymbol { ElementType.Name: "SqlArg" } ||
          candidate is INamedTypeSymbol { Name: "Span" or "ReadOnlySpan" })
        count = null;
      else if (!Parameters.IsValue(candidate) && model.Compilation.GetTypeByMetadataName("ZoneTree.Sql.Mapper.SqlArg") is { } arg &&
               !model.Compilation.ClassifyCommonConversion(candidate, arg).IsImplicit)
        inputType = candidate;
    }
    if (inputType != null && inputType.TypeKind != TypeKind.Error && input != null)
    {
      count = null;
      try { result.Input = new Parameters(inputType, model.Compilation); }
      catch (NotSupportedException error)
      {
        result.Diagnostics.Add(Diagnostic.Create(InvalidInput, input.GetLocation(), inputType.ToDisplayString(), error.Message));
      }
    }
    // Named C# arguments may be out of order. Avoid guessing how many expanded params were supplied.
    if (count < 0 || args.Any(a => a.NameColon != null)) count = null;
    if (model.GetConstantValue(text, token).Value is string sql)
      result.Validate(text.GetLocation(), sql, count, batch);
    return result;
  }

  void Validate(Location location, string sql, int? count, bool batch)
  {
    try
    {
      var statements = SqlParser.Parse(sql);
      if (Method is "QueryMultiple" or "QueryMultipleAsync")
      {
        if (statements.Count != Arity || statements.Any(s => s is not SelectStatement))
          throw new NotSupportedException($"QueryMultiple requires exactly {Arity} SELECT or VALUES queries");
      }
      else if (statements.Count != 1)
        throw new NotSupportedException("Supply exactly one statement or use QueryMultiple for several queries");
      if (batch && statements[0] is not (InsertStatement { Returning: null } or
          UpdateStatement { Returning: null } or DeleteStatement { Returning: null }))
        throw new NotSupportedException("ExecuteMany requires an INSERT, UPDATE or DELETE without RETURNING");
      var parameters = statements.SelectMany(s => s.Parameters);
      Input?.Validate(parameters);
      if (count is int values)
      {
        int slots = parameters.Select(p => p.Index).DefaultIfEmpty().Max();
        if (slots != values)
          Diagnostics.Add(Diagnostic.Create(ParameterCount, location, slots, values));
        else if (shapes != null)
          foreach (var p in parameters)
            Parameters.ValidateShape(p, shapes[p.Index - 1]);
      }
    }
    catch (NotSupportedException e)
    {
      Diagnostics.Add(Diagnostic.Create(InvalidOperation, location, e.Message));
    }
    catch (Exception e) when (e is ZoneTreeSqlException or FormatException or OverflowException)
    {
      Diagnostics.Add(Diagnostic.Create(InvalidSql, location, e.Message));
    }
    catch (InsufficientExecutionStackException)
    {
      // The compiler host may have less stack than the application. Defer to the engine.
    }
  }
}
