#!/usr/bin/env python3
"""Measure one engine at a time. The default updates reports, --refresh-sqlite updates reference CSVs.

  python3 scripts/refresh-perf.py
  python3 scripts/refresh-perf.py --refresh-sqlite
  python3 scripts/refresh-perf.py --from-run .tmp/perf-refresh/run-...
"""
import argparse
from datetime import date
import os
from pathlib import Path
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
from perf_report import render
from perf_results import REFERENCE, TPCH_REPEATS, csv_rows, refresh_sqlite, sqlite_version


ROOT = Path(__file__).resolve().parents[1]
BENCH = "ZoneTree.Sql.Benchmarks"
NATIVE = "zonetree-sql-native"
ROWS = "1000000"
OPS = "100000"


def build(work, run, sqlite=False):
    for name, project, aot in [
        ("aot", BENCH, True), ("jit", BENCH, False),
        ("first", "ZoneTree.Sql.FirstQuery", True), ("floor", "ZoneTree.Sql.Floor", False),
        ("runner", "ZoneTree.Sql.Query", True), ("cli", "ZoneTree.Sql.Cli", True),
    ]:
        if sqlite and name == "cli":
            continue
        path = ROOT / ("tools" if name == "cli" else "benchmarks") / project
        extra = ["-r", "linux-x64"] if aot else []
        # Every project enables AOT locally. A global PublishAot flag would also
        # apply to every target of their dependencies, including the mapper's
        # netstandard2.0 generator. BenchAot switches it on for the benchmarks.
        if aot and project == BENCH:
            extra.append("-p:BenchAot=true")
        run("build-" + name, "dotnet", "publish" if aot else "build", path,
            "-c", "Release", "-f", "net11.0", *extra, "--disable-build-servers", "-m:1",
            "-p:UseSharedCompilation=false", "-p:NuGetAudit=false",
            "--artifacts-path", work / (name + "-art"), "-o", work / name)


def sample_queries(work, dumps, run, sqlite=False):
    # The same verified dumps as bench-query.py. Only the selected database is created.
    run("dumps", sys.executable, ROOT / "scripts/fetch-import-dumps.py", dumps)
    check = "PRAGMA wal_checkpoint(TRUNCATE);"
    if sqlite:
        cli = ["sqlite3", "-batch", "-bail", "-list", "-noheader", "-init"]
        init = work / "setup.sql"
        init.write_text("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;\n")
    else:
        cli = [work / "cli/ztsql", "-q", "--bail", "--sync", "normal", "-m", "list", "--no-header"]
    for name in ("sakila", "northwind", "employees"):
        db = work / "databases" / name / ("sqlite.db" if sqlite else "zt")
        dump = dumps / (name + ".sql")
        db.parent.mkdir(parents=True)
        if sqlite:
            with dump.open("rb") as source:
                run("load-" + name, *cli, init, db, stdin=source)
            run("compact-" + name, *cli, os.devnull, db, "VACUUM; " + check)
            output = run("checkpoint-" + name, *cli, os.devnull, db, check)
        else:
            run("load-" + name, *cli, db, "-f", dump, "-c", "VACUUM;")
            output = run("checkpoint-" + name, *cli, db, "-c", check)
        if output.strip() != "0|0|0":
            raise ValueError(f"{name} has a nonempty checkpoint: {output}")
    flag = "--sqlite-only" if sqlite else "--zonetree-only"
    for phase in ("check", "warm", "memory", "first", "readers"):
        text = run("query-" + phase, work / "runner/ZoneTree.Sql.Query", phase, "", flag)
        if sqlite:
            sqlite_version(text, phase)
        elif not text.startswith(f"{phase} / ZoneTree.Sql only / server GC False / ZoneTree.Sql default parallelism 16\n"):
            raise ValueError(f"Unexpected query runtime in {phase}")
        if phase == "check" and csv_rows(work / "results/check.csv") != csv_rows(REFERENCE / "check.csv"):
            raise ValueError("Query inputs or row counts changed")


