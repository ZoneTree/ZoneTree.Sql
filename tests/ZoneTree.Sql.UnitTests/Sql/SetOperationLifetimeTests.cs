using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Expressions;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Planning;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

public sealed class SetOperationLifetimeTests
{
  sealed class Input : Operator
  {
    public int Opened;
    public int Closed;
    public bool Fail;
    public bool FailAtEnd;
    public int Batches = 1;
    int produced;

    readonly long key;

    public Input(long key)
    {
      this.key = key;
      Types = [SqlType.Integer];
    }

    protected override void OpenCore(ExecContext context)
    {
      ++Opened;
      produced = 0;
    }

    protected override DataChunk NextCore(ExecContext context)
    {
      if (Fail || FailAtEnd && produced == Batches)
        throw new InvalidOperationException();
      if (produced == Batches)
        return null;
      var chunk = new DataChunk(Types, 1) { Count = 1 };
      chunk.Columns[0].I64[0] = key + produced++;
      return chunk;
    }

    public override void Close() => ++Closed;

    public override string Describe() => "INPUT";
  }

  [TestCase(CompoundOperator.UnionAll, 1)]
  [TestCase(CompoundOperator.UnionAll, 2)]
  [TestCase(CompoundOperator.Union, 1)]
  [TestCase(CompoundOperator.Union, 2)]
  [TestCase(CompoundOperator.Except, 1)]
  [TestCase(CompoundOperator.Intersect, 1)]
  public void EarlyExitClosesEachOpenedInputAndReleasesReservations(CompoundOperator operation, int take)
  {
    using var memory = new QueryMemory(1_000_000, 0, null, null);
    var left = new Input(1);
    var right = new Input(operation == CompoundOperator.Intersect ? 1 : 2);
    var set = new SetOperationOp(left, right, operation, [Collation.Binary]);
    foreach (var budget in new[] { null, memory })
    {
      var context = new ExecContext { Memory = budget };
      set.Open(context);
      for (var i = 0; i < take; ++i)
        Assert.That(set.Next(context), Is.Not.Null);
      set.Close();
      set.Close();
      Assert.That(left.Closed, Is.EqualTo(left.Opened));
      Assert.That(right.Closed, Is.EqualTo(right.Opened));
      Assert.That(memory.Used, Is.Zero);
    }
  }

  [Test]
  public void FailedMembershipBuildClosesBothInputs()
  {
    var left = new Input(1);
    var right = new Input(2) { Fail = true };
    var set = new SetOperationOp(left, right, CompoundOperator.Intersect, [Collation.Binary]);
    Assert.Throws<InvalidOperationException>(() => set.Open(new ExecContext()));
    set.Close();
    Assert.That(left.Closed, Is.EqualTo(1));
    Assert.That(right.Closed, Is.EqualTo(1));
  }

  [TestCase(true, 0)]
  [TestCase(false, 0)]
  [TestCase(false, 30)]
  public void SortReturnsItsReservationOnCloseAndFailedBuild(bool top, int spillLimit)
  {
    using var memory = new QueryMemory(4096, spillLimit, Path.GetTempPath(), null);
    var context = new ExecContext { Memory = memory };
    var input = new Input(1) { Batches = 3 };
    var limit = top ? new VConstant(SqlValue.Integer(2), SqlType.Integer) : null;
    var sort = new SortOp(input, [new VColumn(0) { Type = SqlType.Integer }], [true], [false], [Collation.Binary], limit);
    sort.Open(context);
    Assert.That(sort.Next(context).Columns[0].I64[0], Is.EqualTo(3));
    Assert.That(memory.Used, Is.Positive);
    sort.Close();
    sort.Close();
    Assert.That(memory.Used, Is.Zero);
    input.FailAtEnd = true;
    Assert.Throws<InvalidOperationException>(() => sort.Open(context));
    Assert.That(memory.Used, Is.Zero);
    sort.Close();
    Assert.That(input.Closed, Is.EqualTo(input.Opened));
  }

