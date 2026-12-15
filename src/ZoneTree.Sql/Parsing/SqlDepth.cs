using System.Runtime.CompilerServices;

namespace ZoneTree.Sql.Parsing;

/// <summary>
/// How deeply a statement may nest, so that no SQL text overflows the stack of the thread that parses, binds,
/// plans or runs it, a thread pool's included. The parser counts the nesting of the text, and the binder that of
/// the statement it binds, views and CTEs included, against <see cref="Max"/>, as SQLite counts the depth of an
/// expression. Each function that recurses on a statement's shape also checks the thread's stack, for a thread
/// with less of it than the limit allows for. Both fail with SQLite's error.
/// </summary>
internal static class SqlDepth
{
  /// <summary>The deepest a statement may nest; docs/design.md §7 measures what a level takes.</summary>
  public const int Max = 400;

  /// <summary>SQLite's message for an expression past its depth limit.</summary>
  public static string Message => $"Expression tree is too large (maximum depth {Max})";

  /// <summary>Fails as nesting past <see cref="Max"/> does when the thread's stack runs low.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static void EnsureStack()
  {
#if NETSTANDARD2_0
    RuntimeHelpers.EnsureSufficientExecutionStack();
#else
    if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
      throw TooDeep();
#endif
  }

  /// <summary>The error of a statement nested too deeply.</summary>
  [MethodImpl(MethodImplOptions.NoInlining)]
  public static ZoneTreeSqlException TooDeep() => ZoneTreeSqlException.Error(Message);
}
