#!/usr/bin/env python3
"""Time trusted SQL dumps with sqlite3 and one or more ztsql builds in WAL mode with synchronous=NORMAL.

  python3 scripts/bench-import.py
  python3 scripts/bench-import.py --phase charts
  python3 scripts/bench-import.py --ztsql ztsql dump.sql

With no dump arguments, prepare the three samples and publish ztsql
in Release Native AOT for Linux x64 unless --ztsql is supplied.
The default suite saves individual measurements and SVG charts under
.tmp/import-bench/results/. Custom comparisons print results only.
Custom dumps should leave journal_mode and synchronous unchanged.
Each process creates a fresh database. The timer includes
startup, commit and close. Disk usage is measured after close, before
reopening and checking the rows. Both checks are untimed.
Allocation profiling and peak memory run separately, outside the timer.
With a systemd user manager and cgroup v2, peak memory includes file cache.
"""
import argparse
import csv
from ctypes.util import find_library
import errno
import os
from pathlib import Path
import re
import shutil
import stat
from statistics import median
import subprocess
import sys
import tempfile
import time

from import_charts import SAMPLES, write_charts


DEFAULT_WORK = Path(__file__).resolve().parents[1] / ".tmp/import-bench"
SCOPE = ["systemd-run", "--user", "--scope", "--quiet", "-p", "MemoryAccounting=yes", "--", "sh", "-ec"]
GROUP = """
IFS=: read -r id controllers path < /proc/self/cgroup
group=/sys/fs/cgroup$path
test "$id" = 0
test -r "$group/memory.peak"
test -r "$group/memory.stat"
"""


def has_memory_scope():
    return (sys.platform == "linux" and shutil.which("systemd-run") and
            subprocess.run([*SCOPE, GROUP], stderr=subprocess.DEVNULL).returncode == 0)


def rss_timer():
    if sys.platform == "linux":
        if shutil.which("time"):
            return ["time"]
        if shutil.which("busybox"):
            return ["busybox", "time"]
    return []


def cold_copy(dump, root):
    # Charge the input cache to each import even if the original dump is already hot.
    # Only evict pages from our own temporary copy.
    copy = Path(root) / "input.sql"
    with dump.open("rb") as source, copy.open("wb") as target:
        shutil.copyfileobj(source, target, length=1024 * 1024)
        target.flush()
        os.fsync(target.fileno())
        os.posix_fadvise(target.fileno(), 0, 0, os.POSIX_FADV_DONTNEED)
    return copy


def footprint(load, source, root):
    # Keep the scope alive through CLI shutdown to read the kernel's high-water
    # mark. The Python sampler stays outside it. Use stdout for the two readings.
    script = GROUP + """
echo "$group"
output=$1
shift
"$@" > "$output"
read -r peak < "$group/memory.peak"
echo "$peak"
"""
    output = Path(root) / "output"
    command = [*SCOPE, script, "import", output, *load]
    with subprocess.Popen(command, stdin=source, stdout=subprocess.PIPE) as proc:
        group = Path(os.fsdecode(proc.stdout.readline().strip()))
        file_peak = 0
        while proc.poll() is None:
            try:
                stats = dict(line.split() for line in (group / "memory.stat").read_text().splitlines())
            except OSError as error:
                # The scope can disappear immediately after close.
                if error.errno in (errno.ENOENT, errno.ENODEV):
                    break
                raise
            file_peak = max(file_peak, int(stats["file"]))
            time.sleep(0.005)
        if proc.wait():
            raise subprocess.CalledProcessError(proc.returncode, load)
        peak = int(proc.stdout.readline())
    return output.read_bytes(), {"peak total": peak, "peak file cache (sampled)": file_peak}


def measure(load, source, root, metric, ztsql):
    if metric == "time":
        start = time.perf_counter()
        output = subprocess.check_output(load, stdin=source)
        return output, {"seconds": time.perf_counter() - start}

    if metric in ("rss", "footprint"):
        # A small launcher avoids inheriting the Python parent's RSS high-water mark
        # in wait4. Measure the uninstrumented CLI, including process shutdown.
        report = Path(root) / "rss"
        timer = rss_timer()
        command = [*timer, "-f", "%M", "-o", report, *load] if timer else load
        if metric == "footprint":
            output, measurements = footprint(command, source, root)
        else:
            output, measurements = subprocess.check_output(command, stdin=source), {}
        if timer:
            measurements["peak RSS"] = int(report.read_text()) * 1024
        return output, measurements

    env = None
    if ztsql:
        load = [load[0], "--memory-stats", *load[1:]]
        pattern = rb"ztsql managed bytes allocated=(\d+) live_after_gc=(\d+)"
        labels = ("managed allocated", "managed live after GC")
    else:
        env = dict(os.environ, LD_PRELOAD="libmemusage.so", LC_ALL="C")
        pattern = rb"heap total: (\d+), heap peak: (\d+)"
        labels = ("native heap allocated", "native heap peak")
    result = subprocess.run(load, stdin=source, capture_output=True, env=env)
    stats = re.search(pattern, result.stderr)
    if result.returncode or not stats:
        raise SystemExit(f"Cannot measure allocations for {load[0]}. "
                         f"Use --memory-runs 0 for timing only.\n{result.stderr.decode(errors='replace')}")
    return result.stdout, dict(zip(labels, map(int, stats.groups()), strict=True))


