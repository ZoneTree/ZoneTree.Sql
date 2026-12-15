// The compiler uses the syntax tree only. Keep the engine and host APIs out of Roslyn.
namespace ZoneTree.Sql
{
  public enum ZoneTreeSqlDatabaseRole { Read = 1, Write, Owner }
  public enum ZoneTreeSqlErrorCode { Error }
  public class ZoneTreeSqlException(ZoneTreeSqlErrorCode code, string message) : Exception(message)
  {
    public ZoneTreeSqlErrorCode Code => code;
    internal static ZoneTreeSqlException Error(string message) => new(ZoneTreeSqlErrorCode.Error, message);
  }
}

namespace ZoneTree.Sql.Parsing
{
  static class AsciiChar
  {
    internal static bool IsAsciiLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    internal static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';
    internal static bool IsAsciiLetterOrDigit(char c) => IsAsciiLetter(c) || IsAsciiDigit(c);
    internal static bool IsAsciiHexDigit(char c) => IsAsciiDigit(c) || c is >= 'a' and <= 'f' or >= 'A' and <= 'F';
  }
}
