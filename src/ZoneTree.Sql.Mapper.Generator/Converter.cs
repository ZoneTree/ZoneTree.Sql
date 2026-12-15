#nullable enable
using Microsoft.CodeAnalysis;

namespace ZoneTree.Sql.Mapper.Generator;

// Resolve a single conversion at generation time. The native scalar reader and
// binder still own type checks, integer narrowing and all SQL representations.
sealed class Converter(ITypeSymbol model, ITypeSymbol storage)
{
  internal readonly ITypeSymbol Storage = storage;
  readonly string types = $"<{MapperGenerator.ConverterType(model)}, {MapperGenerator.TypeName(storage)}>";

  internal bool AcceptsImplicitConversion => model.GetMembers("op_Implicit").OfType<IMethodSymbol>()
    .Any(op => SymbolEqualityComparer.Default.Equals(RowReader.Underlying(op.ReturnType), model));

  internal static Converter? Find(ITypeSymbol symbol, Compilation compilation)
  {
    if (RowReader.Underlying(symbol) is not INamedTypeSymbol type || type.SpecialType != SpecialType.None)
      return null;

    Converter? converter = null;
    foreach (var contract in type.AllInterfaces)
    {
      if (contract.Name != "ISqlConverter" || contract.Arity != 2 ||
          !SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition,
            compilation.GetTypeByMetadataName("ZoneTree.Sql.Mapper.ISqlConverter`2"))) continue;

      if (converter != null)
        throw new NotSupportedException($"'{type}' must declare exactly one SQL conversion");
      if (!SymbolEqualityComparer.Default.Equals(type, contract.TypeArguments[0]))
        throw new NotSupportedException($"the first ISqlConverter argument must be '{type}'");
      if (!RowReader.CanName(type, compilation))
        throw new NotSupportedException($"converter '{type}' must be a concrete accessible type");

      var storage = contract.TypeArguments[1];
      if (storage.NullableAnnotation == NullableAnnotation.Annotated ||
          !SymbolEqualityComparer.Default.Equals(storage, RowReader.Underlying(storage)) ||
          !RowReader.Scalar(storage))
        throw new NotSupportedException($"'{type}' must convert to one non-nullable native scalar, not '{storage}'");
      converter = new Converter(type, storage);
    }
    return converter;
  }

  internal string Read(string value) => $"FromSql{types}({value})";

  internal string ToStorage(string expression) => Parameters.Native(Storage, $"ToSql{types}({expression})");

  internal string Write(ITypeSymbol source, string expression, int index)
  {
    string Bind(string value) => $"(SqlArg)({ToStorage(value)})";
    if (source.IsValueType && SymbolEqualityComparer.Default.Equals(source, model))
      return Bind(expression);
    // Evaluate a nullable property exactly once, including a user-defined getter.
    string local = "present" + index;
    return $"{expression} is {{ }} {local} ? {Bind(local)} : SqlArg.Null";
  }
}
