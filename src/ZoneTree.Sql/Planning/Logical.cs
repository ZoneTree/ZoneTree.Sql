using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Planning;

/// <summary>A column of a plan node's output.</summary>
internal sealed record OutputColumn(string Name, SqlType Type, string Table = null, ColumnDef Source = null, Collation Collation = Collation.Binary)
{
  /// <summary>A hidden column: rowid, or an ORDER BY key not in the select list.</summary>
  public bool Hidden { get; init; }

  /// <summary>An IN subquery compares its operand with this result expression.</summary>
  public bool ExplicitCollation { get; init; }

  // A column supplies a collation even when its declared ordering is BINARY.
  public Collation? KeyCollation { get; init; }

  // Only derived rows need addressable names. Leave the original SELECT labels intact.
  public static List<OutputColumn> UniqueNames(List<OutputColumn> columns)
  {
    if (columns.Count <= 12 && !HasDuplicates(columns))
      return columns;

    var names = new Dictionary<string, int>(columns.Count, StringComparer.OrdinalIgnoreCase);
    List<OutputColumn> renamed = null;
    for (var i = 0; i < columns.Count; ++i)
    {
      var column = columns[i];
      if (column.Hidden || names.TryAdd(column.Name, 0))
        continue;

      // A repeated a:1 continues the a:2, a:3 sequence. Skip any names already taken.
      var stem = column.Name;
      var end = stem.Length;
      while (end > 0 && char.IsAsciiDigit(stem[end - 1]))
        --end;
      if (end > 0 && end < stem.Length && stem[end - 1] == ':')
        stem = stem[..(end - 1)];
      var counter = names.ContainsKey(stem) ? stem : column.Name;
      var suffix = names[counter];
      string unique;
      do
        unique = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{stem}:{++suffix}");
      while (!names.TryAdd(unique, 0));
      names[counter] = suffix;
      renamed ??= new(columns);
      renamed[i] = column with { Name = unique };
    }
    return renamed ?? columns;
  }

  // Bounded scan for narrow projections avoids allocating a dictionary for unique names.
  static bool HasDuplicates(List<OutputColumn> columns)
  {
    for (var i = 1; i < columns.Count; ++i)
      if (!columns[i].Hidden)
        for (var j = 0; j < i; ++j)
          if (!columns[j].Hidden && columns[i].Name.Equals(columns[j].Name, StringComparison.OrdinalIgnoreCase))
            return true;
    return false;
  }
}

internal sealed class SortKey
{
  public BoundExpr Expression { get; set; }

  public bool Descending { get; set; }

  public NullsOrder Nulls { get; set; }

  /// <summary>NULLs sort first: by default in ascending order, as in SQLite.</summary>
  public bool NullsFirst => Nulls == NullsOrder.Default ? !Descending : Nulls == NullsOrder.First;
}

internal abstract class LogicalNode
{
  public List<OutputColumn> Columns { get; set; } = [];

  public SqlType[] Types => Columns.Select(c => c.Type).ToArray();

  public abstract IEnumerable<LogicalNode> Inputs { get; }
}

/// <summary>Reads a table: its columns in ordinal order, then its rowid.</summary>
internal sealed class LogicalScan : LogicalNode
{
  public TableDef Table { get; set; }

  public string Alias { get; set; }

  /// <summary>The output position of the rowid (a hidden column).</summary>
  public int RowidIndex => Table.Columns.Length;

  public override IEnumerable<LogicalNode> Inputs => [];
}

internal sealed class LogicalFilter : LogicalNode
{
  public LogicalNode Input { get; set; }

  public BoundExpr Predicate { get; set; }

  public override IEnumerable<LogicalNode> Inputs => [Input];
}

internal sealed class LogicalProject : LogicalNode
{
  public LogicalNode Input { get; set; }

  public List<BoundExpr> Expressions { get; set; } = [];

  public override IEnumerable<LogicalNode> Inputs => [Input];
}

internal sealed class LogicalJoin : LogicalNode
{
  public LogicalNode Left { get; set; }

  public LogicalNode Right { get; set; }

  public JoinKind Kind { get; set; }

  /// <summary>The ON condition over left columns then right columns, or null.</summary>
  public BoundExpr Condition { get; set; }

  public override IEnumerable<LogicalNode> Inputs => [Left, Right];
}

internal sealed class LogicalAggregate : LogicalNode
{
  public LogicalNode Input { get; set; }

  public List<BoundExpr> GroupBy { get; set; } = [];

