using System.Diagnostics;
using ZoneTree.Sql.Storage;
using ZoneTree.Transactional.Versioning;

namespace ZoneTree.Sql.Benchmarks;

/// <summary>
/// Splits single-threaded point reads (O1, O2) into their engine and SQL parts on the
/// OLTP benchmark's data and keys: statements, then raw reads with one transaction and
/// with a transaction per read, then the storage visit alone. The row cache is off unless
/// ZTSQL_ROWCACHE sets its size. With a loop time it repeats one part for a profiler.
/// </summary>
/// <remarks>
/// points [rows] [ops] [loop seconds] [o1|o2|o3|raw|begin|storage]
/// </remarks>
internal static class Points
{
  static readonly string[] Countries = Enumerable.Range(0, 40).Select(i => "C" + i.ToString("00")).ToArray();

  public static void Run(string directory, int rows, int ops, int loopSeconds, string loop)
  {
    var env = (string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : fallback;
    var options = new ZoneTreeSqlOptions
    {
      DataDirectory = directory,
      RowCacheSize = env("ZTSQL_ROWCACHE", 0),
      DiskSegmentOptions =
      {
        DefaultSparseArrayStepSize = env("ZTSQL_SPARSE", 64),
        CompressionMethod = env("ZTSQL_COMPRESS", 1) != 0 ? ZoneTree.Options.CompressionMethod.Zstd : ZoneTree.Options.CompressionMethod.None,
      },
    };
    using var db = ZoneTreeSqlDatabase.Open(options);
    using var session = db.OpenSession();
    session.Execute(Schema.Create);
    foreach (var index in Schema.Indexes)
      session.Execute(index);
    var insert = session.Prepare(Schema.Insert);
    var profiles = OltpBenchmark.Generate(rows, 42);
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
    session.Execute("COMMIT");
    db.Checkpoint();

    var r = new Random(7);
    var ids = Enumerable.Range(0, ops).Select(_ => (long)r.Next(1, rows + 1)).ToArray();
    var emails = ids.Select(id => $"user{id}@example.com").ToArray();
    var table = db.Catalog.Tables["profiles"];
    var keys = ids.Select(id => TableCodec.RowidKey(new KeyBuilder(), table.StorageId, id)).ToArray();
    var byId = session.Prepare(Schema.GetById);
    var byEmail = session.Prepare(Schema.GetByEmail);
    var query = session.Prepare(Schema.QueryCountryStatus);
    var tree = db.Store.Tree;
    long sink = 0;

    void O1()
    {
      foreach (var id in ids)
      {
        byId.Bind(1, id);
        while (byId.Step())
          sink += byId.GetUtf8(1).Length + byId.GetInt64(2);
        byId.Reset();
      }
    }
    void O2()
    {
      foreach (var email in emails)
      {
        byEmail.Bind(1, email);
        while (byEmail.Step())
          sink += byEmail.GetInt64(0);
        byEmail.Reset();
      }
    }
    void O3()
    {
      for (var i = 0; i < ops / 10; ++i)
      {
        query.Bind(1, Countries[i % Countries.Length]);
        query.Bind(2, i % 5);
        query.Bind(3, 50);
        while (query.Step())
          sink += query.GetInt64(0) + query.GetInt64(2);
        query.Reset();
      }
    }
    void Raw()
    {
      using var tx = tree.BeginReadOnlyTransaction();
      foreach (var k in keys)
      {
        if (tx.TryGet(in k, out var v))
          sink += v.Length;
      }
    }
    void Begin()
    {
      foreach (var k in keys)
      {
        using var tx = tree.BeginReadOnlyTransaction();
        if (tx.TryGet(in k, out var v))
          sink += v.Length;
      }
    }
    void Storage()
    {
      var storage = tree.Maintenance.ZoneTree;
      foreach (var k in keys)
      {
        var visitor = new FirstRecord();
        storage.VisitSegments(VersionedKey<StoreKey>.Data(in k, long.MaxValue), ref visitor);
        sink += visitor.Found ? 1 : 0;
      }
    }

    // The same 1,000 keys again and again: their records stay cached, so this is the
    // CPU cost of a read without the memory latency of a random one.
    var hotKeys = Enumerable.Range(0, ops).Select(i => keys[i % 1000]).ToArray();
    void StorageHot()
    {
      var storage = tree.Maintenance.ZoneTree;
      foreach (var k in hotKeys)
      {
        var visitor = new FirstRecord();
        storage.VisitSegments(VersionedKey<StoreKey>.Data(in k, long.MaxValue), ref visitor);
        sink += visitor.Found ? 1 : 0;
      }
    }
    var segment = tree.Maintenance.ZoneTree.Maintenance.DiskSegment;
    var searchKeys = keys.Select(k => VersionedKey<StoreKey>.Data(in k, long.MaxValue)).ToArray();
    var positions = searchKeys.Select(k => segment.GetFirstGreaterOrEqualPosition(in k)).ToArray();
    Console.WriteLine($"disk segment: {segment.GetType().Name} length {segment.Length:N0} parts {segment.GetPartCount()}");
    void Search()
    {
      foreach (var k in searchKeys)
        sink += segment.GetFirstGreaterOrEqualPosition(in k);
    }
    void KeyAt()
    {
      foreach (var p in positions)
        sink += segment.GetKey(p).Version;
    }
    void ValueAt()
    {
      foreach (var p in positions)
        sink += segment.GetValue(p).Value.Length;
    }
    var parts = new (string Name, Action Body, int PerRep)[]
    {
      ("O1 statement", O1, ops),
      ("O2 statement", O2, ops),
      ("O3 statement", O3, ops / 10),
      ("raw read, one transaction", Raw, ops),
      ("raw read, transaction per read", Begin, ops),
      ("storage visit, first record", Storage, ops),
      ("storage visit, 1,000 hot keys", StorageHot, ops),
      ("segment position search", Search, ops),
      ("segment key at position", KeyAt, ops),
      ("segment value at position", ValueAt, ops),
    };
    if (loopSeconds > 0)
    {
      var body = loop switch
      {
        "o1" => (Action)O1,
        "o2" => O2,
        "o3" => O3,
        "raw" => Raw,
        "begin" => Begin,
        "storage" => Storage,
        "hot" => StorageHot,
        "search" => Search,
        _ => throw new ArgumentException(loop),
      };
      body();
      Console.WriteLine($"looping {loop} pid {Environment.ProcessId}");
      var until = DateTime.UtcNow.AddSeconds(loopSeconds);
      while (DateTime.UtcNow < until)
        body();
      return;
    }
    foreach (var (_, body, _) in parts)
      body();
    var repeats = env("ZTSQL_REPEATS", 3);
    foreach (var (name, body, perRep) in parts)
    {
      var best = double.MaxValue;
      long allocated = 0;
      for (var i = 0; i < repeats; ++i)
      {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        body();
        sw.Stop();
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        best = Math.Min(best, sw.Elapsed.TotalNanoseconds / perRep);
      }
      Console.WriteLine($"{name,-34} {best,10:N0} ns {allocated / (double)perRep,8:N0} B");
    }
    GC.KeepAlive(sink);
  }

  struct FirstRecord : ISegmentRecordVisitor<VersionedKey<StoreKey>, VersionedValue<byte[]>>
  {
    public bool Found;

    public SegmentVisitAction Visit(in VersionedKey<StoreKey> key, in VersionedValue<byte[]> value)
    {
      Found = true;
      return SegmentVisitAction.Stop;
    }
  }
}
