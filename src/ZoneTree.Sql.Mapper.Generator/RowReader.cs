#nullable enable
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace ZoneTree.Sql.Mapper.Generator;

static class RowReader
{
  const string ColumnAttribute = "System.ComponentModel.DataAnnotations.Schema.ColumnAttribute";
  const string IgnoreAttribute = "System.ComponentModel.DataAnnotations.Schema.NotMappedAttribute";

  sealed class Field(string name, ITypeSymbol type, string? property, string? argument = null, string? baseType = null)
  {
    internal readonly string Name = name;
    internal readonly ITypeSymbol Type = type;
    internal readonly string? Property = property;
    internal readonly string? Argument = argument;
    internal readonly string? BaseType = baseType;
  }

  internal static bool Open(ITypeSymbol type) => type is ITypeParameterSymbol ||
    type is IArrayTypeSymbol array && Open(array.ElementType) ||
    type is INamedTypeSymbol n && (n.TypeArguments.Any(Open) || n.ContainingType != null && Open(n.ContainingType));

  internal static bool CanName(ITypeSymbol type, Compilation compilation)
  {
    if (type.IsRefLikeType || !compilation.IsSymbolAccessibleWithin(type, compilation.Assembly))
      return false;
    if (type is IArrayTypeSymbol array) return CanName(array.ElementType, compilation);
    if (type is not INamedTypeSymbol named) return false;
    return !named.IsFileLocal && !named.IsAnonymousType &&
      (named.ContainingType == null || CanName(named.ContainingType, compilation)) &&
      named.TypeArguments.All(t => CanName(t, compilation));
  }

  static AttributeData? MappingAttribute(IPropertySymbol? property, string name)
  {
    // Follow virtual overrides, never unrelated members hidden with 'new'.
    for (; property != null; property = property.OverriddenProperty)
      foreach (var attribute in property.GetAttributes())
        if (attribute.AttributeClass?.ToDisplayString() == name) return attribute;
    return null;
  }

  static string Name(IPropertySymbol? property, string fallback) =>
    MappingAttribute(property, ColumnAttribute)?.ConstructorArguments.FirstOrDefault().Value as string ?? fallback;

  internal static IEnumerable<(IPropertySymbol Property, string Name)> Properties(INamedTypeSymbol model)
  {
    // Hide overridden CLR members by their exact name. Resolve SQL name
    // collisions only after applying Column and NotMapped.
    var seen = new HashSet<string>(StringComparer.Ordinal);
    for (var current = model; current != null; current = current.BaseType)
      foreach (var member in current.GetMembers().OfType<IPropertySymbol>())
        if (!member.IsStatic && !member.IsIndexer && seen.Add(member.Name))
          yield return (member, Name(member, member.Name));
  }

  internal static bool Ignored(IPropertySymbol property) =>
    MappingAttribute(property, IgnoreAttribute) != null;

  // Property discovery skips fields, but C# member lookup does not. Qualify
  // hidden properties so reads and writes address the symbol we mapped.
  internal static string? HiddenBase(INamedTypeSymbol model, IPropertySymbol property, Compilation compilation)
  {
    for (var current = model; current != null && !SymbolEqualityComparer.Default.Equals(current, property.ContainingType);
         current = current.BaseType)
      if (current.GetMembers(property.Name).Any(m => m.CanBeReferencedByName &&
          compilation.IsSymbolAccessibleWithin(m, compilation.Assembly)))
        return MapperGenerator.TypeName(property.ContainingType, nullable: true);
    return null;
  }

  static string OptionalArgument(IParameterSymbol parameter)
  {
    if (!parameter.HasExplicitDefaultValue || parameter.ExplicitDefaultValue == null) return "default!";
    var value = parameter.ExplicitDefaultValue;
    string literal = value switch
    {
      decimal d => SyntaxFactory.Literal(d).Text,
      float.NaN => "float.NaN",
      float.PositiveInfinity => "float.PositiveInfinity",
      float.NegativeInfinity => "float.NegativeInfinity",
      float f => SyntaxFactory.Literal(f).Text,
      double.NaN => "double.NaN",
      double.PositiveInfinity => "double.PositiveInfinity",
      double.NegativeInfinity => "double.NegativeInfinity",
      double d => SyntaxFactory.Literal(d).Text,
      DateTime date => $"new global::System.DateTime({date.Ticks}L)",
      _ => SymbolDisplay.FormatPrimitive(value, quoteStrings: true, useHexadecimalNumbers: false)
    };
    return Underlying(parameter.Type).TypeKind == TypeKind.Enum
      ? $"({MapperGenerator.TypeName(parameter.Type)})({literal})" : literal;
  }

