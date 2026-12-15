using ZoneTree.Sql.Binding;
using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Planning;

/// <summary>
/// Cost-based join ordering: cardinality estimates from ANALYZE statistics (or stored-record
/// counts), and a dynamic program over left-deep join orders that also picks, per step, a
/// hash join or an index join.
/// </summary>
internal sealed partial class Planner
{
  /// <summary>How one relation joins the relations before it.</summary>
  internal enum JoinMethod
  {
    Hash,
    Index,
  }

  /// <summary>An access path of a relation's table that an index join can look up by.</summary>
  sealed class Lookup
  {
    /// <summary>The index, or null for the table's primary key.</summary>
    public IndexDef Index;

    /// <summary>The table ordinals of the leading key columns the join binds, in key order.</summary>
    public int[] Ordinals;

    /// <summary>The bound columns are a whole unique key.</summary>
    public bool Unique;

    public double RowsPerLookup;
  }

  /// <summary>A step of a join order: a relation, how it joins, and the estimated rows after it.</summary>
  sealed class JoinStep
  {
    public int Relation;
    public JoinMethod Method;
    public Lookup Lookup;
    public double RowsBefore;
    public double Rows;
    public double RelationRows;
  }

  /// <summary>An equality between columns of two relations, in relation-local ordinals.</summary>
  sealed class Edge
  {
    public int A;
    public int AOrdinal;
    public int B;
    public int BOrdinal;
    public double Selectivity;
  }

  const int MaximumDynamicRelations = 10;

  // Costs, in units of one scanned row.
  const double SeekCost = 12;
  const double PrimaryKeyFetchCost = 2;
  const double IndexFetchCost = 14;
  const double BuildCost = 1.5;
  const double ProbeCost = 0.5;
  const double EmitCost = 0.2;

  // A single-column foreign key cannot have more distinct non-null values
  // than the referenced table has rows. This is a cost estimate only.
  static bool References(TableDef child, int column, TableDef parent, int key)
  {
    foreach (var fk in child.ForeignKeys)
    {
      if (fk.Columns.Length != 1 || fk.Columns[0] != column ||
          !string.Equals(fk.ParentTable, parent.Name, StringComparison.OrdinalIgnoreCase))
        continue;
      if (fk.ParentColumns == null)
      {
        if (parent.IsRowidTable ? key == parent.RowidColumn : parent.Key.Length == 1 && key == parent.Key[0].Ordinal)
          return true;
      }
      else if (key < parent.Columns.Length && string.Equals(fk.ParentColumns[0], parent.Columns[key].Name, StringComparison.OrdinalIgnoreCase))
        return true;
    }
    return false;
  }

  /// <summary>The rows of a table: ANALYZE's count, else the stored records; -1 when unknown.</summary>
  double TableRows(TableDef table)
  {
    var stats = database?.Statistics(table);
    if (stats != null)
      return stats.Rows;
    var estimate = EstimateRows(new LogicalScan { Table = table });
    return estimate;
  }

  /// <summary>Distinct values of a column of a table with rows rows.</summary>
  double Distinct(TableDef table, int ordinal, double rows)
  {
    if (ordinal >= table.Columns.Length || ordinal == table.RowidColumn)
      return Math.Max(rows, 1);
    var stats = database?.Statistics(table);
    if (stats != null && stats.Columns.TryGetValue(table.Columns[ordinal].ColumnId, out var c))
      return Math.Max(c.Distinct, 1);
    if (table.Key.Length == 1 && table.Key[0].Ordinal == ordinal || table.Indexes.Exists(i => i.Unique && i.Where == null && i.Columns.Length == 1 && i.Columns[0].Ordinal == ordinal))
      return Math.Max(rows, 1);
    return Math.Max(rows / 10, 1);
  }

  static bool Plain(BoundExpr x) =>
      x is BoundConstant or BoundParameter or BoundOuterColumn or BoundCast { Operand: BoundConstant or BoundParameter };

