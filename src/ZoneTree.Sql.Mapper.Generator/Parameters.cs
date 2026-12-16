#nullable enable
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.Mapper.Generator;

// Tuple elements bind by position. Object properties bind by SQL name, never
// reflection order or declaration order. The same rules apply to a batch row.
sealed class Parameters
{
  readonly List<(string? Name, string Value, bool? IsList)> members = new();
  internal readonly string Type;
  internal readonly string Signature;

  internal static bool AcceptsImplicitConversion(ITypeSymbol type)
  {
    var model = RowReader.Underlying(type);
    return model.GetMembers("op_Implicit").OfType<IMethodSymbol>()
      .Any(op => SymbolEqualityComparer.Default.Equals(RowReader.Underlying(op.ReturnType), model));
  }

  internal static bool IsValue(ITypeSymbol symbol) =>
    RowReader.Scalar(symbol) || RowReader.Underlying(symbol).SpecialType == SpecialType.System_Char ||
    symbol.ToDisplayString() is "ZoneTree.Sql.Mapper.SqlArg" or "ZoneTree.Sql.Types.SqlValue";

  internal Parameters(ITypeSymbol symbol, Compilation compilation)
  {
    if (!RowReader.CanName(symbol, compilation))
      throw new NotSupportedException("use a concrete, accessible parameter type");

    Type = MapperGenerator.TypeName(symbol);
    Signature = MapperGenerator.TypeName(symbol.WithNullableAnnotation(NullableAnnotation.NotAnnotated), nullable: true);
    bool Add(ITypeSymbol type, string value, string? name = null)
    {
      var scalar = IsValue(type) ? Native(type, value) : Converter.Find(type, compilation)?.Write(type, value, members.Count);
      var binding = scalar ?? Collection(type, value, compilation);
      var isList = Shape(type, scalar == null);
      if (binding == null)
      {
        // Match positional arguments before considering the row's properties.
        // A user-defined SqlArg conversion can return either a scalar or a list.
        if (compilation.GetTypeByMetadataName("ZoneTree.Sql.Mapper.SqlArg") is not { } arg ||
            !compilation.ClassifyCommonConversion(type, arg).IsImplicit)
          return false;
        binding = $"AsArgument({value}!)";
        isList = null;
      }
      if (name != null && members.Any(m => string.Equals(name, m.Name, StringComparison.OrdinalIgnoreCase)))
        throw new NotSupportedException($"more than one property maps to '{name}'");
      members.Add((name, binding, isList));
      return true;
    }

    if (Add(symbol, "row")) return;
    if (symbol is INamedTypeSymbol { IsTupleType: true } tuple)
    {
      foreach (var element in tuple.TupleElements)
        if (!Add(element.Type, $"row.Item{members.Count + 1}"))
          throw new NotSupportedException($"unsupported parameter type '{element.Type}'");
    }
    else if (symbol is INamedTypeSymbol model)
    {
      foreach (var (property, name) in RowReader.Properties(model))
      {
        if (RowReader.Ignored(property) || property.GetMethod == null || !compilation.IsSymbolAccessibleWithin(property.GetMethod, compilation.Assembly))
          continue;
        var baseType = RowReader.HiddenBase(model, property, compilation);
        var receiver = baseType == null ? "row" : $"(({baseType})row)";
        Add(property.Type, receiver + ".@" + property.Name, name);
      }
    }
    if (members.Count == 0)
      throw new NotSupportedException("use a record or class with readable SQL value properties, or a tuple");
  }

  // Use covariance so a single overload accepts List<string>, List<string?>
  // and read-only views. The concrete implementation may itself be private.
  internal static string CollectionType(ITypeSymbol type, Compilation compilation)
  {
    var element = CallSite.Element(compilation, type, true)!;
    if (!RowReader.CanName(element, compilation))
      throw new NotSupportedException("use a collection with a concrete accessible element type");
    if (element.IsReferenceType || !RowReader.CanName(type, compilation))
    {
      var item = MapperGenerator.ConverterType(element) + (element.IsReferenceType ? "?" : "");
      return $"global::System.Collections.Generic.IReadOnlyList<{item}>?";
    }
    return MapperGenerator.ConverterType(type, element) + (type.IsReferenceType ? "?" : "");
  }

