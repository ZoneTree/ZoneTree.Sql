extern alias generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using generator::ZoneTree.Sql.Mapper.Generator;

namespace ZoneTree.Sql.Mapper.Tests;

public class GeneratorTests
{
  [Test]
  public void TupleNullabilityCannotDependOnSourceOrder()
  {
    var tree = CSharpSyntaxTree.ParseText("""
      #nullable enable
      namespace ZoneTree.Sql
      {
          public class ZoneTreeSqlSession { }
          public class Test
          {
              void Run(ZoneTreeSqlSession session)
              {
                  session.Query<(int, string?)>("SELECT 1, NULL");
                  session.Query<(int Id, string Name)>("SELECT 1, 'A'");
              }
          }
      }
      """);
    var compilation = CSharpCompilation.Create("Example", [tree],
        [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
    var driver = CSharpGeneratorDriver.Create(new MapperGenerator()).RunGenerators(compilation);
    var error = driver.GetRunResult().Diagnostics.Single();
    Assert.That(error.Id, Is.EqualTo("ZTM001"));
    Assert.That(error.GetMessage(), Does.Contain("nullability"));
  }

  [TestCase("session.Query<int>(\"SELECT (\")", "ZTM002", "incomplete input")]
  [TestCase("session.Query<int>(\"SELECT 'unclosed\")", "ZTM002", "unrecognized token")]
  [TestCase("session.Query<int>(\"SELECT ?0\")", "ZTM002", "variable number")]
  [TestCase("session.ExecuteCommand(\"DELETE FROM t WHERE id = ?2\", 4)", "ZTM003", "Expected 2")]
  [TestCase("session.QueryInto<int>(\"SELECT ?\", rows)", "ZTM003", "received 0")]
  [TestCase("session.QueryMultiple<int, int>(\"SELECT ?; SELECT ?\", 1)", "ZTM003", "Expected 2")]
  [TestCase("session.QueryMultiple<int, int>(\"SELECT 1; DELETE FROM t\")", "ZTM005", "SELECT or VALUES")]
  [TestCase("session.Query<int>(\"SELECT @missing\", filter)", "ZTM005", "@missing")]
  [TestCase("session.ExecuteMany<int>(\"SELECT ?\", rows)", "ZTM005", "INSERT")]
  [TestCase("session.Query<int>(\"SELECT @Id\", new { Id = 1 })", "ZTM004", "accessible")]
  [TestCase("session.Query<int>(sql)", null, null)]
  [TestCase("session.Query<int>(\"SELECT 1 /* ? */ + ?1 + ?1 -- ?2\", 1)", null, null)]
  [TestCase("session.Query<int>(\"SELECT 'a;?1', ?1, x'01', 0x7f\", 1)", null, null)]
  [TestCase("session.Query<int>(\"SELECT @Id, @Id\", filter)", null, null)]
  [TestCase("session.Query<int>(\"SELECT ?\" + \"1\", 3)", null, null)]
  [TestCase("session.QueryMultiple<int, int>(\"SELECT ?; SELECT ?1\", 3)", null, null)]
  public void ValidatesOnlyKnownSqlAndArguments(string call, string? id, string? reason)
  {
    var source = $$"""
      namespace ZoneTree.Sql.Mapper { public struct SqlArg { } }
      namespace ZoneTree.Sql
      {
          public class ZoneTreeSqlSession { }
          public class Filter { public int Id { get; set; } }
          public class Test
          {
              void Run(ZoneTreeSqlSession session, string sql, int[] rows, Filter filter) => {{call}};
          }
      }
      """;
    var tree = CSharpSyntaxTree.ParseText(source);
    var compilation = CSharpCompilation.Create("Example", [tree],
        [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
    var driver = CSharpGeneratorDriver.Create(new MapperGenerator()).RunGenerators(compilation);
    var diagnostics = driver.GetRunResult().Diagnostics;
    if (id == null)
    {
      Assert.That(diagnostics, Is.Empty);
      return;
    }
    var diagnostic = diagnostics.Single();
    Assert.That(diagnostic.Id, Is.EqualTo(id), diagnostic.GetMessage());
    Assert.That(diagnostic.GetMessage(), Does.Contain(reason));
    Assert.That(diagnostic.Severity, Is.EqualTo(id == "ZTM004" ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning));
    Assert.That(diagnostic.Location.IsInSource, Is.True);
  }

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
