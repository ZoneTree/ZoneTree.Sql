extern alias generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using generator::ZoneTree.Sql.Mapper.Generator;

namespace ZoneTree.Sql.Mapper.Tests;

public class GeneratorTests
{
  [TestCase("Func<string, Child, long> run = session.ExecuteCommand;")]
  [TestCase("var db = session.Query<int>(sql).ConvertAll(_ => session)[0]; Func<string, Child, long> run = db.ExecuteCommand;")]
  [TestCase("Func<ZoneTreeSqlSession, string, Child, long> run = EmbeddedQueries.ExecuteCommand;")]
  [TestCase("EmbeddedQueries.ExecuteCommand(session, sql, new Child());")]
  public void IndirectCallsCannotBorrowAnotherModelsBinder(string usage)
  {
    var tree = CSharpSyntaxTree.ParseText($$"""
      using System;
      using ZoneTree.Sql.Mapper;
      namespace ZoneTree.Sql.Mapper { public struct SqlArg { } }
      namespace ZoneTree.Sql
      {
          public class ZoneTreeSqlSession { }
          public class Parent { public int Id { get; set; } }
          public class Child : Parent { public new int Id { get; set; } }
          public class Test
          {
              void Run(ZoneTreeSqlSession session, string sql)
              {
                  session.ExecuteCommand(sql, new Parent());
                  {{usage}}
              }
          }
      }
      """);
    var compilation = CSharpCompilation.Create("Example", [tree],
        [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
    var driver = CSharpGeneratorDriver.Create(new MapperGenerator()).RunGenerators(compilation);
    var error = driver.GetRunResult().Diagnostics.Single();
    Assert.That(error.Id, Is.EqualTo("ZTM006"), error.GetMessage());
    Assert.That(error.Location.SourceTree, Is.SameAs(tree));
    Assert.That(error.Severity, Is.EqualTo(DiagnosticSeverity.Error));
  }

  [Test]
  public void InitiallyValidExtensionMethodGroupCannotSwitchToGeneratedBaseOverload()
  {
    var tree = CSharpSyntaxTree.ParseText("""
      using System;
      using ZoneTree.Sql;
      using ZoneTree.Sql.Mapper;
      using Other;
      namespace ZoneTree.Sql.Mapper { public struct SqlArg { } }
      namespace ZoneTree.Sql { public class ZoneTreeSqlSession { } }
      namespace Other
      {
          public static class Extensions
          {
              public static long ExecuteCommand(this ZoneTreeSqlSession s, string sql, object key) => -1;
          }
      }
      public class Parent { public int Id { get; set; } }
      public class Child : Parent { public new int Id { get; set; } }
      public class Test
      {
          void Run(ZoneTreeSqlSession session)
          {
              Func<string, Child, long> run = session.ExecuteCommand;
          }
      }
      """);
    // In a different file the competing extension is out of scope.
    var setup = CSharpSyntaxTree.ParseText("""
      using ZoneTree.Sql;
      using ZoneTree.Sql.Mapper;
      public class Setup
      {
          void Seed(ZoneTreeSqlSession s, string sql) => s.ExecuteCommand(sql, new Parent());
      }
      """);
    var compilation = CSharpCompilation.Create("Example", [tree],
        [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
    var driver = CSharpGeneratorDriver.Create(new MapperGenerator());
    Assert.That(driver.RunGenerators(compilation).GetRunResult().Diagnostics, Is.Empty);
    var error = driver.RunGenerators(compilation.AddSyntaxTrees(setup)).GetRunResult().Diagnostics.Single();
    Assert.That(error.Id, Is.EqualTo("ZTM006"));
    Assert.That(error.Location.SourceTree, Is.SameAs(tree));
  }

  [Test]
  public void OtherSessionExtensionsKeepTheirOwnSignatures()
  {
    var tree = CSharpSyntaxTree.ParseText("""
      using System;
      using ZoneTree.Sql.Mapper;
      namespace ZoneTree.Sql.Mapper { public struct SqlArg { } }
      namespace ZoneTree.Sql
      {
          public class ZoneTreeSqlSession { }
          public static class OtherExtensions
          {
              public static int Query<T>(this ZoneTreeSqlSession session, int n) => n;
              public static bool ExecuteCommand(this ZoneTreeSqlSession session, double n) => true;
              static void Run(ZoneTreeSqlSession session)
              {
                  _ = session.Query<object>(43);
                  Func<double, bool> run = session.ExecuteCommand;
                  _ = session.Query<int>("SELECT 1");
              }
          }
      }
      """);
    var compilation = CSharpCompilation.Create("Example", [tree],
        [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
    var driver = CSharpGeneratorDriver.Create(new MapperGenerator()).RunGenerators(compilation);
    Assert.That(driver.GetRunResult().Diagnostics, Is.Empty);
  }

  [TestCase("session.Query<Two>(sql)", "ZTM001", "same column")]
  [TestCase("session.ExecuteCommand(sql, new Two())", "ZTM004", "more than one property")]
  [TestCase("session.ExecuteCommand(sql, missing[0])", "ZTM004", "could not resolve the type")]
  [TestCase("session.Query<Excluded>(sql)", "ZTM001", "NotMapped")]
  [TestCase("session.Query<RequiredCtor>(sql)", "ZTM001", "SetsRequiredMembers")]
  [TestCase("session.Query<RequiredIgnored>(sql)", "ZTM001", "cannot be initialized")]
  [TestCase("session.Query<RequiredField>(sql)", "ZTM001", "required field")]
  [TestCase("session.Query<HiddenInit>(sql)", "ZTM001", "hidden property")]
  [TestCase("session.Query<int>(sql, new[] { Hidden.One })", "ZTM004", "accessible element type")]
  public void InvalidMembersAndInputsAreReportedAtTheCallSite(string call, string id, string reason)
  {
    var tree = CSharpSyntaxTree.ParseText($$"""
      using System.ComponentModel.DataAnnotations.Schema;
      namespace System.ComponentModel.DataAnnotations.Schema
      {
          public class NotMappedAttribute : System.Attribute { }
      }
      namespace ZoneTree.Sql.Mapper { public struct SqlArg { } }
      namespace ZoneTree.Sql
      {
          public class ZoneTreeSqlSession { }
          public class Two { public int Id { get; set; } public int ID { get; set; } }
          public record Excluded(int Id, [property: NotMapped] int Secret);
          public class RequiredCtor
          {
              public required int Id { get; init; }
              public RequiredCtor(int id) { Id = id; }
          }
          public class RequiredIgnored
          {
              public int Id { get; init; }
              [NotMapped] public required string Name { get; init; }
          }
          public class RequiredField { public required int Id; }
          public class InitBase { public int Id { get; init; } }
          public class HiddenInit : InitBase { [NotMapped] public new int Id; }
          public class Test
          {
              private enum Hidden { One }
              void Run(ZoneTreeSqlSession session, string sql) => {{call}};
          }
      }
      """);
    var compilation = CSharpCompilation.Create("Example", [tree],
        [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
    var driver = CSharpGeneratorDriver.Create(new MapperGenerator()).RunGenerators(compilation);
    var error = driver.GetRunResult().Diagnostics.Single();
    Assert.That(error.Id, Is.EqualTo(id), error.GetMessage());
    Assert.That(error.GetMessage(), Does.Contain(reason));
    Assert.That(error.Location.SourceTree, Is.SameAs(tree));
    Assert.That(error.Severity, Is.EqualTo(DiagnosticSeverity.Error));
  }

  [TestCase("ISqlConverter<Key, object>", "non-nullable native scalar")]
  [TestCase("ISqlConverter<Key, long?>", "non-nullable native scalar")]
  [TestCase("ISqlConverter<Key, string?>", "non-nullable native scalar")]
  [TestCase("ISqlConverter<Key, Other>", "non-nullable native scalar")]
  [TestCase("ISqlConverter<Key, int>, ISqlConverter<Key, long>", "exactly one")]
  [TestCase("ISqlConverter<Other, long>", "first ISqlConverter argument")]
  public void InvalidConverterIsDiagnosedOnReadsAndWrites(string contracts, string reason)
  {
    var tree = CSharpSyntaxTree.ParseText($$"""
      #nullable enable
      namespace ZoneTree.Sql.Mapper
      {
          public interface ISqlConverter<T, TStorage> { }
          public struct SqlArg { }
      }
      namespace ZoneTree.Sql
      {
          using ZoneTree.Sql.Mapper;
          public class ZoneTreeSqlSession { }
          public struct Other : ISqlConverter<Other, long> { }
          public struct Key : {{contracts}} { }
          public class Test
          {
              void Run(ZoneTreeSqlSession session, Key key)
              {
                  session.QuerySingle<Key>("SELECT 1");
                  session.ExecuteCommand("DELETE FROM t WHERE id = ?1", key);
              }
          }
      }
      """);
    var compilation = CSharpCompilation.Create("Example", [tree],
        [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
    var driver = CSharpGeneratorDriver.Create(new MapperGenerator()).RunGenerators(compilation);
    var errors = driver.GetRunResult().Diagnostics;
    Assert.That(errors.Select(e => e.Id), Is.EquivalentTo(new[] { "ZTM001", "ZTM004" }));
    foreach (var error in errors)
      Assert.That(error.GetMessage(), Does.Contain(reason));
  }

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
  [TestCase("session.Query<int>(\"SELECT 1 IN ?1\", rows)", null, null)]
  [TestCase("session.Query<int>(\"SELECT 1 IN (?1)\", rows)", "ZTM005", "use IN ?1")]
  [TestCase("session.Query<int>(\"SELECT 1 IN ?1\", 1)", "ZTM005", "requires a collection")]
  [TestCase("session.Query<int>(\"SELECT 1 IN @Id\", filter)", "ZTM005", "requires a collection")]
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
