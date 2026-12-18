using System.Diagnostics;
using System.Reflection;

namespace ZoneTree.Sql.UnitTests;

/// <summary>How the engine was compiled: tests of allocations and stack depth need optimized code.</summary>
static class EngineBuild
{
  /// <summary>True when the engine runs unoptimized, as in a Debug build.</summary>
  public static readonly bool Unoptimized =
      typeof(ZoneTreeSqlDatabase).Assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled == true;
}
