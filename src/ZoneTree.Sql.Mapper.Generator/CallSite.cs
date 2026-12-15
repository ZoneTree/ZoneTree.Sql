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
  internal (string? Type, string? Value, bool? IsList)[]? Positional;
  internal bool WithToken;
  internal bool HasImplicitConverter;
  internal (string Method, int Results, bool WithToken, int Count) OverloadKey =>
    (Method, Method is "QueryMultiple" or "QueryMultipleAsync" ? Arity : 0, WithToken, Positional!.Length);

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

  // Roslyn can know the outer array or tuple type while an element still
  // depends on a generated query. Rebind the entire call in that case.
  internal SimpleNameSyntax? Pending;
  internal bool PendingReceiver;
  static bool Unresolved(ITypeSymbol? type) => type is { TypeKind: TypeKind.Error } ||
    type is IArrayTypeSymbol array && Unresolved(array.ElementType) ||
    type is INamedTypeSymbol named && named.TypeArguments.Any(Unresolved);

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

  internal static CallSite? Analyze(SimpleNameSyntax name, SemanticModel model, CancellationToken token)
  {
    var receiver = name.Parent switch
    {
      MemberAccessExpressionSyntax member when member.Name == name => member.Expression,
      MemberBindingExpressionSyntax binding => binding.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression,
      _ => null
    };
    if (receiver == null || name.Parent?.Parent is not InvocationExpressionSyntax invocation) return null;
    // A query projection can carry the session or statement as well as a row.
    // Defer identification until its type is known. Unrelated methods with the
    // same name must not receive Mapper diagnostics or generate overloads.
    var receiverType = model.GetTypeInfo(receiver, token).Type;
    if (receiverType == null || receiverType.TypeKind == TypeKind.Error)
      return new CallSite(false, name.Identifier.ValueText, name.Arity) { Pending = name, PendingReceiver = true };
    var source = receiverType.ToDisplayString().TrimEnd('?');
    if (!IsReceiver(source, out bool server)) return null;

    bool session = source.EndsWith("Session", StringComparison.Ordinal);
    string method = name.Identifier.ValueText;
    bool batch = method is "ExecuteMany" or "ExecuteManyAsync";
    bool into = method is "QueryInto" or "QueryIntoAsync";
    var result = new CallSite(server, method, name.Arity);
    ITypeSymbol? Type(ExpressionSyntax node)
    {
      var type = model.GetTypeInfo(node, token).Type;
      if (!Unresolved(type)) return type;
      if (result.Pending == null)
      {
        result.Pending = name;
        result.Diagnostics.Add(Diagnostic.Create(InvalidInput, node.GetLocation(), node.ToString(),
          "could not resolve the type. Specify a concrete type explicitly"));
      }
      return null;
    }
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
    var values = new List<ArgumentSyntax>();
    for (int i = 0; !batch && i < args.Count; ++i)
    {
      var key = args[i].NameColon?.Name.Identifier.ValueText;
      if (key is "sql" or "destination" || key == null && i < start) continue;
      if (key == "cancellationToken" || key == null && i == start &&
          method.EndsWith("Async", StringComparison.Ordinal) && IsToken(args[i].Expression, model, token))
        result.WithToken = true;
      else
        values.Add(args[i]);
    }
    int? count = values.Count;
    if (!batch && count > 0)
    {
      // Keep native types until we know whether another call introduces an
      // implicit conversion that competes with the normal SqlArg conversion.
      result.Positional = new (string?, string?, bool?)[count.Value];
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
            result.Positional[index] = ("byte[]?", parameter, false);
            continue;
          }
          var converter = Converter.Find(type, model.Compilation);
          var value = converter?.Write(type, parameter, index) ?? Parameters.Collection(type, parameter, model.Compilation);
          var isList = Parameters.Shape(type, converter == null && value != null);
          if (value == null)
          {
            bool native = isList != null && Parameters.IsValue(type) && RowReader.Underlying(type).TypeKind != TypeKind.Enum;
            var scalar = native ? MapperGenerator.TypeName(type) + (type.IsReferenceType ? "?" : "") : null;
            result.Positional[index] = (scalar, null, isList);
            continue;
          }
          if (converter?.AcceptsImplicitConversion == true) result.HasImplicitConverter = true;
          var declared = converter == null ? Parameters.CollectionType(type, model.Compilation) :
            MapperGenerator.ConverterType(type) + (type.IsReferenceType ? "?" : "");
          result.Positional[index] = (declared, value, isList);
        }
        catch (NotSupportedException error)
        {
          result.Diagnostics.Add(Diagnostic.Create(InvalidInput, expression.GetLocation(), type.ToDisplayString(), error.Message));
          return result;
        }
      }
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
        // Only overload resolution knows the common row type of a collection
        // expression, including spread elements and implicit conversions.
        var type = model.GetTypeInfo(rows, token);
        inputType = Element(model.Compilation, type.ConvertedType ?? type.Type, true);
        if (inputType == null || Unresolved(inputType))
        {
          result.Pending = name;
          inputType = null;
          result.Diagnostics.Add(Diagnostic.Create(InvalidInput, rows.GetLocation(), rows.ToString(),
            $"specify the row type explicitly with {method}<TRow>"));
        }
      }
    }
    else if (count == 1 && result.Positional![0].Value == null)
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
    if (result.Pending == null && model.GetConstantValue(text, token).Value is string sql)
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
        else if (Positional != null)
          foreach (var p in parameters)
            Parameters.ValidateShape(p, Positional[p.Index - 1].IsList);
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