  /// <summary>The fraction of a table's rows a predicate over them keeps.</summary>
  double Selectivity(BoundExpr e, TableDef table, double rows)
  {
    double Column(BoundExpr x) => x is BoundColumn c ? Distinct(table, c.Index, rows) : 10;
    switch (e)
    {
      case BoundBinary { Op: BinaryOp.And } a:
        {
          // A lower and an upper bound on one column are one range.
          var terms = new List<BoundExpr>();
          BoundExprs.Conjuncts(a, terms);
          double s = 1;
          var bounded = new Dictionary<int, int>();
          foreach (var t in terms)
          {
            if (t is BoundBinary { Op: BinaryOp.Less or BinaryOp.LessOrEqual or BinaryOp.Greater or BinaryOp.GreaterOrEqual } r &&
                (r.Left is BoundColumn || r.Right is BoundColumn))
            {
              var column = (r.Left as BoundColumn ?? (BoundColumn)r.Right).Index;
              bounded[column] = bounded.GetValueOrDefault(column) + 1;
              if (bounded[column] == 2)
              {
                s *= 0.25 / (1.0 / 3);
                continue;
              }
            }
            s *= Selectivity(t, table, rows);
          }
          return s;
        }
      case BoundBinary { Op: BinaryOp.Or } o:
        {
          var l = Selectivity(o.Left, table, rows);
          var r = Selectivity(o.Right, table, rows);
          return Math.Min(1, l + r - l * r);
        }
      case BoundBinary { Op: BinaryOp.Equal or BinaryOp.Is } b:
        if (Plain(b.Right))
          return 1 / Column(b.Left);
        if (Plain(b.Left))
          return 1 / Column(b.Right);
        return 0.1;
      case BoundBinary { Op: BinaryOp.NotEqual or BinaryOp.IsNot } b:
        return 1 - 1 / (Plain(b.Right) ? Column(b.Left) : Plain(b.Left) ? Column(b.Right) : 10);
      case BoundBinary { Op: BinaryOp.Less or BinaryOp.LessOrEqual or BinaryOp.Greater or BinaryOp.GreaterOrEqual }:
        return 1.0 / 3;
      case BoundInList i:
        {
          var count = i.ListIndex == 0 ? i.Values.Count : listCounts?[i.ListIndex - 1] ?? 1;
          var s = Math.Min(1, count / Column(i.Operand));
          return i.Not ? 1 - s : s;
        }
      case BoundLike l:
        return l.Not ? 0.9 : 0.1;
      case BoundIsNull n:
        {
          double s = 0.05;
          if (n.Operand is BoundColumn c && c.Index < table.Columns.Length && database?.Statistics(table) is { } stats &&
              stats.Columns.TryGetValue(table.Columns[c.Index].ColumnId, out var cs) && stats.Rows > 0)
            s = (double)cs.Nulls / stats.Rows;
          return n.Not ? 1 - s : s;
        }
      case BoundUnary { Op: UnaryOp.Not } u:
        return 1 - Selectivity(u.Operand, table, rows);
      case BoundCast { Truth: true } t:
        return Selectivity(t.Operand, table, rows);
      default:
        return 0.25;
    }
  }

  // Distinct's fallback for an equality assumes ten matches regardless of table size.
  // For an unindexed filter without statistics, cost the join at scan cardinality
  // instead of assuming that only a handful of index probes will follow the scan.
  double JoinSelectivity(BoundExpr predicate, TableDef table, double rows)
  {
    if (predicate is BoundBinary { Op: BinaryOp.Equal or BinaryOp.Is } eq)
    {
      var column = Plain(eq.Right) ? eq.Left : Plain(eq.Left) ? eq.Right : null;
      if (column is BoundColumn c && c.Index < table.Columns.Length &&
          !table.Columns[c.Index].IsPrimaryKey && database?.Statistics(table) == null &&
          !table.Indexes.Exists(i => i.Where == null && i.Columns[0].Ordinal == c.Index))
        return 1;
    }
    return Selectivity(predicate, table, rows);
  }