  internal static string? Collection(ITypeSymbol type, string value, Compilation compilation)
  {
    // Strings and byte[] stay scalar. ExecuteMany discovers the row type first,
    // so only a member of a row (or a row which is itself a list) gets here.
    if (IsValue(type) || type is IArrayTypeSymbol { Rank: > 1 }) return null;
    var element = CallSite.Element(compilation, type, true);
    if (element == null) return null;
    var converter = Converter.Find(element, compilation);
    if (converter == null && !RowReader.Scalar(element)) return null;
    var storage = converter?.Storage ?? RowReader.Underlying(element);
    if (converter == null && storage.TypeKind != TypeKind.Enum && storage.SpecialType != SpecialType.System_SByte)
      return $"SqlArg.List({value}!)";
    string Convert(string item) => converter?.ToStorage(item) ?? Native(storage, item);
    string expression = Convert("item");
    if (element.IsReferenceType || !SymbolEqualityComparer.Default.Equals(element, RowReader.Underlying(element)))
    {
      string target = IntegerCast(storage) ? "long" :
        storage.SpecialType == SpecialType.System_Single ? "double" : MapperGenerator.TypeName(storage);
      expression = $"item is {{ }} present ? {Convert("present")} : ({target}?)null";
    }
    return $"SqlArg.List({value}!, static item => {expression})";
  }

  static bool IntegerCast(ITypeSymbol type) => type.TypeKind == TypeKind.Enum ||
    type.SpecialType is SpecialType.System_UInt64 or SpecialType.System_UInt32 or SpecialType.System_Byte or
      SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16;

  internal static string Native(ITypeSymbol type, string value)
  {
    var underlying = RowReader.Underlying(type);
    string nullable = SymbolEqualityComparer.Default.Equals(type, underlying) ? "" : "?";
    if (IntegerCast(underlying))
      return $"checked((long{nullable}){value})";
    if (underlying.SpecialType == SpecialType.System_Single) return $"(double{nullable}){value}";
    return value;
  }

  // An explicit SqlArg can carry either shape. Only diagnose known mismatches.
  internal static bool? Shape(ITypeSymbol type, bool list) =>
    type.ToDisplayString() == "ZoneTree.Sql.Mapper.SqlArg" ? null : list;

  internal static void ValidateShape(ParameterExpr p, bool? list)
  {
    if (list == null || p.IsList == list) return;
    var name = p.Name ?? "?" + p.Index;
    throw new NotSupportedException(p.IsList ? $"IN {name} requires a collection" : $"use IN {name} for a collection parameter");
  }

  internal void Validate(IEnumerable<ParameterExpr> parameters)
  {
    int count = 0;
    foreach (var p in parameters)
    {
      count = Math.Max(count, p.Index);
      var field = p.Index - 1;
      if (members[0].Name != null)
      {
        if (p.Name == null)
          throw new NotSupportedException("use named placeholders such as @Id with object parameters");
        field = members.FindIndex(m => string.Equals(m.Name, p.Name.Substring(1), StringComparison.OrdinalIgnoreCase));
        if (field < 0)
          throw new NotSupportedException($"no supported readable property for '{p.Name}'");
      }
      if (field < members.Count) ValidateShape(p, members[field].IsList);
    }
    if (members[0].Name == null && members.Count != count)
      throw new NotSupportedException($"SQL takes {count} values, but the row supplies {members.Count}");
    if (count == 0)
      throw new NotSupportedException("the SQL has no parameters");
  }

  internal void Emit(StringBuilder code, int id)
  {
    var names = members[0].Name == null ? "null" :
      "[" + string.Join(", ", members.Select(m => SymbolDisplay.FormatLiteral(m.Name!, true))) + "]";
    code.AppendLine($"  sealed class Parameters{id}(string sql) : Inputs<{Type}>(sql, {names}, {members.Count})");
    code.AppendLine("  {");
    code.AppendLine($"    protected override SqlArg Get(in {Type} row, int field) => field switch");
    code.AppendLine("    {");
    for (int i = 0; i < members.Count; ++i)
      code.AppendLine($"      {i} => {members[i].Value},");
    code.AppendLine("      _ => throw new InvalidOperationException()");
    code.AppendLine("    };");
    code.AppendLine("  }");
  }
}
