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
  readonly List<(string? Name, string Value)> members = new();
  internal readonly string Type;

  internal static bool IsValue(ITypeSymbol symbol) =>
    RowReader.Scalar(symbol) || symbol.ToDisplayString() is "ZoneTree.Sql.Mapper.SqlArg" or "ZoneTree.Sql.Types.SqlValue";

  internal Parameters(ITypeSymbol symbol, Compilation compilation)
  {
    if (symbol.IsRefLikeType || RowReader.Open(symbol) || !compilation.IsSymbolAccessibleWithin(symbol, compilation.Assembly) ||
        symbol is INamedTypeSymbol { IsFileLocal: true } or { IsAnonymousType: true })
      throw new NotSupportedException("use a concrete, accessible parameter type");

    Type = MapperGenerator.TypeName(symbol);
    string? Bind(ITypeSymbol type, string value) => IsValue(type) ? Native(type, value)
      : Converter.Find(type, compilation)?.Write(type, value, members.Count);

    if (Bind(symbol, "row") is { } scalar)
      members.Add((null, scalar));
    else if (symbol is INamedTypeSymbol { IsTupleType: true } tuple)
    {
      foreach (var element in tuple.TupleElements)
        members.Add((null, Bind(element.Type, $"row.Item{members.Count + 1}")
          ?? throw new NotSupportedException($"unsupported parameter type '{element.Type}'")));
    }
    else if (symbol is INamedTypeSymbol model)
    {
      foreach (var (property, name) in RowReader.Properties(model))
      {
        if (RowReader.Ignored(property) || property.GetMethod == null || !compilation.IsSymbolAccessibleWithin(property.GetMethod, compilation.Assembly))
          continue;
        var value = Bind(property.Type, "row.@" + property.Name);
        if (value == null) continue;
        if (members.Any(m => string.Equals(name, m.Name, StringComparison.OrdinalIgnoreCase)))
          throw new NotSupportedException($"more than one property maps to '{name}'");
        members.Add((name, value));
      }
    }
    if (members.Count == 0)
      throw new NotSupportedException("use a record or class with readable SQL value properties, or a tuple");
  }

  internal static string Native(ITypeSymbol type, string value)
  {
    var underlying = RowReader.Underlying(type);
    string nullable = SymbolEqualityComparer.Default.Equals(type, underlying) ? "" : "?";
    if (underlying.TypeKind == TypeKind.Enum || underlying.SpecialType is SpecialType.System_UInt64 or
        SpecialType.System_UInt32 or SpecialType.System_Byte or SpecialType.System_SByte or
        SpecialType.System_Int16 or SpecialType.System_UInt16)
      return $"checked((long{nullable}){value})";
    if (underlying.SpecialType == SpecialType.System_Single) return $"(double{nullable}){value}";
    return value;
  }

  internal void Validate(IEnumerable<ParameterExpr> parameters)
  {
    int count = 0;
    foreach (var p in parameters)
    {
      count = Math.Max(count, p.Index);
      if (members[0].Name == null) continue;
      if (p.Name == null)
        throw new NotSupportedException("use named placeholders such as @Id with object parameters");
      if (!members.Any(m => string.Equals(m.Name, p.Name.Substring(1), StringComparison.OrdinalIgnoreCase)))
        throw new NotSupportedException($"no supported readable property for '{p.Name}'");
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