  public List<BoundAggregate> Aggregates { get; set; } = [];

  public override IEnumerable<LogicalNode> Inputs => [Input];
}

internal sealed class LogicalSort : LogicalNode
{
  public LogicalNode Input { get; set; }

  public List<SortKey> Keys { get; set; } = [];

  public override IEnumerable<LogicalNode> Inputs => [Input];
}

internal sealed class LogicalLimit : LogicalNode
{
  public LogicalNode Input { get; set; }

  public BoundExpr Limit { get; set; }

  public BoundExpr Offset { get; set; }

  public override IEnumerable<LogicalNode> Inputs => [Input];
}

internal sealed class LogicalDistinct : LogicalNode
{
  public LogicalNode Input { get; set; }

  public override IEnumerable<LogicalNode> Inputs => [Input];
}

internal sealed class LogicalValues : LogicalNode
{
  public List<List<BoundExpr>> Rows { get; set; } = [];

  public override IEnumerable<LogicalNode> Inputs => [];
}

internal sealed class LogicalSetOperation : LogicalNode
{
  public LogicalNode Left { get; set; }

  public LogicalNode Right { get; set; }

  public CompoundOperator Operator { get; set; }

  public Collation[] KeyCollations { get; init; }

  public override IEnumerable<LogicalNode> Inputs => [Left, Right];
}

/// <summary>Appends one column per window function to its input's rows.</summary>
internal sealed class LogicalWindow : LogicalNode
{
  public LogicalNode Input { get; set; }

  public List<BoundWindow> Windows { get; set; } = [];

  public override IEnumerable<LogicalNode> Inputs => [Input];
}

/// <summary>Drops the hidden columns a projection carried for ORDER BY.</summary>
internal sealed class LogicalTrim : LogicalNode
{
  public LogicalNode Input { get; set; }

  public int Count { get; set; }

  public override IEnumerable<LogicalNode> Inputs => [Input];
}

/// <summary>A reference to a common table expression. Multiple readers share one result.</summary>
internal sealed class LogicalCteRef : LogicalNode
{
  public CteDefinition Cte { get; set; }

  public LogicalNode Inline => Cte.Readers == 1 && Cte.Forwarded.Scan != null ? Cte.Plan : null;

  /// <summary>Enclosing rows between this use and a correlated WITH definition.</summary>
  public int? OuterOffset { get; set; }

  public override IEnumerable<LogicalNode> Inputs => [];
}

/// <summary>The working table of a recursive CTE, inside its recursive part.</summary>
internal sealed class LogicalRecursiveRef : LogicalNode
{
  public CteDefinition Cte { get; set; }

  public override IEnumerable<LogicalNode> Inputs => [];
}

internal sealed class CteDefinition
{
  public string Name { get; set; }

  public int Readers { get; private set; }

  List<CteDefinition> dependencies;

  // Bind even unused definitions to validate them, but count their inputs
  // only once the statement actually reaches the definition.
  public void RegisterReader(CteDefinition owner)
  {
    if (owner != null)
    {
      (owner.dependencies ??= []).Add(this);
      return;
    }
    if (++Readers != 1 || dependencies == null)
      return;
    SqlDepth.EnsureStack();
    foreach (var input in dependencies)
      input.RegisterReader(null);
    dependencies = null;
  }

  /// <summary>Visible aliases over physical scan slots for a direct projection with virtual columns.</summary>
  public (LogicalScan Scan, List<BoundExpr> Expressions) Forwarded { get; set; }

  public List<OutputColumn> Columns { get; set; }

  public LogicalNode Plan { get; set; }

  /// <summary>For WITH RECURSIVE: the non-recursive part; Plan is then the recursive part.</summary>
  public LogicalNode Initial { get; set; }

  public bool Recursive { get; set; }

  public bool Materialized { get; set; }

  public bool ReadsReturningTarget { get; set; }

  /// <summary>Duplicate keys for recursive UNION. UNION ALL needs no set.</summary>
  public Collation[] RecursiveCollations { get; set; }

  /// <summary>
  /// A recursive CTE's LIMIT and OFFSET, INTEGER, or null: the rows it adds to its result at most, after it
  /// skipped as many, as in SQLite (RecursiveCteOp).
  /// </summary>
  public BoundExpr RecursiveLimit { get; set; }

  public BoundExpr RecursiveOffset { get; set; }

  /// <summary>How many levels its binding nested, the CTEs it reads included (SqlDepth).</summary>
  public int Depth { get; set; }
}