  /// <summary>
  /// The best left-deep join order, with a method per step, or null when a relation's
  /// size is unknown: the greedy order is used then.
  /// </summary>
  List<JoinStep> OrderJoins(List<Relation> relations, List<BoundExpr> pending, List<ulong> masks)
  {
    var n = relations.Count;
    if (n < 2 || n > MaximumDynamicRelations)
      return null;
    var tables = new TableDef[n];
    var baseRows = new double[n];
    var rows = new double[n];
    for (var r = 0; r < n; ++r)
    {
      if (relations[r].Node is not LogicalScan scan)
        return null;
      tables[r] = scan.Table;
      baseRows[r] = TableRows(scan.Table);
      if (baseRows[r] < 0)
        return null;
      var s = 1.0;
      foreach (var c in relations[r].Local)
        s *= JoinSelectivity(c, scan.Table, baseRows[r]);
      rows[r] = Math.Max(1, baseRows[r] * s);
    }
    // Equalities between two relations' columns; other conditions over several relations.
    var edges = new List<Edge>();
    var others = new List<ulong>();
    for (var i = 0; i < pending.Count; ++i)
    {
      var mask = masks[i];
      if (mask == ulong.MaxValue || mask == 0)
        continue;
      if (pending[i] is BoundBinary { Op: BinaryOp.Equal, Left: BoundColumn l, Right: BoundColumn rc })
      {
        var a = relations.FindIndex(x => l.Index >= x.Offset && l.Index < x.Offset + x.Width);
        var b = relations.FindIndex(x => rc.Index >= x.Offset && rc.Index < x.Offset + x.Width);
        if (a >= 0 && b >= 0 && a != b)
        {
          var ao = l.Index - relations[a].Offset;
          var bo = rc.Index - relations[b].Offset;
          var da = Math.Min(Distinct(tables[a], ao, baseRows[a]), rows[a]);
          var db = Math.Min(Distinct(tables[b], bo, baseRows[b]), rows[b]);
          if (da > baseRows[b] && References(tables[a], ao, tables[b], bo))
            da = baseRows[b];
          if (db > baseRows[a] && References(tables[b], bo, tables[a], ao))
            db = baseRows[a];
          edges.Add(new Edge { A = a, AOrdinal = ao, B = b, BOrdinal = bo, Selectivity = 1 / Math.Max(Math.Max(da, db), 1) });
          continue;
        }
      }
      others.Add(mask);
    }
    // Equalities between one pair of relations are not independent: a join on a key's
    // columns finds at most one row of that side per row of the other.
    var pairs = edges.GroupBy(e => e.A < e.B ? (e.A, e.B) : (e.B, e.A)).Select(g =>
    {
      var (a, b) = g.Key;
      double s = 1;
      foreach (var e in g)
        s *= e.Selectivity;
      if (g.Count() > 1)
      {
        var aOrdinals = g.Select(e => e.A == a ? e.AOrdinal : e.BOrdinal).ToHashSet();
        var bOrdinals = g.Select(e => e.A == b ? e.AOrdinal : e.BOrdinal).ToHashSet();
        var floor = 1 / Math.Max(Math.Max(baseRows[a], baseRows[b]), 1);
        if (CoversUniqueKey(tables[a], aOrdinals))
          floor = Math.Max(floor, 1 / Math.Max(baseRows[a], 1));
        if (CoversUniqueKey(tables[b], bOrdinals))
          floor = Math.Max(floor, 1 / Math.Max(baseRows[b], 1));
        s = Math.Max(s, floor);
      }
      return (A: a, B: b, Selectivity: s);
    }).ToList();
    var full = (1 << n) - 1;
    var cardinality = new double[full + 1];
    for (var set = 1; set <= full; ++set)
    {
      double c = 1;
      for (var r = 0; r < n; ++r)
      {
        if ((set & (1 << r)) != 0)
          c *= rows[r];
      }
      foreach (var p in pairs)
      {
        if ((set & (1 << p.A)) != 0 && (set & (1 << p.B)) != 0)
          c *= p.Selectivity;
      }
      foreach (var m in others)
      {
        if (((ulong)set & m) == m)
          c *= 0.5;
      }
      cardinality[set] = Math.Max(c, 1);
    }
    // The first relation is scanned and the rest probed or looked up in one pipeline,
    // which runs on every worker when that scan is large; hash tables are built on one
    // thread. Each relation is tried first, as the pipeline's scan.
    var degree = database?.Options.DegreeOfParallelism ?? 1;
    var threshold = database?.Options.ParallelScanThreshold ?? long.MaxValue;
    int Workers(int first) => degree > 1 && baseRows[first] >= threshold ? degree : 1;
    JoinStep First(int first) => new() { Relation = first, Method = JoinMethod.Hash, Rows = rows[first], RelationRows = rows[first] };
    bool Connects(int set, int r) => edges.Exists(e => e.A == r && (set & (1 << e.B)) != 0 || e.B == r && (set & (1 << e.A)) != 0);
    // Whether a relation outside the set joins it by an equality: then no cross product is taken.
    bool Connected(int set)
    {
      for (var r = 0; r < n; ++r)
      {
        if ((set & (1 << r)) == 0 && Connects(set, r))
          return true;
      }
      return false;
    }
    // The cost of joining relation r to the set by its cheaper method; infinity for a cross
    // product while a relation that an equality connects remains.
    double Step(int set, bool connected, int r, int workers, out JoinStep step)
    {
      var joinedEdges = edges.Where(e => e.A == r && (set & (1 << e.B)) != 0 || e.B == r && (set & (1 << e.A)) != 0).ToList();
      step = null;
      if (connected && joinedEdges.Count == 0)
        return double.PositiveInfinity;
      var bit = 1 << r;
      var before = cardinality[set];
      var after = cardinality[set | bit];
      // A hash join builds the relation's table on one thread; the pipeline probes it.
      var best = baseRows[r] + BuildCost * rows[r] + (ProbeCost * before + EmitCost * after) / workers;
      step = new JoinStep { Relation = r, Method = JoinMethod.Hash, RowsBefore = before, Rows = after, RelationRows = rows[r] };
      if (FindLookup(tables[r], r, joinedEdges, baseRows[r], rows[r]) is { } lookup)
      {
        var fetch = lookup.Index == null ? PrimaryKeyFetchCost : IndexFetchCost;
        var index = (before * (SeekCost + lookup.RowsPerLookup * fetch) + EmitCost * after) / workers;
        if (index < best)
        {
          best = index;
          step = new JoinStep { Relation = r, Method = JoinMethod.Index, Lookup = lookup, RowsBefore = before, Rows = after, RelationRows = rows[r] };
        }
      }
      return best;
    }
    double bestCost = double.PositiveInfinity;
    JoinStep[] bestLast = null;
    int[] bestPrevious = null;
    for (var first = 0; first < n; ++first)
    {
      var workers = Workers(first);
      var cost = new double[full + 1];
      var last = new JoinStep[full + 1];
      var previous = new int[full + 1];
      Array.Fill(cost, double.PositiveInfinity);
      cost[1 << first] = baseRows[first] / workers;
      last[1 << first] = First(first);
      for (var set = 1; set <= full; ++set)
      {
        if (double.IsPositiveInfinity(cost[set]) || set == full)
          continue;
        var connected = Connected(set);
        for (var r = 0; r < n; ++r)
        {
          var bit = 1 << r;
          if ((set & bit) != 0)
            continue;
          var total = cost[set] + Step(set, connected, r, workers, out var step);
          if (total < cost[set | bit])
          {
            cost[set | bit] = total;
            last[set | bit] = step;
            previous[set | bit] = set;
          }
        }
      }
      if (cost[full] < bestCost)
      {
        bestCost = cost[full];
        bestLast = last;
        bestPrevious = previous;
      }
    }
    if (bestLast == null)
      return null;
    // An order within the model's margin of the best keeps the FROM clause's order: the model sees
    // the orders as equal, but they are not, for one in the order of their rows, which a source of
    // an INSERT writes fastest with its keys ascending, and the FROM order is the one users write.
    var written = new List<JoinStep> { First(0) };
    var writtenCost = baseRows[0] / Workers(0);
    for (int r = 1, set = 1; r < n && writtenCost <= bestCost * (1 + FromOrderMargin); set |= 1 << r, ++r)
    {
      writtenCost += Step(set, Connected(set), r, Workers(0), out var step);
      written.Add(step);
    }
    if (writtenCost <= bestCost * (1 + FromOrderMargin))
      return written;
    var lastStep = bestLast;
    var previousSet = bestPrevious;
    var order = new List<JoinStep>();
    for (var set = full; set != 0; set = previousSet[set])
      order.Add(lastStep[set]);
    order.Reverse();
    return order;
  }

