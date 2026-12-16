# Refresh the embedded performance reports

Use one command per engine on the idle 20-core Linux x64 reference machine.
Run the commands from the repository root.

## Measure ZoneTree.Sql and update the reports

```bash
python3 scripts/refresh-perf.py
```

The command runs the ZoneTree.Sql workloads in [perf-query.md](../../docs/perf-query.md)
and [perf.md](../../docs/perf.md) sequentially. It refreshes both reports,
the README highlights and ten SVGs using the SQLite measurements in this folder.
It leaves the SQL import and server reports alone.

Use Python 3.10+, the .NET 11 SDK and the [Native AOT build prerequisites](../../docs/perf-imports.md#run-the-full-suite).
The first run also needs network access and SQLite 3.53.4 for the sample dump
export. The [dump preparer](../../scripts/fetch-import-dumps.py) verifies the
files in `.tmp/import-bench/dumps` and reuses them on later runs. Use
`--dumps DIRECTORY` to point to a different cache. No SQLite benchmarks run.

The script builds Release binaries from the checkout. The sample queries run
on freshly compacted databases with default parallelism. The main suite uses
all 20 processors, with Native AOT and JIT workloads as described in the report.
The script checks trial counts, row counts and checksums before updating files.
If a comparison contradicts a report headline, review the results before publishing.

## Measure SQLite and update the reference

```bash
python3 scripts/refresh-perf.py --refresh-sqlite
```

This command benchmarks **SQLite only**. It prepares the three sample databases
with `sqlite3`, runs the query and storage workloads, and measures all 22
TPC-H-derived queries twice at SF1 and three times at SF10. Allow extra time
for SF10. The script validates the complete run before replacing the reference
CSVs. It leaves the README, reports and charts untouched.

The next ZoneTree.Sql run uses the new reference. To apply it to an existing
ZoneTree.Sql run without measuring again, replay that run separately.

## Replay a run

The command prints the run directory under `.tmp/perf-refresh/`. It keeps
logs and query CSVs there and removes the private build and database directory.
Use `--work DIRECTORY` to select a different parent on the disk to measure.

Set `run` to the printed directory. The first command checks the published
files without writing. The second regenerates them. Neither runs a benchmark.

```bash
python3 scripts/refresh-perf.py --from-run "$run" --check
python3 scripts/refresh-perf.py --from-run "$run"
```

For a saved SQLite run, use its own directory and keep the SQLite flag.

```bash
python3 scripts/refresh-perf.py --refresh-sqlite --from-run "$run" --check
python3 scripts/refresh-perf.py --refresh-sqlite --from-run "$run"
```

## Reference data

These files preserve the SQLite results used for the published comparisons.

- `run.csv` records the SQLite library version, native load checkpoint in
  milliseconds and analytics load time in seconds.
- `profiles.csv` holds native, ADO.NET and Dapper operations per second.
- `workloads.csv` holds transaction rates, analytics and lifecycle times in
  milliseconds, and memory and file sizes in MiB.
- `tpch.csv` holds SQLite milliseconds per query at SF1 and SF10, trial counts
  where recorded, and the expected row count and checksum for both engines.
- `floor.csv` holds nanoseconds per operation.
- `warm.csv`, `first.csv`, `readers.csv` and `memory.csv` preserve the SQLite
  rows from the sample query driver. `check.csv` records input counts and
  result size ranges. The refresh also compares the prepared and ad hoc
  ZoneTree.Sql results for every input.

When the workload, machine or comparison settings change, review the reference
data and run the two commands separately, starting with SQLite.
