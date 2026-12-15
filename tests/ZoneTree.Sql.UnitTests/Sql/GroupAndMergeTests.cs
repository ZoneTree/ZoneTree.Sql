using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class GroupAndMergeTests
{
  [Test]
  public void ParallelMergeHandlesBucketsLargerThanOneBatch()
  {
    using var db = ZoneTreeSqlDatabase.Open(new ZoneTreeSqlOptions
    {
      InMemory = true,
      MaxDegreeOfParallelism = 2,
      ForceParallelPartitions = 2,
    });
    using var session = db.OpenSession();
    session.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, g INTEGER)");
    // Both partitions contribute to all 12,000 groups, split across two buckets.
    session.Execute("INSERT INTO t SELECT value, (value - 1) % 12000 FROM generate_series(1,24000)");
    using var query = session.Prepare("SELECT g, count(*), sum(id) FROM t GROUP BY g ORDER BY g");
    var rows = new List<(long, long, long)>();
    while (query.Step())
      rows.Add((query.GetInt64(0), query.GetInt64(1), query.GetInt64(2)));
    Assert.That(rows, Is.EqualTo(Enumerable.Range(0, 12000).Select(g => ((long)g, 2L, 12002L + 2 * g))));
  }

  [Test]
  public void IntegerGroupsKeepFirstSeenIdsAcrossGrowthLookupsAndReuse()
  {
    var table = new GroupTable([SqlType.Integer], [Collation.Binary], 1);
    const int count = 4096;
    var input = new Vector(SqlType.Integer, count);
    input.SetNull(0);
    input.I64[1] = long.MinValue;
    input.I64[2] = long.MaxValue;
    for (var i = 3; i < count; ++i)
      input.I64[i] = (long)(i - 3) << 32;

    var ids = new int[count];
    table.Find([input], count, ids);
    Assert.That(ids, Is.All.EqualTo(-1));
    table.Assign([input], count, ids);
    Assert.That(ids, Is.EqualTo(Enumerable.Range(0, count)));
    Assert.That(table.Keys.Count, Is.EqualTo(count));
    Assert.That(table.Keys.Columns[0].IsNull(0), Is.True);

    Array.Reverse(input.I64);
    Array.Reverse(input.Nulls);
    table.Find([input], count, ids);
    Assert.That(ids, Is.EqualTo(Enumerable.Range(0, count).Reverse()));
    table.Assign([input], count, ids);
    Assert.That(ids, Is.EqualTo(Enumerable.Range(0, count).Reverse()));
    Assert.That(table.Count, Is.EqualTo(count));

    table.ResetForReuse();
    table.Find([input], count, ids);
    Assert.That(ids, Is.All.EqualTo(-1));
    input.IsConstant = true;
    table.Assign([input], count, ids);
    Assert.That(ids, Is.All.Zero);
    Assert.That(table.Count, Is.EqualTo(1));
    Assert.That(table.Keys.Columns[0].IsNull(0), Is.False);
  }

  [TestCase(false)]
  [TestCase(true)]
  public void MergeKeepsTiesInRunOrderAcrossBatches(bool descending)
  {
    CheckMerge<long>(SqlType.Integer, descending,
        [long.MaxValue, 0, -1, long.MinValue, 0, long.MaxValue - 1, long.MinValue, 0, -1]);
    CheckMerge<double>(SqlType.Real, descending,
        [double.NaN, 0.0, -1.5, double.NegativeInfinity, -0.0, double.PositiveInfinity, double.NaN, 0.0, -1.5]);
  }

  static void CheckMerge<T>(SqlType type, bool descending, T[] values)
  {
    var comparer = descending ? Comparer<T>.Create((x, y) => Comparer<T>.Default.Compare(y, x)) : Comparer<T>.Default;
    var sources = new List<MergeSource>();
    foreach (var run in values.Chunk(2))
    {
      var store = new ColumnStore([SqlType.Integer, type], run.Length);
      run.CopyTo(type == SqlType.Integer ? store.Columns[1].I64 : store.Columns[1].F64, 0);
      for (var i = 0; i < run.Length; ++i)
        store.Columns[0].I64[i] = 2 * sources.Count + i;
      var order = Enumerable.Range(0, run.Length).OrderBy(i => run[i], comparer).ToArray();
      sources.Add(new StoreSource(store, order, run.Length));
    }
    var merger = new RunMerger(sources, new KeyOrder(1, [descending], [false], [Collation.Binary]));
    Assert.That(merger.Skip(1), Is.EqualTo(1));
    var output = new DataChunk([SqlType.Integer], 3);
    var ids = new List<long>();
    while (merger.Fill(output, 1, 3) > 0)
      ids.AddRange(output.Columns[0].I64.Take(output.Count));
    var expected = Enumerable.Range(0, values.Length).OrderBy(i => values[i], comparer).Skip(1);
    Assert.That(ids, Is.EqualTo(expected));
  }

  [Test]
  public void EmptyAndSingleRunsCanBeSkippedToTheEnd()
  {
    var order = new SequenceOrder(0);
    var store = new ColumnStore([SqlType.Integer], 1);
    Assert.That(new RunMerger([], order).Skip(2), Is.Zero);
    Assert.That(new RunMerger([new StoreSource(store, null, 0)], order).Skip(2), Is.Zero);
    Assert.That(new RunMerger([new StoreSource(store, null, 1)], order).Skip(2), Is.EqualTo(1));
  }
}