  /// <summary>How much costlier than the best order the FROM clause's order may be and still be kept.</summary>
  const double FromOrderMargin = 0.01;

  /// <summary>Whether a set of a table's columns includes its primary key or a unique index.</summary>
  static bool CoversUniqueKey(TableDef table, HashSet<int> ordinals)
  {
    if (table.IsRowidTable ? ordinals.Contains(table.RowidColumn) || ordinals.Contains(table.Columns.Length) : table.Key.All(k => ordinals.Contains(k.Ordinal)))
      return true;
    return table.Indexes.Exists(i => i.Unique && i.Where == null && i.Columns.All(c => ordinals.Contains(c.Ordinal)));
  }

  /// <summary>
  /// The key of a relation's table with the most leading columns bound by equalities to
  /// joined relations: the primary key or a non-partial index.
  /// </summary>
  Lookup FindLookup(TableDef table, int relation, List<Edge> joined, double baseRows, double rows)
  {
    var bound = new HashSet<int>();
    foreach (var e in joined)
      bound.Add(e.A == relation ? e.AOrdinal : e.BOrdinal);
    Lookup best = null;
    void Consider(IndexDef index, int[] ordinals, bool unique)
    {
      var k = 0;
      while (k < ordinals.Length && bound.Contains(ordinals[k]))
        ++k;
      if (k == 0 || best != null && best.Ordinals.Length >= k)
        return;
      double distinct = 1;
      for (var i = 0; i < k; ++i)
        distinct = Math.Min(baseRows, distinct * Distinct(table, ordinals[i], baseRows));
      var whole = unique && k == ordinals.Length;
      var perLookup = whole ? 1 : Math.Max(1, baseRows / Math.Max(distinct, 1));
      best = new Lookup { Index = index, Ordinals = ordinals[..k], Unique = whole, RowsPerLookup = perLookup };
    }
    var keyOrdinals = table.IsRowidTable ? [table.RowidColumn >= 0 ? table.RowidColumn : table.Columns.Length] : table.Key.Select(c => c.Ordinal).ToArray();
    Consider(null, keyOrdinals, true);
    foreach (var index in table.Indexes)
    {
      if (index.Where == null)
        Consider(index, index.Columns.Select(c => c.Ordinal).ToArray(), index.Unique);
    }
    return best;
  }
}
