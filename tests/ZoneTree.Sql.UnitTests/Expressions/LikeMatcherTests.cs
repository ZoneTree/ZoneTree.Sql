using System.Text;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.UnitTests.Expressions;

/// <summary>
/// Checks the byte searches for LIKE patterns whose only wildcard is % against the matcher that walks
/// characters, which an ESCAPE character the pattern never uses selects with the same meaning.
/// </summary>
public sealed class LikeMatcherTests
{
  [Test]
  public void PercentOnlyPatternsMatchAsTheCharacterMatcherDoes()
  {
    // Letters of both cases, a byte next to the letter range, é and É (which ASCII folding leaves
    // apart), and two characters whose UTF-8 ends with the same continuation byte.
    string[] pieces = ["a", "B", "b", "A", "ab", "AB", "@", "é", "É", "€", "¬"];
    var random = new Random(31);
    var matches = 0;
    for (var round = 0; round < 20_000; ++round)
    {
      var pattern = new StringBuilder();
      var parts = random.Next(0, 7);
      for (var k = 0; k < parts; ++k)
        pattern.Append(random.Next(3) == 0 ? "%" : pieces[random.Next(pieces.Length)]);
      var text = new StringBuilder();
      var length = random.Next(0, 9);
      for (var k = 0; k < length; ++k)
        text.Append(pieces[random.Next(pieces.Length)]);
      var bytes = Encoding.UTF8.GetBytes(text.ToString());
      foreach (var caseSensitive in new[] { false, true })
      {
        var bySearch = LikeMatcher.Create(LikeKind.Like, pattern.ToString(), -1, caseSensitive).IsMatch(bytes);
        var byCharacters = LikeMatcher.Create(LikeKind.Like, pattern.ToString(), '!', caseSensitive).IsMatch(bytes);
        Assert.That(bySearch, Is.EqualTo(byCharacters), $"'{text}' LIKE '{pattern}', case-sensitive {caseSensitive}");
        matches += bySearch ? 1 : 0;
      }
    }
    // The random cases must match often enough to test both outcomes.
    Assert.That(matches, Is.GreaterThan(2_000));
  }

  [TestCase("%special%requests%", "packages special requests sleep", true)]
  [TestCase("%special%requests%", "requests special", false)]
  [TestCase("%special%requests%", "SPECIAL REQUESTS", true)]
  [TestCase("%special%requests%", "specialrequests", true)]
  [TestCase("%ab%ab%", "aab", false)]
  [TestCase("%ab%ab%", "abab", true)]
  [TestCase("a%a", "a", false)]
  [TestCase("a%a", "aa", true)]
  [TestCase("ab%%cd", "abcd", true)]
  [TestCase("%", "", true)]
  [TestCase("", "", true)]
  [TestCase("", "a", false)]
  public void PiecesMatchInOrderWithoutOverlap(string pattern, string text, bool expected) =>
      Assert.That(LikeMatcher.Create(LikeKind.Like, pattern, -1, false).IsMatch(Encoding.UTF8.GetBytes(text)), Is.EqualTo(expected));
}