def disk_usage(db):
    # Include the whole ztsql directory or the SQLite file and any surviving
    # sidecars. Keep the dump, initialization script and reports out of the sum.
    paths = [db, *db.rglob("*")] if db.is_dir() else [db, *db.parent.glob(db.name + "-*")]
    seen = set()
    allocated = 0 if hasattr(os.stat_result, "st_blocks") else None
    logical = 0
    for path in paths:
        info = path.stat()
        key = (info.st_dev, info.st_ino)
        if key in seen:
            continue
        seen.add(key)
        if stat.S_ISREG(info.st_mode):
            logical += info.st_size
        if allocated is not None:
            allocated += info.st_blocks * 512
    sizes = {"file bytes": logical}
    if allocated is not None:
        sizes["disk bytes"] = allocated
    return sizes


def prepare_samples(work, ztsql):
    repo = Path(__file__).resolve().parents[1]
    temp = work / "temp"
    temp.mkdir(parents=True, exist_ok=True)
    os.environ["TMPDIR"] = str(temp)
    try:
        subprocess.run([sys.executable, repo / "scripts/fetch-import-dumps.py", work / "dumps"], check=True)
        if not ztsql:
            subprocess.run([
                "dotnet", "publish", repo / "tools/ZoneTree.Sql.Cli", "-c", "Release", "-r", "linux-x64",
                "--disable-build-servers", "-p:UseSharedCompilation=false",
                "--artifacts-path", work / "artifacts", "-o", work / "cli",
            ], cwd=work, check=True)
            ztsql = [str(work / "cli/ztsql")]
    except subprocess.CalledProcessError as error:
        raise SystemExit(error.returncode) from error
    except OSError as error:
        raise SystemExit(f"Could not prepare the benchmark: {error}") from error
    dumps = [work / "dumps" / f"{name}.sql" for name in SAMPLES]
    return dumps, ztsql


