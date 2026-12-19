using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Execution;

internal sealed record AggregateOrder(bool[] Descending, bool[] NullsFirst, Collation[] Collations);

/// <summary>
/// Filtered rows carry their group id through one stable sort. The subsequence
/// belonging to each group is therefore ordered, without a buffer per group.
/// Only the value columns reach the underlying aggregate.
/// </summary>
internal sealed class OrderedAggregateState(AggregateState inner, SqlType[] types, AggregateOrder order) : AggregateState
{
  readonly long rowBytes = MemoryEstimate.RowBytes(types) + 2 * sizeof(int); // group id and sort position
  readonly bool hasBytes = MemoryEstimate.HasBytes(types);
  ColumnStore rows;
  int[] ids;
  long held;

  public override long HeldBytes => held + inner.HeldBytes;

  protected override void Grow(int capacity)
  {
    inner.EnsureGroups(capacity);
    groupCount = capacity;
  }

  public override void Update(int[] groups, Vector[] arguments, int count)
  {
    if (count == 0)
      return;
    rows ??= new ColumnStore(types, count);
    var start = rows.Count;
    rows.Append(arguments, count);
    if (ids == null || ids.Length < rows.Count)
      Array.Resize(ref ids, rows.Columns[0].Capacity);
    Array.Copy(groups, 0, ids, start, count);
    held += MemoryEstimate.Rows(arguments, 0, count, rowBytes, hasBytes);
  }

  public override void Finish(ExecContext context)
  {
    if (rows == null)
      return;
    var width = types.Length - order.Descending.Length;
    var comparer = new RowComparer(rows.Columns[width..], order.Descending, order.NullsFirst, order.Collations);
    var sorted = comparer.StableOrder(rows.Count);
    var capacity = Math.Min(DataChunk.DefaultCapacity, rows.Count);
    var values = new DataChunk(types[..width], capacity);
    var groups = new int[capacity];
    for (var start = 0; start < sorted.Length; start += capacity)
    {
      context.CheckCancellation();
      var selection = sorted.AsSpan(start, Math.Min(capacity, sorted.Length - start));
      rows.Gather(selection, values, width);
      for (var i = 0; i < selection.Length; ++i)
        groups[i] = ids[selection[i]];
      inner.Update(groups, values.Columns, selection.Length);
    }
    rows = null;
    ids = null;
    held = 0;
  }

  public override SqlValue Result(int group) => inner.Result(group);

  public override void ResultsInto(int start, int count, Vector target) => inner.ResultsInto(start, count, target);

  public override void Merge(AggregateState other, int[] sources, int[] targets, int count) =>
      throw new InvalidOperationException("Ordered aggregates require a single input order.");
}
