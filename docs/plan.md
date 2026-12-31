# ZoneTree.Sql plan

ZoneTree.Sql is an embedded SQL database for .NET, MIT licensed, built on ZoneTree alone. It must be faster
than SQLite on every workload of a published benchmark suite, and provide the SQL that applications use every
day. This document covers the goals, the decisions, the phases and their exit gates, the benchmarks, the
correctness strategy, the ZoneTree changes we may ask for, and the risks. [design.md](design.md) is the
technical design that the phases implement.

## Goals

1. **Faster than SQLite, measured like for like.** Defined [below](#what-faster-than-sqlite-means).
2. **The main SQL functionality.** The [SQL surface](#sql-surface) lists it in tiers; tiers 1 and 2 ship in 1.0.
3. **Correct.** ACID, serializable by default, crash safe. sqllogictest, differential and metamorphic testing,
   crash and fault injection, and an integrity checker that runs after every test check it.
4. **Only ZoneTree.** The shipped package depends on the ZoneTree NuGet package and nothing else, so its
   only transitive dependencies are ZoneTree's own: System.IO.Hashing and ZstdSharp.Port. Tests and
   benchmarks may use NUnit, BenchmarkDotNet and Microsoft.Data.Sqlite.

### What "faster than SQLite" means

- **Like for like.** The same machine, the same in-process embedding, the same data, and equal result
  checksums. Each comparison uses the same API layer on both sides: our ADO.NET provider against
  Microsoft.Data.Sqlite, and our native API against raw SQLitePCLRaw calls. It also uses the same durability
  class (see [durability](design.md#55-durability)).
- **Every benchmark in the suite**, at 1 and 16 threads, with data that fits the configured caches and data
  4× larger than them.
- **Reported, with budgets, but not required to win:** open time, time to the first query in a new process,
  peak memory and disk size. The budget for each is within 2× of SQLite.
- The targets in the [benchmark suite](#benchmark-suite) are first estimates. Phase 0 measures the engine
  floor and resets them. Lowering a target later needs a written reason in [perf.md](perf.md).

## Decisions

| Decision | Choice | Consequence |
| --- | --- | --- |
| Dialect | SQLite syntax with strict types | SQLite grammar, type names, functions and parameter styles. Every column has one fixed type, as in SQLite `STRICT` tables. Rows are compact, and kernels are typed and can use SIMD. |
| SQL semantics | Follow the [dialect policy](design.md#6-types-and-semantics). Preserve strict types, integrity and predictable results. | Compare shared behavior with SQLite and document intentional [differences](differences.md). |
| Engine | ZoneTree as released (2.2.x). Measured engine changes are allowed. | No phase waits for an unreleased engine change. Every [engine ask](#zonetree-engine-asks) has a workaround in the SQL layer. |
| Frameworks | `net10.0` and `net11.0` | Generic math, `SearchValues`, `FrozenDictionary`, `Vector512` and the newest JIT are available without polyfills. The library is AOT-compatible and trimmable. |
| APIs in 1.0 | An ADO.NET provider and a native API | Dapper and existing ADO.NET code work. The native API allows zero-allocation execution. The EF Core provider comes after 1.0. |
| Storage | One transactional `ZoneTree<byte[], byte[]>` for data, indexes and the catalog, plus one plain tree for non-transactional metadata | A commit spans every table and index, and DDL is transactional. See [design.md §2](design.md#2-storage-layout). |
| Concurrency | Optimistic MVCC with many writers. `SERIALIZABLE` by default, `SNAPSHOT` on request, and an optional serialized-writer mode that behaves like SQLite | Reads never block. Conflicts are reported as retryable errors, and autocommit statements retry by themselves. |
| Execution | Vectorized push pipelines for queries, plus direct paths for single-row statements. No code is generated at run time. | AOT-safe. Point queries skip the pipeline machinery, and scans, joins and aggregates run in batches. |
| Database shape | A directory, or one file | A directory holds ZoneTree's files as they are. `Single File=True` keeps them in one file, a ZoneTree single-file container ([design.md §2.7](design.md#27-single-file-databases)). `:memory:` databases use ZoneTree's in-memory file provider. |
| Process model | One process opens a database | A lock keeps a second process out: the `LOCK` file of a directory, or the database file itself. An ADO.NET connection waits for it up to its busy timeout. Access from several processes is out of scope for 1.0. |

**Naming:** the public types use the prefix `ZoneTreeSql` (`ZoneTreeSqlDatabase`, `ZoneTreeSqlSession`,
`ZoneTreeSqlStatement`, `ZoneTreeSqlConnection`, `ZoneTreeSqlCommand`) in the namespace `ZoneTree.Sql`,
following the product-prefix convention of Microsoft.Data.Sqlite, Npgsql and MySqlConnector.

**Storage key:** a struct key with its first 15 bytes inline, not `byte[]`: the phase 0
floor showed it makes random point reads 26% faster (see [perf.md](perf.md)).

**ZoneTree changes:** work in this repository does not change ZoneTree. The
[engine asks](#zonetree-engine-asks) are proposals for the engine's author; every one has
a workaround in the SQL layer.

## Architecture at a glance

```text
 Application
   │   ADO.NET: Connection, Command, DataReader, DbBatch, DbDataSource
   │   Native: Database, Session, Statement (Bind / Step / Get*)
   ▼
 Session ─── transaction state: autocommit or explicit, savepoints, undo log, retry
   │
 Front end ─ Lexer → Parser → AST → Binder (catalog, types, functions, collations)
   │
 Planner ─── rewrites → cost-based physical plan (statistics) → plan cache (database-wide)
   │
 Executor ── direct paths: PointGet, BatchPointGet, single-row DML
   │         vectorized pipelines: scan, filter, project, join, aggregate, sort, window
   ▼
 Storage ─── key codec, row codec, table and index access, constraints,
   │         metadata locks, rowid allocator, drop reaper, statistics
   ▼
 ZoneTree ── transactional tree (rows, indexes, catalog) + plain system tree + maintainers
```

## Phases

| Phase | Content | Exit gate |
| --- | --- | --- |
| 0. Groundwork and the engine floor | Repository, CI, benchmark harness, SLT runner, engine floor measurements | Floors and overhead budgets written down; the SLT runner passes the corpus on SQLite |
| 1. Storage core | Codecs, catalog, transactions, table and index access, integrity check | Storage-API benchmarks within 1.3× of the floor |
| 2. Walking skeleton | A thin SQL slice end to end, native API v1, ADO.NET v1 | OLTP benchmarks O1–O7 meet their targets |
| 3. Complete front end | Full parser, binder, type system, scalar functions | 100% of the SLT corpus parses; expression differential clean |
| 4. Query engine | Vectorized executor, all core operators, DML with constraints | SLT corpus passes; A1–A4 meet targets |
| 5. Optimizer and statistics | Cost-based planning, statistics, subquery unnesting, EXPLAIN | TPC-H-derived queries correct and meeting targets; plan-diversity tests pass |
| 6. SQL completeness | Tier 2 of the SQL surface | Feature matrix complete; O8 meets its target |
| 7. Performance engineering | Profiling, parallel query, spill, engine asks, AOT | Every benchmark target met |
| 8. Hardening and release | Crash, fault, fuzz and metamorphic campaigns; docs; format freeze | Zero known correctness bugs; 1.0 |

Every phase starts with a plan check-in and ends at its gate. A phase that misses its performance gate fixes
the cause before the next phase widens the surface. Structural overhead is cheapest to remove while the
surface is small.

### Phase 0: groundwork and the engine floor

- **Repository:** `ZoneTree.Sql.slnx`; `Directory.Build.props` with `net10.0;net11.0`, `LangVersion` 15,
  `IsAotCompatible`, `AnalysisMode` All and deterministic builds; central package management; ZoneTree's
  `.editorconfig` (two-space indent, LF); and the layout in [design.md §12](design.md#12-code-layout).
- **CI:** GitHub Actions build and test on Linux and Windows, plus a nightly long-test job.
- **The ZoneTree reference:** a `PackageReference` to ZoneTree 2.2.x.
- **The engine floor:** BenchmarkDotNet and scenario measurements of ZoneTree 2.2 MVCC with `byte[]` keys and
  values:
  - read-only transaction begin and end, and `TryGet` in memory and on disk;
  - write plus commit, under `Shared` and `AsyncShared`;
  - per-row iterator cost, forward and reverse, in read-only and serializable transactions;
  - large transactions, rollback, and durable commits at 1 and 16 threads;
  - `byte[]` keys against `Memory<byte>` keys.

  The same workloads run on SQLite through Microsoft.Data.Sqlite and through raw SQLitePCLRaw. The results go
  to [perf.md](perf.md) as the **SQL overhead budget** per operation: what the SQL layer may add on top of the
  engine floor and still meet each target.
- **Benchmark harness:** a scenario runner modelled on ZoneTree's profile-store benchmark. It runs a child
  process per engine and releases workers through a common start gate. It writes checksums and Markdown,
  JSON and SVG reports, and keeps curated reference results under `benchmarks/reference/<os>/`. Engines:
  `zonetree-sql-native`, `zonetree-sql-ado`, `sqlite-raw` and `sqlite-ado`. In phase 0 the ZoneTree.Sql
  adapters are a hand-written key-value lowering of each workload: the ideal output of the future planner.
- **SLT runner:** a sqllogictest runner, validated first against SQLite itself, which proves the runner
  before it judges us.

**Gate:** floors measured and budgets agreed; the runner passes the corpus on SQLite; repeated harness runs
agree within noise.

### Phase 1: storage core

- **Codecs:** the key codec writes ZoneTree's `CompositeKey` byte format directly into spans. The row codec
  writes the schema-versioned row format. The value model covers SQL types and typed values. See
  [design.md §2–3](design.md#2-storage-layout).
- **Catalog:** descriptors, persistence in the transactional tree, immutable in-memory snapshots, stable
  storage ids and column ids, and the system tree.
- **Database lifecycle:** options, the directory and single-file layouts, the lock, maintainers, `:memory:`,
  and recovery steps (load the catalog, resume the reaper).
- **Transactions:** the session transaction manager, isolation mapping, conflict reporting, the undo log,
  statement atomicity, savepoints, autocommit retry, durability modes, and serialized-writer mode. See
  [design.md §5](design.md#5-transactions).
- **Table access:** row insert, update and delete with index maintenance; primary key, `UNIQUE` and
  `NOT NULL` enforcement; `PointGet`; bounded range scans; metadata locks; the rowid allocator; the drop reaper.
- **`PRAGMA integrity_check` logic:** every index entry matches its row and the reverse, every row decodes,
  and unique constraints hold. It is built now, because every later test calls it.
- **Tests:**
  - property tests for the codecs: order preservation and round trips over at least a million random cases,
    plus agreement with `CompositeKey.Decode`;
  - transaction semantics: atomicity, savepoints, conflicts, recovery;
  - crash harness v1 against the storage API.

**Gate:** storage-API benchmarks are within 1.3× of the phase 0 floor: a row insert with 4 indexes, a
primary-key read, and an index range read.

### Phase 2: walking skeleton

- **SQL subset:**
  - `CREATE TABLE` with types, `PRIMARY KEY`, `NOT NULL` and `UNIQUE`; `CREATE INDEX`; `DROP`;
  - `INSERT ... VALUES` with parameters;
  - `SELECT` columns from one table with `WHERE` (`=`, `<`, `>`, `AND`), `ORDER BY` and `LIMIT`;
  - `UPDATE` and `DELETE` with `WHERE`;
  - `BEGIN`, `COMMIT`, `ROLLBACK`.
- A minimal parser, binder and planner, with index selection for equalities and ranges. Direct executor
  paths: `PointGet`, `IndexPointGet`, range scan with a filter. The database-wide plan cache.
- **Native API v1** and **ADO.NET v1:** connection, command, parameter, data reader, transaction and provider
  factory, enough for Dapper. Settle the type prefix.
- **CLI shell v1** (`ztsql <dir>`): a read-eval loop, `.tables`, `.schema`, `.timer`.
- **Benchmarks:** O1–O7 against SQLite through both API layers.

**Gate:** O1–O7 meet their targets at 1 and 16 threads, through ADO.NET and the native API. A miss is fixed
here, before the surface widens.

### Phase 3: complete front end

- **Lexer and parser** for the whole tier 1 and tier 2 grammar, including statements the executor does not
  run yet. Source positions go into errors. An AST printer allows round-trip tests.
- **Binder:** scopes, CTEs, correlated subqueries, view expansion, type inference and coercion, collations,
  function overload resolution, and parameter typing.
- **Scalar functions:** SQLite's core, math and date/time functions, as scalar and vectorized kernels with
  SQL `NULL` semantics.
- **Tests:**
  - every statement of the SLT corpus parses;
  - SQLite's syntax-diagram examples parse;
  - the parser is a fuzz target;
  - an expression differential runs random expressions over literals against SQLite.

**Gate:** 100% of the corpus statements in the dialect parse. The parser fuzzer runs 100 million inputs
without a crash or a hang. The expression differential shows no mismatch outside the documented differences
from SQLite.

### Phase 4: query engine

- **Executor:** the vectorized pipeline executor (data chunks, selection vectors, pipeline breakers) and the
  operator set in [design.md §9](design.md#9-execution-engine).
- **DML pipelines** enforce `PRIMARY KEY`, `UNIQUE`, `NOT NULL`, `CHECK` and foreign keys (`RESTRICT` and
  `NO ACTION`), with Halloween protection and `RETURNING`.
- **A rule-based planner:** heuristic join order and index selection. Phase 5 makes it cost-based.
- **Memory accounting per query:** a query over its budget fails cleanly. Phase 7 adds spilling.

**Gate:** the cross-engine files of the SLT corpus pass, except for a reviewed list of documented
differences. A1–A4 meet their targets.

### Phase 5: optimizer and statistics

- **Rewrites:**
  - predicate normalization and pushdown, projection pruning, outer-join simplification;
  - subquery unnesting (Neumann and Kemper, *Unnesting Arbitrary Queries*);
  - index multi-seek for `IN` lists, index union for `OR`;
  - `LIMIT` pushdown, constant folding.
- **Costing:**
  - a cost model and cardinality estimation;
  - statistics: maintained row counts; `ANALYZE` with distinct counts from HyperLogLog sketches, most common
    values, histograms and null fractions; automatic analysis after enough changes;
  - access-path choice: key prefixes, avoiding sorts, covering indexes;
  - join ordering by dynamic programming (DPccp) up to 12 relations, greedy above;
  - join algorithm choice, and Bloom filters pushed from hash joins into scans.
- **`EXPLAIN`, `EXPLAIN QUERY PLAN`, `EXPLAIN ANALYZE`** with rows and time per operator.
- **Plan-diversity test mode:** forced alternative plans must return identical results.

**Gate:** the 22 TPC-H-derived queries return the same results as SQLite and meet target A5. Plan-diversity
runs over the SLT corpus find no mismatch.

### Phase 6: SQL completeness

Tier 2 of the [SQL surface](#sql-surface): window functions, recursive CTEs, upsert, `INSERT OR ...`,
`RETURNING` on every DML statement, views, triggers, foreign-key actions, deferred constraints, generated
columns, `ALTER TABLE`, temporary tables, collations, JSON, PRAGMAs, `sqlite_schema`, `VACUUM`,
`VACUUM INTO`, `REINDEX`. Also the registration API for user functions, aggregates and collations, plus
`DbBatch`, `DbDataSource` and `GetSchema`.

**Gate:** every row of the feature matrix has tests and passes. O8 (TPC-C-like) meets its target.

### Phase 7: performance engineering

- A profiling campaign over the whole suite.
- Allocation audits: no allocation per row in steady state, and an allocation budget per OLTP statement.
- SIMD kernels.
- Parallel query: morsel-driven over key-range splits (asks E6 and E8).
- Spilling to disk for sort, hash aggregate and hash join.
- Out-of-row storage for large values.
- Adopting the engine asks that measured well.
- Default tuning for SQL workloads: mutable segment size, caches, prefetch.
- AOT and trimming validation, and startup time.

**Gate:** every target of the benchmark suite is met at 1 and 16 threads and at both data sizes, and the
reference report is published.

### Phase 8: hardening and release

- **Campaigns:**
  - at least 10_000 crash cycles, and fault injection;
  - fuzzing of the parser, binder and codecs;
  - differential and metamorphic runs until a full week finds no new bug;
  - the serializability checker;
  - a 72-hour soak with integrity checks.
- **Release:**
  - documentation pages for zonetree.dev: getting started, SQL reference, differences from SQLite, tuning,
    durability;
  - samples: Dapper, ASP.NET;
  - the CLI shell finished;
  - NuGet packaging with SourceLink and symbols;
  - the on-disk format frozen and version-stamped.

**Gate:** zero known correctness bugs; frozen format; published benchmark report; 1.0.

### After 1.0

The EF Core provider; online schema changes (`CREATE INDEX` that does not block writers); full-text search
through ZoneTree.FullTextSearch; `ATTACH`; a change feed for replication; a storage backend on ZoneTree.Cluster
domains for per-table trees once it ships (see [design.md §2.6](design.md#26-the-storage-seam)); a virtual
table API; access from several processes.

## SQL surface

Tier 1 is built in phases 2–5, tier 2 in phase 6, and tier 3 after 1.0.

| Area | Tier 1 | Tier 2 | Tier 3 |
| --- | --- | --- | --- |
| Tables | `CREATE TABLE [IF NOT EXISTS]`, column types, `PRIMARY KEY` (composite, `INTEGER PRIMARY KEY` as rowid), `NOT NULL`, `UNIQUE`, `DEFAULT`, `CHECK`, `COLLATE`, `DROP TABLE [IF EXISTS]`; `STRICT` and `WITHOUT ROWID` accepted | `AUTOINCREMENT`, `FOREIGN KEY` with actions, `DEFERRABLE`, generated columns (virtual, stored), `CREATE TABLE ... AS SELECT`, `ALTER TABLE` (rename table, rename/add/drop column), `CREATE TEMP TABLE` | Type-changing `ALTER COLUMN`, `ANY` columns |
| Indexes | `CREATE [UNIQUE] INDEX`, composite, `ASC`/`DESC`, `DROP INDEX` | Partial (`WHERE`), expression indexes, `INCLUDE` covering columns (extension), `REINDEX` | Online build |
| Queries | `SELECT`, `DISTINCT`, `WHERE`, `GROUP BY`, `HAVING`, `ORDER BY` (`NULLS FIRST/LAST`, `COLLATE`), `LIMIT/OFFSET`; inner, left, right, full, cross, natural joins and `USING`; scalar, `IN`, `EXISTS` and correlated subqueries; derived tables; `WITH`; `UNION [ALL]`, `INTERSECT`, `EXCEPT`; `VALUES` | `WITH RECURSIVE`, `MATERIALIZED` hints; window functions (all of SQLite's, frames `ROWS`/`RANGE`/`GROUPS`, `EXCLUDE`, named windows); aggregate `FILTER`; table-valued `json_each`, `json_tree`, `generate_series` | Virtual tables |
| DML | `INSERT ... VALUES` (multi-row) / `SELECT` / `DEFAULT VALUES`, `UPDATE`, `DELETE` | `INSERT OR REPLACE/IGNORE/ABORT/FAIL/ROLLBACK`, `REPLACE`, upsert `ON CONFLICT ... DO NOTHING/DO UPDATE`, `UPDATE ... FROM`, `RETURNING` | `UPDATE`/`DELETE` with `ORDER BY ... LIMIT` |
| Expressions | Operators, `CASE`, `CAST`, `BETWEEN`, `IN`, `LIKE`, `GLOB`, `IS [NOT] DISTINCT FROM`, `COLLATE`, parameters `?`, `?NNN`, `:a`, `@a`, `$a` | `REGEXP`, JSON `->` and `->>` | |
| Functions | SQLite core scalar, math and date/time functions; `count`, `sum`, `total`, `avg`, `min`, `max`, `group_concat`, `string_agg` | JSON functions; user-defined scalar, aggregate and window functions; collation registration | Statistical aggregates |
| Views and triggers | | `CREATE VIEW`, `CREATE TRIGGER` (`BEFORE`/`AFTER`/`INSTEAD OF`, `FOR EACH ROW`, `WHEN`) | Recursive triggers |
| Transactions | `BEGIN [DEFERRED/IMMEDIATE/EXCLUSIVE]`, `COMMIT`, `END`, `ROLLBACK` | `SAVEPOINT`, `RELEASE`, `ROLLBACK TO`, `BEGIN ... READ ONLY` and snapshot isolation (extensions), `SELECT ... FOR UPDATE` in snapshot isolation | |
| Administration | `EXPLAIN`, `EXPLAIN QUERY PLAN`, `PRAGMA table_info/index_list/index_info/integrity_check/synchronous` | `ANALYZE`, `VACUUM`, `VACUUM INTO`, `PRAGMA foreign_keys/foreign_key_list/busy_timeout/case_sensitive_like/optimize/write_concurrency/query_memory_limit`, `sqlite_schema` view, `EXPLAIN ANALYZE` | `ATTACH`, FTS |

## Benchmark suite

Each OLTP benchmark runs through both API layers (ADO.NET and native, against Microsoft.Data.Sqlite and raw
SQLitePCLRaw), at 1 and 16 threads, with 1M and 20M rows. 20M rows exceeds the configured caches. SQLite runs
in WAL mode with `synchronous=NORMAL` unless a benchmark is durable, and gets the same cache budget as
ZoneTree. A target is a throughput ratio over SQLite: ≥ 2× means at least twice as fast. Phase 0 resets the
targets.

| Id | Workload | Target |
| --- | --- | --- |
| O1 | Point `SELECT` by `INTEGER PRIMARY KEY` | ≥ 1.5× at 1 thread, ≥ 2× at 16 |
| O2 | Point `SELECT` by a unique secondary index | ≥ 1.5× |
| O3 | Index range with `LIMIT 50`, fetching rows (the profile-store queries) | ≥ 2× |
| O4 | Autocommit `INSERT`, with 0 and with 4 secondary indexes | ≥ 10× |
| O5 | Autocommit `UPDATE` by primary key, changing an indexed column | ≥ 10× |
| O6 | Autocommit `DELETE` by primary key | ≥ 10× |
| O7 | Bulk load of 10M rows in one transaction (prepared `INSERT`), and `INSERT ... SELECT` | ≥ 1.5× |
| O8 | TPC-C-like new-order/payment mix, and a bank transfer (read two rows, update two rows) | ≥ 3× at 16 threads, ≥ 1.2× at 1 |
| O9 | Durable commits (`synchronous=FULL` on both) | ≥ 1× at 1 thread (both wait for one sync), ≥ 3× at 16 (shared syncs) |
| O10 | Mixed 95/5 and 50/50 read/write at 16 threads | ≥ 3× |
| O11 | Hot-row contention: counter updates on 10 keys | ≥ 1× in serialized-writer mode; optimistic mode reported |
| A1 | `count(*)`, `sum`, `avg`, `min`, `max` over 10M rows | ≥ 3× |
| A2 | `GROUP BY` with low and high cardinality | ≥ 3× |
| A3 | Top-N (`ORDER BY` non-indexed column `LIMIT 100`), and a full sort of 1M rows | ≥ 3× |
| A4 | Fact (10M) ⋈ dimension (100K) with a filter and `GROUP BY` | ≥ 3× |
| A5 | TPC-H-derived, scale factors 1 and 10, all 22 queries | ≥ 5× in total, no query slower |
| A6 | `count(DISTINCT ...)`, `row_number() OVER (PARTITION BY ...)` | ≥ 3× |
| A7 | `LIKE 'prefix%'` and `LIKE '%infix%'` over text | ≥ 2× |
| L1 | Open time: empty, 20M rows, after a crash | Within 2× |
| L2 | Time to the first query in a new process (JIT, ReadyToRun, NativeAOT) | Within 2× under AOT; reported for JIT |
| L3 | Peak memory; disk size after load and after settling | Within 2× |
| L4 | `CREATE INDEX` on 10M rows; `DROP TABLE` of 10M rows | ≥ 1×; the drop's visible latency is constant |

**Policy, from ZoneTree's benchmarks:**

- Reference runs use `DOTNET_TieredCompilation=0` and server GC on a quiet machine, with a fresh process per
  engine.
- Development runs take at most 3 minutes.
- Equal checksums across engines are required.
- Only curated reference results are committed.
- The TPC-H-derived data comes from an in-house generator that follows the specification. Results are
  called TPC-H-derived, not TPC-H, as TPC's fair-use rules require.

## Correctness strategy

1. **sqllogictest.** Run SQLite's public-domain sqllogictest corpus (millions of queries, designed to run
   across engines), honoring `skipif`/`onlyif`. It is fetched by a script into `tests/corpus/`, not
   committed. Our own feature tests use the same format under `tests/sql/`, one file per feature.
2. **Differential testing against SQLite.** Generated schemas, data and queries inside the semantics we share
   with SQLite. Results are compared without regard to order unless the query has `ORDER BY`.
   Classify discrepancies as correctness defects, optional compatibility improvements or intentional
   differences. Test the expected failure and its effects on data. Check diagnostic wording only when
   the text itself is part of the contract, such as a message supplied by a trigger.
3. **Metamorphic oracles,** which need no reference engine: ternary logic partitioning (TLP), NoREC and pivoted
   query synthesis (PQS), the methods of SQLancer. **Plan diversity:** every query also runs under forced
   alternative plans (each join algorithm, each access path, other join orders, batch sizes 1, 7 and 2_048,
   parallelism on and off), and the results must be identical.
4. **Storage invariants.** `PRAGMA integrity_check` runs after every test file, every crash recovery and
   every fuzz case.
5. **Transactions.**
   - Anomaly tests for each isolation level: dirty read, lost update, write skew, phantom.
   - A history checker for serializability over randomized concurrent workloads: list-append and bank
     invariants.
   - Tests of statement atomicity, savepoints, retry, and the schema-change rule.
6. **Crash and faults.**
   - A worker process is killed at random points, like ZoneTree's `cluster-crash-worker`. After each restart:
     the committed transactions form a prefix, every durable commit is present, and the integrity check
     passes.
   - A fault-injecting `IFileStreamProvider` injects I/O errors, short writes and a full disk.
   - The in-memory provider gives fast cycles.
7. **Fuzzing.** The parser and binder end only in a result or a `ZoneTreeSqlException`: no other exception, no
   hang. The codecs decode random bytes through their Try paths without throwing.
8. **Coverage.** At least 90% line coverage in the storage and transaction layers.

## ZoneTree engine asks

Each ask is adopted only after a benchmark shows it pays. It ships in a ZoneTree release, and the SQL layer
works without it.

| Id | Ask | Why | Workaround without it |
| --- | --- | --- | --- |
| E1 | Batch scan on transaction iterators: fill spans of keys and values, or visit records | Today every `Next` increments and decrements an operation counter, and in serializable transactions updates the read range under a lock. A batch pays this once per batch, which lets vectorized scans run at storage speed. | One `Next` per row |
| E2 | Bounded transaction iterators (lower and upper bounds, inclusive or exclusive) | The scan stops at the bound without reading the next key. The read set then records exactly the scanned range, so there are fewer false conflicts. | `Range(from, to)` for closed and prefix ranges (`prefix` … `prefix + 0xFF`), or an unbounded iterator |
| E3 | Insert-if-absent in a transaction (`TryAdd`) | One seek, and the conflict is registered, for every `INSERT` with a caller-given key and every unique index entry | `TryGetForUpdate` followed by `Upsert` |
| E4 | Prefix drop for transactional trees: merges remove every version under dropped key prefixes | `DROP TABLE`, `TRUNCATE` and `DROP INDEX` reclaim space without writing a tombstone per key | The reaper deletes keys in batches of transactions |
| E5 | Savepoints in MVCC transactions (partial rollback to a mark) | Removes the SQL-layer undo log and its memory, and the extra write-set entries that an undo leaves behind | The undo log of before-images |
| E6 | Key-range split points and approximate counts, from disk segment parts and sparse indexes | Parallel scans, sampling for `ANALYZE`, cost estimates | Statistics from full scans; no parallel scans |
| E7 | Span lookups (`TryGet` and `Seek` with `ReadOnlySpan<byte>`) for byte-keyed trees | Point reads without an array per lookup key | An exact-size array per lookup, or `Memory<byte>` keys if the phase 0 spike favors them |
| E8 | Documented, tested concurrent iteration inside one transaction | Parallel scans inside a transaction | Parallel scans only in read-only transactions, if those prove safe |
| E9 | A live copy: a live backup written straight into a new tree, or a restore that moves the files of a local generation instead of copying them | An online backup ([design.md §1.1](design.md#11-online-backup)) writes the database's files twice, into a generation and then into the copy, and needs twice its size meanwhile | A generation in a work directory beside the destination, then a restore |
| E10 | A cancellation token on the restores | A cancelled backup stops only between the restores of its two trees | The token is checked between them |
| E11 | A documented capture point: `CreateGenerationAsync` captures the tree and calls its store before it returns | A backup captures its two trees under one lock, so no DDL commits between them | ZoneTree 2.2's behavior, pinned by OnlineBackupTests |

## Risks

| Risk | Mitigation |
| --- | --- |
| Per-row MVCC iterator overhead caps scan speed | Measured in phase 0; E1 and E2; projection and filter pushdown into the scan |
| GC pressure: an array per key and value, and decoded strings | Strings stay as UTF-8 references until the API boundary; buffers are pooled; the `Memory<byte>` key spike; E7; server GC guidance |
| Optimistic conflicts under contention on hot rows | Automatic retry for autocommit statements, backoff, serialized-writer mode, conflict metrics |
| Memory footprint above SQLite's, from the mutable segment | Defaults sized for SQL rows; budget L3; documented tuning |
| JIT warm-up on the first query | NativeAOT and ReadyToRun guidance; budget L2; cheap static initialization |
| One MVCC tree limits write scaling (ZoneTree.Cluster measured 669K transactions per second at 16 threads on one tree) | Still far above SQLite. The storage seam allows per-table trees on ZoneTree.Cluster after 1.0. |
| Optimizer bugs returning wrong results | Plan-diversity testing, metamorphic oracles, the differential against SQLite |
| Schema changes racing with transactions | Metadata locks plus one rule: a stale snapshot gets a retryable error. See [design.md §5.6](design.md#56-metadata-locks-and-schema-changes). |
| Large statements in explicit transactions hold large undo logs | The undo log keeps references, not copies; spilling in phase 7; E5 |
| SQL surface creep | Tiers decide; the SLT corpus and the feature matrix arbitrate |
| Benchmarks comparing different durability | A fixed like-for-like matrix in the harness, recorded in every report |
| A dependency on an unreleased engine change | Every ask has a working fallback |

## How we work

- **Before each phase:** a plan check-in.
- **Every pull request:** unit tests plus the SLT smoke subset. A change that may affect performance shows
  benchmark results before and after.
- **Benchmarks:** development runs take at most 3 minutes. Reference runs follow the benchmark policy.
- **Engine changes:** only when a phase or a measured gain needs them, and after agreeing on them.
- **Formats:** unreleased formats change in place, with no migration. From 1.0 on, the on-disk format
  carries a version and has an upgrade path.
- **Dependencies:** the shipped package references ZoneTree only.
- **Style:** ZoneTree's conventions: `.editorconfig`, analyzers, NUnit, central package versions.

## Not in 1.0

The EF Core provider, access from several processes, `ATTACH`, virtual tables (other than table-valued
functions, built in or registered), full-text search, loadable extensions, compatibility with the SQLite file
format, online schema changes, and replication.