def trial(dump, ztsql, metric, work):
    with tempfile.TemporaryDirectory(dir=work) as root:
        if metric == "footprint":
            dump = cold_copy(dump, root)
        db = Path(root) / "db"
        if ztsql:
            command = [ztsql, "-q", "--bail", "--sync", "normal", "-m", "list", "--no-header"]
            load = [*command, db, "-c", "PRAGMA journal_mode; PRAGMA synchronous;", "-f", dump]
        else:
            command = ["sqlite3", "-batch", "-bail", "-list", "-noheader"]
            # Use -init on the import connection. With -bail, sqlite3 3.53.4
            # exits after -cmd without reading the dump on stdin.
            init = Path(root) / "init.sql"
            init.write_text("PRAGMA synchronous=NORMAL; PRAGMA journal_mode=WAL; PRAGMA synchronous;\n")
            load = [*command, "-init", init, db]
        with dump.open("rb") as source:
            output, measurements = measure(load, source, root, metric, ztsql)
        if metric == "time":
            measurements.update(disk_usage(db))
        settings = output.splitlines()[:2]
        if settings != [b"wal", b"1"]:
            raise SystemExit(f"{ztsql or 'sqlite3'} expected WAL and synchronous=NORMAL, got {settings}")

        def query(sql):
            return subprocess.check_output([*command, db, sql], text=True).splitlines()

        tables = query("SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")
        tables = [t for t in tables if not t.startswith("sqlite_")]
        if not tables:
            raise SystemExit(f"{dump} created no tables")
        counts = query("".join('SELECT count(*) FROM "' + t.replace('"', '""') + '";' for t in tables))
        return measurements, dict(zip(tables, map(int, counts), strict=True))


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("dumps", type=Path, nargs="*", help="SQL files (default: Sakila, Northwind and Employees)")
    parser.add_argument("--phase", choices=["all", "charts"], default="all",
                        help="Run the suite or redraw the SVGs from the saved imports.csv")
    parser.add_argument("--work", type=Path,
                        help="Build, database and report directory (default for samples: .tmp/import-bench)")
    parser.add_argument("--ztsql", action="append", help="Path to ztsql, repeat to compare builds")
    parser.add_argument("--runs", type=int, help="Trials per engine (default: 9 for the suite, 3 for custom dumps)")
    parser.add_argument("--memory-runs", type=int, help="Trials per memory metric (default: --runs, 0 for timing only)")
    parser.add_argument("--footprint-only", action="store_true",
                        help="Measure peak total memory, file cache and RSS only (requires Linux cgroup v2 and systemd --user)")
    args = parser.parse_args()
    work = (args.work or (Path.cwd() if args.dumps else DEFAULT_WORK)).resolve()
    directory = work / "results"
    if args.phase == "charts":
        if args.dumps or args.ztsql or args.footprint_only or args.runs is not None or args.memory_runs is not None:
            parser.error("--phase charts reads the saved sample report and accepts only --work")
        write_charts(directory)
        return
    if args.runs is None:
        args.runs = 3 if args.dumps else 9
    if args.runs < 1:
        parser.error("--runs must be positive")
    memory_runs = args.runs if args.memory_runs is None else args.memory_runs
    if memory_runs < 0:
        parser.error("--memory-runs cannot be negative")
    rss = rss_timer()
    scope = memory_runs and has_memory_scope()
    if args.footprint_only and not scope:
        parser.error("--footprint-only requires a positive memory run count and a systemd user scope with memory.peak")
    save_report = not (args.dumps or args.ztsql or args.footprint_only)
    if not args.dumps:
        args.dumps, args.ztsql = prepare_samples(work, args.ztsql)
    elif args.work:
        work.mkdir(parents=True, exist_ok=True)
    native = not args.footprint_only and sys.platform == "linux" and find_library("memusage")
    if memory_runs and not rss:
        print("Peak RSS unavailable (requires Linux and GNU or BusyBox time).")
    if memory_runs and not scope:
        print("Peak total unavailable (requires a systemd user scope with cgroup v2 memory.peak).")
    if memory_runs and not native and not args.footprint_only:
        print("SQLite native allocations unavailable (requires glibc libmemusage.so).")
    metrics = [("footprint" if scope else "rss", memory_runs if scope or rss else 0)]
    if not args.footprint_only:
        metrics = [("time", args.runs), *metrics, ("alloc", memory_runs)]
    print("Both engines use WAL and synchronous=NORMAL", flush=True)
    records = []
    for dump in args.dumps:
        results = {engine: {} for engine in [None, *(args.ztsql or ["ztsql"])]}
        expected = None
        for metric, runs in metrics:
            for attempt in range(1, runs + 1):
                for engine, samples in results.items():
                    if metric == "alloc" and not engine and not native:
                        continue
                    measurements, counts = trial(dump, engine, metric, work)
                    if expected is None:
                        expected = counts
                        print(f"{dump}  {len(counts)} tables, {sum(counts.values()):,} rows", flush=True)
                    if counts != expected:
                        raise SystemExit(f"Row counts differ for {engine or 'sqlite3'}: {counts} vs {expected}")
                    for label, value in measurements.items():
                        samples.setdefault(label, []).append(value)
                        if save_report:
                            records.append((dump.stem, sum(counts.values()), "ztsql" if engine else "sqlite3",
                                            attempt, label, value))
            if metric == "time":
                for engine, samples in results.items():
                    times = samples["seconds"]
                    sizes = [f"{median(samples[key]) / 2**20:.2f} MiB {label}"
                             for key, label in (("disk bytes", "on disk"), ("file bytes", "in files")) if key in samples]
                    print(f"  {engine or 'sqlite3'}  median {median(times):.3f}s  " +
                          " ".join(f"{sample:.3f}s" for sample in times) + "  " + ", ".join(sizes), flush=True)
                    samples.clear()
        if memory_runs:
            print("  Memory (one trial per pass)" if memory_runs == 1 else f"  Memory medians ({memory_runs} trials per pass)")
            for engine, samples in results.items():
                values = [f"{label} {median(v) / 2**20:.2f} MiB" for label, v in samples.items()]
                print(f"  {engine or 'sqlite3'}  " + ",  ".join(values), flush=True)
    if save_report:
        directory.mkdir(exist_ok=True)
        with (directory / "imports.csv").open("w", newline="") as output:
            writer = csv.writer(output)
            writer.writerow(("dump", "rows", "engine", "trial", "metric", "value"))
            writer.writerows(records)
        print(f"Reports: {directory}")
        write_charts(directory)


if __name__ == "__main__":
    main()
