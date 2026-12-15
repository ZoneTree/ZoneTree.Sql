#nullable enable
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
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

  // The target overload does not exist until generation. An untyped default in
  // the token position must agree with the overload the compiler will choose.
  static bool IsToken(ExpressionSyntax expression, SemanticModel model, CancellationToken token)
  {
    while (expression is ParenthesizedExpressionSyntax parens) expression = parens.Expression;
    return expression.IsKind(SyntaxKind.DefaultLiteralExpression) ||
      model.GetTypeInfo(expression, token).Type?.ToDisplayString() == "System.Threading.CancellationToken";
  }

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

  static bool IsReceiver(string? type, out bool server)
  {
    server = type is "ZoneTree.Sql.Client.ZoneTreeSqlClientSession" or "ZoneTree.Sql.Client.ZoneTreeSqlClientStatement";
    return server || type is "ZoneTree.Sql.ZoneTreeSqlSession" or "ZoneTree.Sql.ZoneTreeSqlStatement";
  }

  // Generated extensions aren't visible in the generator's semantic model.
  // Recover the declared result type when a query feeds another Mapper call.
  static ITypeSymbol? QueryResult(ExpressionSyntax expression, SemanticModel model, CancellationToken token)
  {
    bool awaited = false;
    int part = -1;
    while (true)
    {
      switch (expression)
      {
        case ParenthesizedExpressionSyntax parens:
          expression = parens.Expression;
          continue;
        case PostfixUnaryExpressionSyntax suppress when suppress.IsKind(SyntaxKind.SuppressNullableWarningExpression):
          expression = suppress.Operand;
          continue;
        case AwaitExpressionSyntax wait:
          awaited = true;
          expression = wait.Expression;
          continue;
        case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax
          { Name.Identifier.ValueText: "ConfigureAwait" } configure } when awaited:
          expression = configure.Expression;
          continue;
        case IdentifierNameSyntax id when model.GetSymbolInfo(id, token).Symbol is ILocalSymbol local:
          var declaration = local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token);
          if (declaration is VariableDeclaratorSyntax { Initializer.Value: { } initializer } && initializer.Span.End <= id.SpanStart)
          {
            expression = initializer;
            continue;
          }
          if (declaration is SingleVariableDesignationSyntax { Parent: ParenthesizedVariableDesignationSyntax tuple } item &&
              tuple.Parent?.Parent is AssignmentExpressionSyntax assignment && assignment.Span.End <= id.SpanStart)
          {
            part = tuple.Variables.IndexOf(item);
            expression = assignment.Right;
            continue;
          }
          return null;
      }
      break;
    }

    if (expression is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call } invocation) return null;
    var receiver = model.GetTypeInfo(call.Expression, token).Type?.ToDisplayString().TrimEnd('?');
    if (!IsReceiver(receiver, out _)) return null;
    var name = call.Name.Identifier.ValueText;
    if (awaited != name.EndsWith("Async", StringComparison.Ordinal)) return null;
    if (awaited) name = name.Substring(0, name.Length - 5);
    if ((part >= 0) != (name == "QueryMultiple")) return null;
    ITypeSymbol? row;
    if (call.Name is GenericNameSyntax method)
    {
      var argument = method.TypeArgumentList.Arguments.ElementAtOrDefault(Math.Max(part, 0));
      row = argument == null ? null : model.GetTypeInfo(argument, token).Type;
    }
    else if (name == "QueryInto")
    {
      var args = invocation.ArgumentList.Arguments;
      var destination = args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == "destination")
        ?? args.ElementAtOrDefault(receiver!.EndsWith("Session", StringComparison.Ordinal) ? 1 : 0);
      if (destination == null) return null;
      row = Element(model.Compilation, model.GetTypeInfo(destination.Expression, token).Type, false);
    }
    else return null;
    if (row == null || row.TypeKind == TypeKind.Error) return null;
    return name switch
    {
      "Query" or "QueryInto" or "QueryMultiple" =>
        model.Compilation.GetTypeByMetadataName("System.Collections.Generic.List`1")?.Construct(row),
      "QuerySingle" or "QueryFirst" or "QuerySingleOrDefault" or "QueryFirstOrDefault" => row,
      _ => null
    };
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
    ITypeSymbol? Type(ExpressionSyntax node)
    {
      var type = model.GetTypeInfo(node, token).Type;
      return type is { TypeKind: TypeKind.Error } ? QueryResult(node, model, token) ?? type : type;
    }
    var source = Type(receiver)?.ToDisplayString().TrimEnd('?');
    if (!IsReceiver(source, out bool server)) return null;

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
    bool withToken = false;
    var values = new List<ArgumentSyntax>();
    for (int i = 0; !batch && i < args.Count; ++i)
    {
      var key = args[i].NameColon?.Name.Identifier.ValueText;
      if (key is "sql" or "destination" || key == null && i < start) continue;
      if (key == "cancellationToken" || key == null && i == start &&
          method.EndsWith("Async", StringComparison.Ordinal) && IsToken(args[i].Expression, model, token))
        withToken = true;
      else
        values.Add(args[i]);
    }
    int? count = values.Count;
    if (!batch && count > 0)
    {
      result.shapes = new bool?[count.Value];
      // Domain scalars and collections need a typed positional overload.
      // Ordinary arguments still use the existing SqlArg conversions.
      Dictionary<int, (string Type, string Value)>? converted = null;
      for (int index = 0; index < values.Count; ++index)
      {
        string parameter = count == 1 ? "parameters" : "arg" + index;
        var argument = values[index];
        // Generated positional overloads can also be called with arg1 before arg0.
        if (count > 1 && argument.NameColon != null)
          argument = values.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == parameter) ?? argument;
        var expression = argument.Expression;
        var type = Type(expression);
        if (type == null) continue;
        try
        {
          // A byte[] is also an IReadOnlyList<byte>. Keep the exact scalar
          // overload when another call in this project binds a list of bytes.
          if (type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Byte })
          {
            result.shapes[index] = false;
            (converted ??= new())[index] = ("byte[]?", parameter);
            continue;
          }
          var converter = Converter.Find(type, model.Compilation);
          var value = converter?.Write(type, parameter, index) ?? Parameters.Collection(type, parameter, model.Compilation);
          result.shapes[index] = Parameters.Shape(type, converter == null && value != null);
          if (value == null) continue;
          var declared = converter == null ? Parameters.CollectionType(type, model.Compilation) :
            MapperGenerator.TypeName(type) + (type.IsReferenceType ? "?" : "");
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
    else if (result.Positional == null && count == 1)
    {
      input = values[0].Expression;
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
    // An explicit params array can have a length known only at execution.
    if (args.Any(a => a.NameColon?.Name.Identifier.ValueText == "args")) count = null;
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