  [TestCase(0, 1)]
  [TestCase(80, 2)]
  [TestCase(80, 3)]
  public void DistinctClosesOnlyTheActiveInputAndReleasesKeys(int spillLimit, int take)
  {
    using var memory = new QueryMemory(4096, spillLimit, Path.GetTempPath(), null);
    var input = new Input(1) { Batches = 5 };
    var distinct = new DistinctOp(input, [Collation.Binary]);
    foreach (var budget in new[] { memory, null, memory })
    {
      var context = new ExecContext { Memory = budget };
      distinct.Open(context);
      for (var i = 1; i <= take; ++i)
        Assert.That(distinct.Next(context).Columns[0].I64[0], Is.EqualTo(i));
      if (budget != null && spillLimit == 80 && take == 3)
        Assert.That(memory.Used, Is.Zero, "resident keys were emitted before the merge");
      distinct.Close();
      distinct.Close();
      Assert.That(memory.Used, Is.Zero);
      Assert.That(input.Closed, Is.EqualTo(input.Opened));
    }
  }

  [TestCase(0)]
  [TestCase(100)]
  public void HashAggregateReleasesGroupsAndFailedBuilds(int spillLimit)
  {
    using var memory = new QueryMemory(4096, spillLimit, Path.GetTempPath(), null);
    var context = new ExecContext { Memory = memory };
    var input = new Input(1) { Batches = 5 };
    var count = new HashAggregateOp.AggregateSpec { Function = Aggregates.Resolve("count", []), Arguments = [] };
    var aggregate = new HashAggregateOp(input, [new VColumn(0) { Type = SqlType.Integer }], [count],
        [SqlType.Integer, SqlType.Integer], [Collation.Binary]);
    aggregate.Open(context);
    Assert.That(aggregate.Next(context).Columns[1].I64[0], Is.EqualTo(1));
    Assert.That(memory.Used, Is.Positive);
    aggregate.Close();
    aggregate.Close();
    Assert.That(memory.Used, Is.Zero);
    input.FailAtEnd = true;
    Assert.Throws<InvalidOperationException>(() => aggregate.Open(context));
    Assert.That(memory.Used, Is.Zero);
    aggregate.Close();
    Assert.That(input.Closed, Is.EqualTo(input.Opened));
  }

