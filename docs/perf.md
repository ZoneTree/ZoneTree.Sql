# ZoneTree.Sql performance

Measurements and the facts that shaped the design. Every number names its benchmark,
so it can be rerun.

## Machine

Intel Core Ultra 7 265KF (20 cores), 62 GB RAM, NVMe SSD, Linux, .NET 10, server GC,
`DOTNET_TieredCompilation=0`.

## Engine floor (phase 0)

`benchmarks/ZoneTree.Sql.Floor`: ZoneTree 2.2.0's MVCC tree used directly, with the
key-value lowering an ideal SQL planner would produce, against SQLite 3.50 through raw
SQLitePCLRaw calls and through Microsoft.Data.Sqlite 10. 1M rows of 100-byte values, keys
`(storage id, rowid)` in ZoneTree's `CompositeKey` format. ZoneTree uses the `Shared` WAL
without WAL compression; SQLite uses WAL with `synchronous=NORMAL`, a 1 GB page cache and
mmap. Rerun:

```bash
cd benchmarks/ZoneTree.Sql.Floor
dotnet build -c Release
DOTNET_TieredCompilation=0 dotnet bin/Release/net10.0/ZoneTree.Sql.Floor.dll 1000000
DOTNET_TieredCompilation=0 dotnet bin/Release/net10.0/ZoneTree.Sql.Floor.dll 1000000 keys
```

| Operation | ZoneTree MVCC | SQLite raw | Microsoft.Data.Sqlite |
| --- | ---: | ---: | ---: |
| Autocommit insert, no index | 1.42 µs | 19.0 µs | 21.0 µs |
| Autocommit insert, 4 secondary indexes | 5.43 µs | 110 µs | |
| Bulk insert, one transaction, per row | 281 ns | 555 ns | |
| Random point read, 1 thread, memory | 1,234 ns (`byte[]` keys) | 1,061 ns | 1,628 ns |
| Random point read, 16 threads, per op | 132 ns | 433 ns | |
| Point read, new command per call (Dapper-like) | | | 2,942 ns |
| Full scan, per row, read-only transaction | 63–102 ns | 68 ns (step + column) | |
| `count(*)`, `sum(length(v))`, per row | | 23.6 ns | |

## What the numbers decided

- **Inline key prefix.** ZoneTree's B+tree leaves store keys in arrays. With `byte[]`
  keys every comparison dereferences a heap object, and random reads miss the cache. A
  struct key with its first 15 bytes inline (`StoreKey`) made random MVCC point reads
  26% faster (849 → 627 ns) and plain-tree reads 45% faster (498 → 274 ns) in the same
  run. Keys of up to 15 bytes, such as `(storage id, rowid)`, allocate nothing.
- **Writes are the large win.** Autocommit inserts are 13× faster than SQLite with no
  index and 20× faster with four. The SQL layer must not give this back.
- **Point reads have little headroom.** The MVCC floor with inline keys is about 1.7×
  under raw SQLite. About 150 ns of each read is beginning and ending a read-only
  transaction; one shared transaction read in 700 ns against 849.
- **Single-threaded scans cannot beat SQLite's VM.** The MVCC iterator costs 63–102 ns
  per row against SQLite's 24 ns inside its bytecode loop: ZoneTree's iterator merges
  segments and checks visibility per record. Analytics therefore wins through parallel
  scans over key ranges. The disk segment exposes positional key access
  (`GetFirstGreaterOrEqualPosition`, `GetKey(index)`), which gives exact split points
  and row-count estimates through public API.

## ZoneTree changes that would raise the ceiling

Work in this repository may not change ZoneTree, so these are proposals for the engine's
author, each with the SQL-layer workaround in use:

| Change | Gain | Workaround in use |
| --- | --- | --- |
| Batch `Next` on transaction iterators | Removes the per-row operation counter and read-range update; the 63–102 ns per row floor is the analytics ceiling | One `Next` per row |
| Bounded transaction iterators | Exact read ranges, no read past the bound | Range checks per row on encoded keys |
| `TryAdd` in transactions | One seek per insert with a caller-given key | `TryGetForUpdate` then `Upsert` |
| Prefix drop in MVCC merges | Constant-time space reclaim for `DROP TABLE` | Tombstone per key |
| Savepoints in MVCC transactions | No undo log | Before-image undo log |

## SQL layer against the floor (phase 2)

`benchmarks/ZoneTree.Sql.Benchmarks` runs workloads O1–O7 over a profile table (1M rows,
three secondary indexes) through prepared statements: ZoneTree.Sql's native API against
raw SQLite. Measured after the bulk load and a checkpoint, on the data set above:

| Measurement | Time |
| --- | ---: |
| Raw MVCC point read, sparse step 1024 | 1,290 ns |
| Raw MVCC point read, sparse step 64 | 1,040 ns |
| Raw MVCC point read, sparse step 16 | 960 ns |
| Statement point select, sparse step 64 | 1,120 ns |
| Raw MVCC bulk load: one read and four writes per row | 4,040 ns |
| Statement bulk load per row (same work) | 5,100 ns |
| SQLite bulk load per row | 2,400 ns |

- **The statement layer adds 80–170 ns to a point read.** Point reads are bounded by the
  engine's disk-segment search (sparse-array binary search, then a search inside the block).
- **The sparse step is the read knob.** 64 is the default: 20% faster reads than ZoneTree's
  1024, with a quarter of the sparse-array memory of 16. Disk compression costs nothing
  measurable once blocks are cached.
- **Large single-transaction loads are bounded by the engine's write cost** (about 900 ns
  per write into a 4M-record tree with random keys). A larger memory segment helps 10%; the
  async WAL does not help. Statement-level parallel writes inside one transaction are the
  planned way past it.