def main_suite(work, run, sqlite=False):
    aot = work / "aot" / BENCH
    jit = ["dotnet", work / "jit" / (BENCH + ".dll")]
    floor = ["dotnet", work / "floor/ZoneTree.Sql.Floor.dll", ROWS]
    native = "sqlite-raw" if sqlite else NATIVE
    engine = "sqlite" if sqlite else "zonetree-sql"
    # Run one subprocess at a time. O8 and both O10 mixes share the accounts database.
    layouts = ("",) if sqlite else ("", "single-")
    for prefix in layouts:
        def case(name, *args):
            run(prefix + name, *args, single=bool(prefix))

        case("sf1", aot, "tpch", "1", native, str(TPCH_REPEATS[1]))
        case("analytics", aot, "analytics", "2000000", native, "3")
        if not prefix:
            case("sf10", aot, "tpch", "10", native, str(TPCH_REPEATS[10]))
        case("native", aot, ROWS, OPS, native)
        case("ado", aot, ROWS, OPS, engine + "-ado")
        if not prefix:
            case("dapper", *jit, ROWS, OPS, engine + "-dapper")
        case("workloads", aot, "workloads", ROWS, OPS, "o8,o9,o10,o11,l4", engine)
        case("lifecycle", *jit, "workloads", ROWS, OPS, "l1,l3" if prefix else "l1,l2,l3", engine)

    if sqlite:
        run("floor", *floor, "--sqlite-only")
        return
    run("breakdown", aot, "breakdown", ROWS, "200")
    run("bulk", aot, "bulk", ROWS, "3")
    run("floor", *floor, "--zonetree-only")
    run("keys", *floor, "keys", "--zonetree-only")
    run("lifecycle-full", *jit, "workloads", ROWS, OPS, "o8,o10,l1,l2,l3", "zonetree-sql")
    for prefix in ("", "single-"):
        run(prefix + "q13", aot, "tpch", "1", NATIVE, str(TPCH_REPEATS[1]), "13", single=bool(prefix))


def measure(parent, dumps, sqlite=False):
    parent.mkdir(parents=True, exist_ok=True)
    output = Path(tempfile.mkdtemp(prefix="sqlite-" if sqlite else "run-", dir=parent))
    print(f"Saving measurements in {output}", flush=True)
    logs = output / "logs"
    logs.mkdir()
    (output / "date").write_text(date.today().isoformat())
    env = {k: v for k, v in os.environ.items() if not k.startswith("ZTSQL_")}
    env.pop("DOTNET_TieredCompilation", None)
    env.update(LC_ALL="C.UTF-8", DOTNET_CLI_TELEMETRY_OPTOUT="1", PYTHONDONTWRITEBYTECODE="1")

    def run(name, *args, single=False, stdin=None):
        print(name, flush=True)
        log = logs / name
        with log.open("w") as stream:
            result = subprocess.run(args, cwd=work, env=dict(env, ZTSQL_SINGLE_FILE="1" if single else "0"),
                                    stdin=stdin, stdout=stream, stderr=subprocess.STDOUT)
        text = log.read_text()
        if result.returncode or "CHECK FAILED" in text or "MISMATCH" in text:
            raise ValueError(f"{name} failed. See {log}\n{text[-1500:]}")
        return text

    # Every driver that deletes its data directory gets a private, disposable path.
    with tempfile.TemporaryDirectory(dir=output) as temp:
        work = Path(temp)
        env.update(TMPDIR=temp, TMP=temp, TEMP=temp, DOTNET_BUNDLE_EXTRACT_BASE_DIR=temp)
        build(work, run, sqlite)
        sample_queries(work, dumps, run, sqlite)
        (output / "query").mkdir()
        (work / "results").rename(output / "query/results")
        env.update(ZTSQL_REPORT="1", ZTSQL_DOP=str(len(os.sched_getaffinity(0))),
                   ZTSQL_BENCH_DATA=str(work / "data"), DOTNET_TieredCompilation="0",
                   ZTSQL_FIRST_QUERY_AOT=str(work / "first/ZoneTree.Sql.FirstQuery"))
        main_suite(work, run, sqlite)
    return output


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--work", type=Path, default=ROOT / ".tmp/perf-refresh", help="Parent for fresh run directories")
    parser.add_argument("--dumps", type=Path, default=ROOT / ".tmp/import-bench/dumps", help="Sample dump cache")
    parser.add_argument("--refresh-sqlite", action="store_true", help="Measure only SQLite and update only benchmarks/reference/")
    parser.add_argument("--from-run", type=Path, help="Replay the selected engine's saved run without building or timing")
    parser.add_argument("--check", action="store_true", help="Verify saved results against the repo without writing files")
    args = parser.parse_args()
    if args.check and not args.from_run:
        parser.error("--check needs --from-run")
    update = refresh_sqlite if args.refresh_sqlite else render
    if args.from_run and args.check:
        update(args.from_run.resolve(), True)
        return
    if not args.from_run and (sys.platform != "linux" or os.uname().machine != "x86_64" or len(os.sched_getaffinity(0)) != 20):
        parser.error("The published profiles and SQLite reference use 20 CPUs on Linux x64.")
    import fcntl
    with open(__file__) as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            parser.error("A benchmark refresh is already running in this checkout.")
        output = args.from_run.resolve() if args.from_run else measure(args.work.resolve(), args.dumps.resolve(), args.refresh_sqlite)
        update(output, False)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError) as error:
        raise SystemExit(f"Performance refresh failed: {error}") from error