  static List<Field> Fields(ITypeSymbol symbol, Compilation compilation, List<string> args)
  {
    if (symbol is not INamedTypeSymbol model || model.IsAbstract || model.IsRefLikeType ||
        model.TypeKind is not (TypeKind.Class or TypeKind.Struct) || model.SpecialType != SpecialType.None ||
        model.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T || model.IsTupleType)
      throw new NotSupportedException("use a supported scalar, a record or a concrete model with writable properties");

    bool Accessible(ISymbol s) => compilation.IsSymbolAccessibleWithin(s, compilation.Assembly);
    var constructors = model.InstanceConstructors.Where(Accessible).ToList();
    var ctor = constructors.FirstOrDefault(c => c.Parameters.IsEmpty && !c.IsImplicitlyDeclared);
    if (ctor == null)
    {
      // A record struct also has an implicit parameterless constructor.
      var explicitCtors = constructors.Where(c => !c.IsImplicitlyDeclared).ToList();
      if (explicitCtors.Count == 1) ctor = explicitCtors[0];
      else if (constructors.Count == 1) ctor = constructors[0];
    }
    if (ctor == null || ctor.Parameters.Any(p => p.RefKind != RefKind.None))
      throw new NotSupportedException("provide one accessible constructor or an accessible parameterless constructor");

    var properties = Properties(model).Select(p => p.Property).ToList();
    bool setsRequired = ctor.GetAttributes().Any(a =>
      a.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute");
    if (!setsRequired)
      for (var current = model; current != null; current = current.BaseType)
        if (current.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => f.IsRequired) is { } field)
          throw new NotSupportedException($"required field '{field.Name}' needs a constructor marked [SetsRequiredMembers]");

    var fields = new List<Field>();
    bool named = false;
    foreach (var parameter in ctor.Parameters)
    {
      var property = properties.Find(p => p.Name == parameter.Name);
      if (property == null)
      {
        foreach (var p in properties)
        {
          if (!StringComparer.OrdinalIgnoreCase.Equals(p.Name, parameter.Name)) continue;
          if (property != null)
            throw new NotSupportedException($"constructor parameter '{parameter.Name}' matches multiple properties");
          property = p;
        }
      }
      if (property != null)
      {
        properties.Remove(property);
        if (property.IsRequired && !setsRequired)
          throw new NotSupportedException($"the constructor setting required property '{property.Name}' needs [SetsRequiredMembers]");
        if (Ignored(property))
        {
          if (!parameter.IsOptional)
            throw new NotSupportedException($"constructor parameter '{parameter.Name}' is [NotMapped]. Give it a default or provide a parameterless constructor");
          named = true;
          continue;
        }
      }
      fields.Add(new Field(Name(property, parameter.Name), parameter.Type, null, named ? parameter.Name : null));
    }
    // With every constructor argument ignored, new S() would zero-initialize
    // a struct instead of calling its optional-parameter constructor.
    if (model.IsValueType && named && fields.Count == 0)
      args.Add(OptionalArgument(ctor.Parameters[0]));
    foreach (var property in properties.OrderBy(p => p.Name, StringComparer.Ordinal))
    {
      if (property.SetMethod == null || !Accessible(property.SetMethod) || Ignored(property))
      {
        if (property.IsRequired && !setsRequired)
          throw new NotSupportedException($"required property '{property.Name}' cannot be initialized by the mapper");
        continue;
      }
      var baseType = HiddenBase(model, property, compilation);
      if (baseType != null && (property.SetMethod.IsInitOnly || property.IsRequired && !setsRequired))
        throw new NotSupportedException($"hidden property '{property.Name}' needs a constructor parameter or a different member name");
      fields.Add(new Field(Name(property, property.Name), property.Type, property.Name, baseType: baseType));
    }
    if (fields.Count == 0)
      throw new NotSupportedException("no constructor arguments or writable properties were found");
    if (fields.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Count)
      throw new NotSupportedException("more than one member maps to the same column");
    return fields;
  }

  internal static ITypeSymbol Underlying(ITypeSymbol type) =>
    type is INamedTypeSymbol n && n.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T ? n.TypeArguments[0] : type;