  [Test]
  public void FailedSpillDrainReleasesTheCurrentTableAndAnyNestedSpill([Values] bool nested)
  {
    using var memory = new QueryMemory(4096, nested ? 50 : 0, Path.GetTempPath(), null);
    SqlType[] types = [SqlType.Integer, SqlType.Integer, SqlType.Integer];
    using var spill = new SpillPartitions(memory, types, 1);
    var row = new DataChunk(types, 1) { Count = 1 };
    // Two complete blocks precede the overflow. With the smaller limit
    // the second group starts a nested spill before the first group fails.
    var size = spill.Writer.BlockRows;
    for (var i = 0; i <= 2 * size; ++i)
    {
      row.Columns[0].I64[0] = i >= size && i < 2 * size ? 2 : 1;
      row.Columns[1].I64[0] = i == 0 ? long.MaxValue : i == 2 * size ? 1 : 0;
      row.Columns[2].I64[0] = i;
      spill.Add(0, row.Columns, 0);
    }
    var sum = new HashAggregateOp.AggregateSpec
    {
      Function = Aggregates.Resolve("sum", [SqlType.Integer]),
      Arguments = [new VColumn(0) { Type = SqlType.Integer }],
    };
    var aggregate = new HashAggregateOp(new Input(1), [new VColumn(0) { Type = SqlType.Integer }], [sum],
        [SqlType.Integer, SqlType.Integer], [Collation.Binary]);
    using var writer = new SpillWriter(memory, types);
    var error = Assert.Throws<ZoneTreeSqlException>(() => SpillingAggregator.Drain(spill, 0,
        level => aggregate.NewAggregator(memory, level, true), writer, types, [], new ExecContext { Memory = memory }));
    Assert.That(error.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Range));
    Assert.That(memory.Used, Is.Zero);
  }

  static HashJoinOp HashJoin(Input left, Input right) => new(left, right,
      [new VColumn(0) { Type = SqlType.Integer }], [new VColumn(0) { Type = SqlType.Integer }],
      [Collation.Binary], null, JoinKind.Left);

  [TestCase(0)]
  [TestCase(100)]
  public void HashJoinClosesEachInputOnceAndReleasesEvenAPartiallyReadPartition(int spillLimit)
  {
    using var memory = new QueryMemory(4096, spillLimit, Path.GetTempPath(), null);
    var left = new Input(1) { Batches = 5 };
    var right = new Input(1) { Batches = 5 };
    var join = HashJoin(left, right);
    foreach (var budget in new[] { memory, null, memory })
    {
      var context = new ExecContext { Memory = budget };
      join.Open(context);
      Assert.That(join.Next(context), Is.Not.Null);
      if (budget != null)
        Assert.That(memory.Used, Is.Positive);
      join.Close();
      join.Close();
      Assert.That(memory.Used, Is.Zero);
      Assert.That(left.Closed, Is.EqualTo(left.Opened));
      Assert.That(right.Closed, Is.EqualTo(right.Opened));
    }
  }

  [TestCase(-1, false)]
  [TestCase(0, false)]
  [TestCase(100, false)]
  [TestCase(100, true)]
  public void FailedHashBuildOrPartitionClosesTheActiveInputAndReleasesMemory(int spillLimit, bool failProbe)
  {
    using var memory = new QueryMemory(4096, spillLimit, Path.GetTempPath(), null);
    var context = new ExecContext { Memory = spillLimit < 0 ? null : memory };
    var left = new Input(1) { Batches = 5, FailAtEnd = failProbe };
    var right = new Input(1) { Batches = 5, FailAtEnd = !failProbe };
    var join = HashJoin(left, right);
    Assert.Throws<InvalidOperationException>(() => join.Open(context));
    Assert.That(memory.Used, Is.Zero);
    Assert.That(right.Closed, Is.EqualTo(1));
    Assert.That(left.Closed, Is.EqualTo(failProbe ? 1 : 0));
    join.Close();
    right.FailAtEnd = left.FailAtEnd = false;
    join.Open(context);
    Assert.That(join.Next(context), Is.Not.Null);
    if (spillLimit > 0)
      Assert.That(left.Closed, Is.EqualTo(left.Opened), "partitioning consumed the probe input");
    join.Close();
    Assert.That(memory.Used, Is.Zero);
    Assert.That(left.Closed, Is.EqualTo(left.Opened));
    Assert.That(right.Closed, Is.EqualTo(right.Opened));
  }

  [TestCase(-1)]
  [TestCase(0)]
  [TestCase(100)]
  public void SharedHashBuildUnwindsErrorsAndBudgetFallback(int spillLimit)
  {
    using var memory = new QueryMemory(4096, spillLimit, Path.GetTempPath(), null);
    var context = new ExecContext { Memory = spillLimit < 0 ? null : memory };
    var right = new Input(1) { Batches = 5, FailAtEnd = true };
    var join = HashJoin(new Input(1), right);
    if (spillLimit > 0)
      Assert.That(join.BuildTable(context), Is.Null);
    else
      Assert.Throws<InvalidOperationException>(() => join.BuildTable(context));
    Assert.That(memory.Used, Is.Zero);
    Assert.That(right.Closed, Is.EqualTo(1));
  }

  [Test]
  public void SpilledOuterJoinKeepsItsMatchBitmapChargedUntilUnmatchedRowsFinish([Values] bool drain)
  {
    using var memory = new QueryMemory(4096, 100, Path.GetTempPath(), null);
    var context = new ExecContext { Memory = memory };
    var key = new VConstant(SqlValue.Integer(1), SqlType.Integer);
    var reject = new VConstant(SqlValue.Boolean(false), SqlType.Boolean);
    // A single key across several blocks forces a block join. Its bitmap
    // tracks the left rows that matched any of the build blocks.
    const int count = DataChunk.DefaultCapacity + 2;
    var join = new HashJoinOp(new Input(1) { Batches = count }, new Input(1) { Batches = 40 },
        [key], [key], [Collation.Binary], reject, JoinKind.Left);
    join.Open(context);
    var rows = join.Next(context);
    Assert.That(rows.Count, Is.EqualTo(DataChunk.DefaultCapacity));
    Assert.That(rows.Columns[1].IsNull(0), Is.True);
    Assert.That(memory.Used, Is.EqualTo(count));
    if (drain)
    {
      Assert.That(join.Next(context).Count, Is.EqualTo(2));
      Assert.That(join.Next(context), Is.Null);
      Assert.That(memory.Used, Is.Zero);
    }
    join.Close();
    Assert.That(memory.Used, Is.Zero);
  }

  [Test]
  public void ReloadedHashPartitionChargesTheKeyColumnAndItsDictionaryCopy()
  {
    using var memory = new QueryMemory(4096, 1024, Path.GetTempPath(), null);
    var context = new ExecContext { Memory = memory };
    var key = new VConstant(SqlValue.Text(new string('x', 2048)), SqlType.Text);
    var join = new HashJoinOp(new Input(1), new Input(1), [key], [key], [Collation.Binary], null, JoinKind.Inner);
    join.Open(context);
    Assert.That(join.Next(context).Count, Is.EqualTo(1));
    Assert.That(memory.Used, Is.GreaterThanOrEqualTo(4096));
    join.Close();
    Assert.That(memory.Used, Is.Zero);
  }

  [TestCase(1024, false)]
  [TestCase(4096, true)]
  public void SharedHashBuildChargesOneEncodedCopyPerDistinctKey(int limit, bool fits)
  {
    using var memory = new QueryMemory(limit, 0, null, null);
    var context = new ExecContext { Memory = memory };
    var key = new VConstant(SqlValue.Text(new string('x', 2048)), SqlType.Text);
    var join = new HashJoinOp(new Input(1), new Input(1) { Batches = 10 },
        [key], [key], [Collation.Binary], null, JoinKind.Inner);
    var table = join.BuildTable(context);
    Assert.That(table != null, Is.EqualTo(fits));
    if (fits)
    {
      Assert.That(memory.Used, Is.GreaterThan(2048));
      long remaining = 0;
      join.ReturnTable(table, ref remaining);
    }
    Assert.That(memory.Used, Is.Zero);
  }

  [Test]
  public void SharedHashBuildRemainsChargedUntilTheOwnerReturnsIt()
  {
    using var memory = new QueryMemory(4096, 0, null, null);
    var context = new ExecContext { Memory = memory };
    var owner = HashJoin(new Input(1), new Input(1));
    var table = owner.BuildTable(context);
    var probe = HashJoin(new Input(1), new Input(2));
    probe.Share(table);
    probe.Open(context);
    Assert.That(probe.Next(context).Columns[1].I64[0], Is.EqualTo(1));
    probe.Close();
    probe.Unshare();
    Assert.That(memory.Used, Is.Positive);
    long remaining = 0;
    owner.ReturnTable(table, ref remaining);
    Assert.That(memory.Used, Is.Zero);
  }

  [Test]
  public void NestedLoopReleasesTheBuildAndClosesOnlyOpenedInputs()
  {
    using var memory = new QueryMemory(4096, 0, null, null);
    var context = new ExecContext { Memory = memory };
    var left = new Input(1);
    var right = new Input(2) { Batches = 5 };
    var join = new NestedLoopJoinOp(left, right, null, JoinKind.Left);
    join.Open(context);
    Assert.That(join.Next(context).Count, Is.EqualTo(5));
    Assert.That(memory.Used, Is.Positive);
    join.Close();
    join.Close();
    Assert.That(memory.Used, Is.Zero);
    right.FailAtEnd = true;
    Assert.Throws<InvalidOperationException>(() => join.Open(context));
    Assert.That(memory.Used, Is.Zero);
    join.Close();
    Assert.That(left.Closed, Is.EqualTo(left.Opened));
    Assert.That(right.Closed, Is.EqualTo(right.Opened));
  }

  [Test]
  public void WindowReleasesItsInputAndBudgetOnEarlyExitAndFailure([Values] bool multiple)
  {
    using var memory = new QueryMemory(4096, 0, null, null);
    var context = new ExecContext { Memory = memory };
    var input = new Input(1);
    var spec = new WindowSpecPlan
    {
      Name = "row_number", Type = SqlType.Integer, Arguments = [], Partition = [], Order = [],
      Descending = [], NullsFirst = [], Collations = [], PartitionCollations = [],
    };
    var window = new WindowOp(input, multiple ? [spec, spec] : [spec]);
    window.Open(context);
    Assert.That(window.Next(context).Count, Is.EqualTo(1));
    Assert.That(memory.Used, Is.Positive);
    window.Close();
    window.Close();
    Assert.That(memory.Used, Is.Zero);
    input.Fail = true;
    Assert.Throws<InvalidOperationException>(() => window.Open(context));
    window.Close();
    Assert.That(input.Closed, Is.EqualTo(input.Opened));
    Assert.That(memory.Used, Is.Zero);
  }

  [Test]
  public void RecursiveStepsReleaseTheirWorkingRowsAndBudgetWhenMaterializationEnds()
  {
    using var memory = new QueryMemory(1_000_000, 0, null, null);
    var context = new ExecContext { Memory = memory };
    var definition = new CteDefinition
    {
      Columns = [new OutputColumn("x", SqlType.Integer)],
      Recursive = true,
      RecursiveCollations = [Collation.Binary],
    };
    var first = new Input(1);
    var next = new Input(1);
    var cte = new RecursiveCteOp(definition, first, next);
    cte.Open(context);
    Assert.That(cte.Next(context).Count, Is.EqualTo(1));
    Assert.That(cte.Next(context), Is.Null);
    cte.Close();
    Assert.That(memory.Used, Is.Zero);
    Assert.That(context.WorkingTables, Is.Empty);

    next.Fail = true;
    cte.Open(context);
    Assert.That(cte.Next(context).Count, Is.EqualTo(1));
    Assert.Throws<InvalidOperationException>(() => cte.Next(context));
    cte.Close();
    Assert.That(next.Closed, Is.EqualTo(next.Opened));
    Assert.That(memory.Used, Is.Zero);
    Assert.That(context.WorkingTables, Is.Empty);
  }

  [Test]
  public void AnEarlyExitClosesTheActiveRecursiveInputAndReleasesBothSteps()
  {
    using var memory = new QueryMemory(4096, 0, null, null);
    var context = new ExecContext { Memory = memory };
    var definition = new CteDefinition
    {
      Columns = [new OutputColumn("x", SqlType.Integer)],
      Recursive = true,
      RecursiveCollations = [Collation.Binary],
    };
    var first = new Input(1);
    var next = new Input(2);
    var cte = new RecursiveCteOp(definition, first, next);
    foreach (var take in new[] { 1, 2, 1 })
    {
      cte.Open(context);
      for (var row = 1; row <= take; ++row)
      {
        Assert.That(cte.Next(context).Columns[0].I64[0], Is.EqualTo(row));
        Assert.That(context.WorkingTables, Is.Empty);
      }
      Assert.That(memory.Used, Is.Positive);
      cte.Close();
      cte.Close();
      Assert.That(first.Closed, Is.EqualTo(first.Opened));
      Assert.That(next.Closed, Is.EqualTo(next.Opened));
      Assert.That(memory.Used, Is.Zero);
    }
  }

  [Test]
  public void ARecursiveStepSharesTheBudgetWithTheWorkingRowsItStillReads()
  {
    // One integer row costs nine bytes. Each step fits by itself.
    using var memory = new QueryMemory(12, 0, null, null);
    var context = new ExecContext { Memory = memory };
    var definition = new CteDefinition { Columns = [new OutputColumn("x", SqlType.Integer)], Recursive = true };
    var next = new Input(2);
    var cte = new RecursiveCteOp(definition, new Input(1), next);
    cte.Open(context);
    Assert.That(cte.Next(context).Count, Is.EqualTo(1));
    Assert.That(Assert.Throws<ZoneTreeSqlException>(() => cte.Next(context)).Code, Is.EqualTo(ZoneTreeSqlErrorCode.NoMem));
    cte.Close();
    Assert.That(next.Closed, Is.EqualTo(1));
    Assert.That(context.WorkingTables, Is.Empty);
    Assert.That(memory.Used, Is.Zero);
  }

  [Test]
  public void ZeroLimitNeitherOpensNorClosesItsInput()
  {
    var input = new Input(1);
    var context = new ExecContext();
    var limit = new LimitOp(input, new VConstant(SqlValue.Integer(0), SqlType.Integer), null);
    limit.Open(context);
    Assert.That(limit.Next(context), Is.Null);
    limit.Close();
    Assert.That(input.Opened, Is.Zero);
    Assert.That(input.Closed, Is.Zero);
  }

  [Test]
  public void RecursiveLimitZeroLeavesTheAnchorUnopened()
  {
    var context = new ExecContext();
    var definition = new CteDefinition { Columns = [new OutputColumn("x", SqlType.Integer)], Recursive = true };
    var first = new Input(1);
    var cte = new RecursiveCteOp(definition, first, new Input(2), new VConstant(SqlValue.Integer(0), SqlType.Integer));
    cte.Open(context);
    Assert.That(cte.Next(context), Is.Null);
    cte.Close();
    Assert.That(first.Opened, Is.Zero);
    Assert.That(context.WorkingTables, Is.Empty);
  }
}
