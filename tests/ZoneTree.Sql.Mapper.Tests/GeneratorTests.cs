using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ZoneTree.Sql.Mapper.Generator;

namespace ZoneTree.Sql.Mapper.Tests;

public class GeneratorTests
{
  [TestCase("T", "concrete type")]
  [TestCase("PrivateRow", "accessible")]
  [TestCase("BadMember", "unsupported type")]
  [TestCase("Ambiguous", "constructor")]
  [TestCase("object", "supported scalar")]
  public void UnsupportedRowFailsAtCallSite(string result, string reason)
  {
    var source = $$"""
      namespace ZoneTree.Sql
      {
          public class ZoneTreeSqlSession { }
          public class Test
          {
              private record PrivateRow(int Id);
              public record BadMember(object Value);
              public class Ambiguous
              {
                  public Ambiguous(int id) {}
                  public Ambiguous(string name) {}
              }

              void Run<T>(ZoneTreeSqlSession session) => session.Query<{{result}}>("SELECT 1");
          }
      }
      """;
    var tree = CSharpSyntaxTree.ParseText(source);
    var compilation = CSharpCompilation.Create("Example", [tree],
        [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
    var driver = CSharpGeneratorDriver.Create(new MapperGenerator()).RunGenerators(compilation);
    var error = driver.GetRunResult().Diagnostics.Single();
    Assert.That(error.Id, Is.EqualTo("ZTM001"));
    Assert.That(error.Severity, Is.EqualTo(DiagnosticSeverity.Error));
    Assert.That(error.GetMessage(), Does.Contain(reason));
    Assert.That(source.Substring(error.Location.SourceSpan.Start, error.Location.SourceSpan.Length), Is.EqualTo(result));
  }
}
