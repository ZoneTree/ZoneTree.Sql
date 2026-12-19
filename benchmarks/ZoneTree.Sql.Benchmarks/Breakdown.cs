using System.Diagnostics;
using System.Text;
using ZoneTree.Sql.Storage;
using ZoneTree.Sql.Transactions;

namespace ZoneTree.Sql.Benchmarks;

/// <summary>
/// Splits the O3 index-range query into its parts: the statement end to end, the raw
/// index walk, and the raw row fetches, all on the same hot keys.
/// </summary>
internal static class Breakdown
{
  static readonly string[] Countries = Enumerable.Range(0, 40).Select(i => "C" + i.ToString("00")).ToArray();

  public static void Run(string directory, int rows, int reps, int loopSeconds = 0)
  {
    var env = (string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : fallback;
    var options = new ZoneTreeSqlOptions
    {
      DataDirectory = directory,
      RowCacheSize = env("ZTSQL_ROWCACHE", 65_536),
      DiskSegmentOptions =
      {
        Mode = env("ZTSQL_SINGLE", 0) != 0 ? ZoneTree.Options.DiskSegmentMode.SingleDiskSegment : ZoneTree.Options.DiskSegmentDefaultValues.Mode,
        DefaultSparseArrayStepSize = env("ZTSQL_SPARSE", 64),
        CompressionMethod = env("ZTSQL_COMPRESS", 1) != 0 ? ZoneTree.Options.CompressionMethod.Zstd : ZoneTree.Options.CompressionMethod.None,
        CompressionBlockSize = env("ZTSQL_BLOCK", 4 << 20),
        KeyCacheSize = env("ZTSQL_KEYCACHE", 1024),
        ValueCacheSize = env("ZTSQL_VALUECACHE", 1024),
        SearchHintPrefetchSize = env("ZTSQL_HINTS", ZoneTree.Options.DiskSegmentDefaultValues.SearchHintPrefetchSize),
        MaterializedEntryCacheSize = env("ZTSQL_MATERIALIZED", ZoneTree.Options.DiskSegmentDefaultValues.MaterializedEntryCacheSize),
        MaximumRecordCount = env("ZTSQL_PARTMAX", ZoneTree.Options.DiskSegmentDefaultValues.MaximumRecordCount),
        MinimumRecordCount = env("ZTSQL_PARTMIN", ZoneTree.Options.DiskSegmentDefaultValues.MinimumRecordCount),
      },
    };
    Console.WriteLine($"defaults: part max {new ZoneTree.Options.DiskSegmentOptions().MaximumRecordCount:N0} min {new ZoneTree.Options.DiskSegmentOptions().MinimumRecordCount:N0} hints {new ZoneTree.Options.DiskSegmentOptions().SearchHintPrefetchSize} materialized {new ZoneTree.Options.DiskSegmentOptions().MaterializedEntryCacheSize}");
    if (BenchStorage.Report)
      options.MaxDegreeOfParallelism = Environment.ProcessorCount;
    using var db = ZoneTreeSqlDatabase.Open(options);
    using var session = db.OpenSession();
    session.Execute(Schema.Create);
    foreach (var index in Schema.Indexes)
      session.Execute(Environment.GetEnvironmentVariable("ZTSQL_NOUNIQUE") == "1" ? index.Replace("UNIQUE ", "") : index);
    var insert = session.Prepare(Schema.Insert);
    var profiles = OltpBenchmark.Generate(rows, 42);
    var load = Stopwatch.StartNew();
    session.Execute("BEGIN");
    foreach (var p in profiles)
    {
      insert.Bind(1, p.Id);
      insert.Bind(2, p.Email);
      insert.Bind(3, p.Country);
      insert.Bind(4, p.Status);
      insert.Bind(5, p.Created);
      insert.Bind(6, p.Reputation);
      insert.Bind(7, p.Name);
      insert.Bind(8, p.Bio);
      insert.Execute();
    }
    var statements = load.Elapsed;
    session.Execute("COMMIT");
    var committed = load.Elapsed;
    db.Checkpoint();
    Console.WriteLine($"load: statements {statements.TotalNanoseconds / rows:N0} ns/row, commit {(committed - statements).TotalNanoseconds / rows:N0} ns/row, checkpoint {(load.Elapsed - committed).TotalMilliseconds:N0} ms");

    var table = db.Catalog.Tables["profiles"];
    var idx = db.Catalog.Indexes["profiles_country_status"];
    var query = session.Prepare(Schema.QueryCountryStatus);
    var groups = new List<long[]>();
    for (var g = 0; g < 40; ++g)
    {
      query.Bind(1, Countries[g]);
      query.Bind(2, g % 5);
      query.Bind(3, 50);
      var ids = new List<long>();
      while (query.Step())
        ids.Add(query.GetInt64(0));
      query.Reset();
      groups.Add([.. ids]);
    }

    long sink = 0;
    void EndToEnd()
    {
      for (var g = 0; g < 40; ++g)
      {
        query.Bind(1, Countries[g]);
        query.Bind(2, g % 5);
        query.Bind(3, 50);
        while (query.Step())
          sink += query.GetInt64(2);
        query.Reset();
      }
    }

    var tx = new Transaction(db.Store, readOnly: true, snapshotIsolation: false, recordUndo: false);
    var builder = new KeyBuilder();
    void IndexWalk()
    {
      for (var g = 0; g < 40; ++g)
      {
        builder.Clear();
        builder.WriteInt64(idx.StorageId);
        builder.WriteText(Encoding.UTF8.GetBytes(Countries[g]));
        builder.WriteInt64(g % 5);
        var lower = builder.ToKey();
        using var it = tx.CreateIterator(false, 0, true);
        it.Seek(lower);
        for (var i = 0; i < 50 && it.Next(); ++i)
          sink += it.CurrentValue.Length;
      }
    }

    var lowers = Enumerable.Range(0, 40).Select(g =>
    {
      builder.Clear();
      builder.WriteInt64(idx.StorageId);
      builder.WriteText(Encoding.UTF8.GetBytes(Countries[g]));
      builder.WriteInt64(g % 5);
      return builder.ToKey();
    }).ToArray();
    void CreateOnly()
    {
      for (var g = 0; g < 40; ++g)
      {
        using var it = tx.CreateIterator(false, 0, true);
      }
    }
    var shared = tx.CreateIterator(false, 0, true);
    void SeekOnly()
    {
      for (var g = 0; g < 40; ++g)
      {
        shared.Seek(lowers[g]);
        shared.Next();
        sink += shared.CurrentValue.Length;
      }
    }
    void SeekAndWalk()
    {
      for (var g = 0; g < 40; ++g)
      {
        shared.Seek(lowers[g]);
        for (var i = 0; i < 50 && shared.Next(); ++i)
          sink += shared.CurrentValue.Length;
      }
    }

    var keys = groups.Select(ids => ids.Select(id => TableCodec.RowidKey(new KeyBuilder(), table.StorageId, id)).ToArray()).ToArray();
    void RowFetch()
    {
      for (var g = 0; g < 40; ++g)
      {
        foreach (var k in keys[g])
        {
          if (tx.TryGet(in k, out var v))
            sink += v.Length;
        }
      }
    }

    var coldRandom = new Random(11);
    var distinct = Enumerable.Range(0, 200_000).Select(_ => TableCodec.RowidKey(new KeyBuilder(), table.StorageId, coldRandom.Next(1, rows + 1))).ToArray();
    var emails = Enumerable.Range(0, 100_000).Select(_ => $"user{coldRandom.Next(1, rows + 1)}@example.com").ToArray();
    var byEmail = session.Prepare(Schema.GetByEmail);
    var byId = session.Prepare(Schema.GetById);
    void Distinct()
    {
      var sw = Stopwatch.StartNew();
      foreach (var k in distinct)
      {
        if (tx.TryGet(in k, out var v))
          sink += v.Length;
      }
      Console.WriteLine($"{"cold distinct row fetch, per row",-34} {sw.Elapsed.TotalNanoseconds / distinct.Length,10:N0} ns");
      sw.Restart();
      foreach (var e in emails)
      {
        byEmail.Bind(1, e);
        while (byEmail.Step())
          sink += byEmail.GetInt64(0);
        byEmail.Reset();
      }
      Console.WriteLine($"{"O2 statement, cold, per query",-34} {sw.Elapsed.TotalNanoseconds / emails.Length,10:N0} ns");
      sw.Restart();
      for (var i = 0; i < 100_000; ++i)
      {
        byId.Bind(1, coldRandom.Next(1, rows + 1));
        while (byId.Step())
          sink += byId.GetInt64(2);
        byId.Reset();
      }
      Console.WriteLine($"{"O1 statement, cold, per query",-34} {sw.Elapsed.TotalNanoseconds / 100_000,10:N0} ns");
    }

    var random = new Random(7);
    var cold = Enumerable.Range(0, 2000).Select(_ => TableCodec.RowidKey(new KeyBuilder(), table.StorageId, random.Next(1, rows + 1))).ToArray();
    void ColdFetch()
    {
      foreach (var k in cold)
      {
        if (tx.TryGet(in k, out var v))
          sink += v.Length;
      }
    }

    void Measure(string name, Action action, int perRep)
    {
      for (var i = 0; i < 3; ++i)
        action();
      var before = GC.GetAllocatedBytesForCurrentThread();
      var sw = Stopwatch.StartNew();
      for (var i = 0; i < reps; ++i)
        action();
      sw.Stop();
      var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
      var n = (double)reps * perRep;
      Console.WriteLine($"{name,-34} {sw.Elapsed.TotalNanoseconds / n,10:N0} ns {allocated / n,10:N0} B");
    }

    if (loopSeconds > 0)
    {
      Console.WriteLine("looping");
      var until = DateTime.UtcNow.AddSeconds(loopSeconds);
      while (DateTime.UtcNow < until)
        EndToEnd();
      return;
    }
    if (Environment.GetEnvironmentVariable("ZTSQL_COLDONLY") == "1")
    {
      Distinct();
      Distinct();
      return;
    }
    Measure("O3 statement, per query", EndToEnd, 40);
    Measure("index walk of 50, per query", IndexWalk, 40);
    Measure("iterator create+dispose", CreateOnly, 40);
    Measure("seek + 1 next on a reused iterator", SeekOnly, 40);
    Measure("seek + 50 next, reused iterator", SeekAndWalk, 40);
    Measure("50 hot row fetches, per query", RowFetch, 40);
    Measure("hot row fetch, per row", RowFetch, 2000);
    Measure("random row fetch, per row", ColdFetch, 2000);
    tx.Dispose();
    GC.KeepAlive(sink);
  }
}