  // Expressions use only native getters. In particular a UUID, timestamp or date
  // is never round-tripped through a string, and integer narrowing is checked.
  static (string? Sql, string? Read) Getter(ITypeSymbol type, string index)
  {
    var t = Underlying(type);
    if (t.TypeKind == TypeKind.Enum)
      return ("Integer", $"checked(({MapperGenerator.TypeName(t)})statement.GetInt64({index}))");
    return t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) switch
    {
      "long" => ("Integer", $"statement.GetInt64({index})"),
      "int" => ("Integer", $"statement.GetInt32({index})"),
      "short" or "byte" or "sbyte" or "ushort" or "uint" or "ulong" =>
        ("Integer", $"checked(({t})statement.GetInt64({index}))"),
      "float" => ("Real", $"(float)statement.GetDouble({index})"),
      "double" => ("Real", $"statement.GetDouble({index})"),
      "decimal" => ("Decimal", $"statement.GetDecimal({index})"),
      "bool" => ("Boolean", $"statement.GetBoolean({index})"),
      "string" => ("Text", $"statement.GetString({index})"),
      "byte[]" => ("Blob", $"statement.GetBlob({index})"),
      "global::System.Guid" => ("Uuid", $"statement.GetValue({index}).Guid"),
      "global::System.DateOnly" => ("Date", $"statement.GetValue({index}).DateValue"),
      "global::System.TimeOnly" => ("Time", $"statement.GetValue({index}).TimeValue"),
      "global::System.DateTime" => ("Timestamp", $"statement.GetValue({index}).TimestampValue"),
      _ => (null, null)
    };
  }

  internal static bool Scalar(ITypeSymbol type) => Getter(type, "0").Read != null;

  public static string Generate(ITypeSymbol symbol, string type, Compilation compilation)
  {
    if (Open(symbol))
      throw new NotSupportedException("use a concrete type argument at the call site");
    if (!CanName(symbol, compilation))
      throw new NotSupportedException("the result type must be accessible from generated code in this assembly");

    var scalarConverter = Converter.Find(symbol, compilation);
    bool scalar = scalarConverter != null || Scalar(symbol);
    bool tuple = symbol.IsTupleType;
    var args = new List<string>();
    var fields = scalar ? new List<Field> { new("value", symbol, null) }
      : tuple ? ((INamedTypeSymbol)symbol).TupleElements.Select(e => new Field(e.Name, e.Type, null)).ToList()
      : Fields(symbol, compilation, args);
    var code = new StringBuilder();
    if (!scalar && !tuple)
      for (int i = 0; i < fields.Count; i++) code.AppendLine($"    int c{i};");
    code.AppendLine("    public void Bind(Statement statement)");
    code.AppendLine("    {");
    if (scalar)
      code.AppendLine("      if (statement.ColumnCount != 1) throw new InvalidOperationException(\"A scalar query requires exactly one column.\");");
    if (tuple)
      code.AppendLine($"      if (statement.ColumnCount != {fields.Count}) throw new InvalidOperationException(\"The tuple requires exactly {fields.Count} columns.\");");
    var setters = new List<string>();
    List<string>? baseSetters = null;
    for (int i = 0; i < fields.Count; ++i)
    {
      var field = fields[i];
      var index = scalar || tuple ? $"{i}" : $"c{i}";
      var converter = scalar ? scalarConverter : Converter.Find(field.Type, compilation);
      var (sql, read) = Getter(converter?.Storage ?? field.Type, index);
      if (read == null)
        throw new NotSupportedException($"column '{field.Name}' uses unsupported type '{field.Type}'");
      if (converter != null) read = converter.Read(read);
      if (!scalar && !tuple)
        code.AppendLine($"      {index} = Ordinal(statement, {SymbolDisplay.FormatLiteral(field.Name, true)});");
      code.AppendLine($"      CheckType(statement, {index}, SqlType.{sql});");
      bool optional = field.Type.IsReferenceType
        ? scalar || field.Type.NullableAnnotation != NullableAnnotation.NotAnnotated
        : !SymbolEqualityComparer.Default.Equals(field.Type, Underlying(field.Type));
      var missing = optional ? "null!" : $"throw UnexpectedNull(statement, {index})";
      // GetString and GetBlob already return null for NULL: one call per value.
      var value = converter == null && sql is "Text" or "Blob" && field.Type.IsReferenceType
        ? optional ? read : $"({read} ?? {missing})"
        : $"statement.IsNull({index}) ? {missing} : {read}";
      if (field.BaseType != null)
        (baseSetters ??= new()).Add($"      (({field.BaseType})result).@{field.Property} = {value};");
      else if (field.Property != null) setters.Add($"@{field.Property} = {value}");
      else args.Add(field.Argument == null ? value : $"@{field.Argument}: {value}");
    }
    code.AppendLine("    }");
    var expression = scalar ? args[0] : tuple && args.Count > 1 ? $"({string.Join(", ", args)})" : $"new {type}({string.Join(", ", args)})";
    if (setters.Count > 0) expression += " { " + string.Join(", ", setters) + " }";
    if (baseSetters == null)
      code.AppendLine($"    public {type} Read(Statement statement) => {expression};");
    else
    {
      code.AppendLine($"    public {type} Read(Statement statement)");
      code.AppendLine("    {");
      code.AppendLine($"      var result = {expression};");
      foreach (var setter in baseSetters) code.AppendLine(setter);
      code.AppendLine("      return result;");
      code.AppendLine("    }");
    }
    return code.ToString();
  }
}
