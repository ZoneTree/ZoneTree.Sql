#!/usr/bin/env python3
"""Time trusted SQL dumps with sqlite3 and one or more ztsql builds in WAL mode with synchronous=NORMAL.

  python3 scripts/bench-import.py --ztsql ztsql --ztsql .tmp/new/ztsql dump.sql

Use dumps that leave journal_mode and synchronous unchanged. Each process
creates a fresh database under the current directory. The timer includes
startup, commit and close. Reopening and checking the rows are untimed.
Allocation profiling and peak RSS run separately, outside the timer.
"""
import argparse
from ctypes.util import find_library
import os
from pathlib import Path
import re
import shutil
from statistics import median
import subprocess
import sys
import tempfile
import time


def measure(load, source, root, metric, ztsql):
    if metric == "time":
        start = time.perf_counter()
        output = subprocess.check_output(load, stdin=source)
        return output, {"seconds": time.perf_counter() - start}

    if metric == "rss":
        # A small launcher avoids inheriting the Python parent's RSS high-water mark
        # in wait4. Measure the uninstrumented CLI, including process shutdown.
        report = Path(root) / "rss"
        timer = ["time"] if shutil.which("time") else ["busybox", "time"]
        output = subprocess.check_output([*timer, "-f", "%M", "-o", report, *load], stdin=source)
        return output, {"peak RSS": int(report.read_text()) * 1024}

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


def trial(dump, ztsql, metric):
    with tempfile.TemporaryDirectory(dir=".") as root:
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
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dumps", type=Path, nargs="+")
    parser.add_argument("--ztsql", action="append", help="Path to ztsql, repeat to compare builds")
    parser.add_argument("--runs", type=int, default=3)
    parser.add_argument("--memory-runs", type=int, help="Trials per memory metric (default: --runs, 0 for timing only)")
    args = parser.parse_args()
    if args.runs < 1:
        parser.error("--runs must be positive")
    memory_runs = args.runs if args.memory_runs is None else args.memory_runs
    if memory_runs < 0:
        parser.error("--memory-runs cannot be negative")
    rss = sys.platform == "linux" and (shutil.which("time") or shutil.which("busybox"))
    native = sys.platform == "linux" and find_library("memusage")
    if memory_runs and not rss:
        print("Peak RSS unavailable (requires Linux and GNU or BusyBox time).")
    if memory_runs and not native:
        print("SQLite native allocations unavailable (requires glibc libmemusage.so).")
    print("Both engines use WAL and synchronous=NORMAL", flush=True)
    for dump in args.dumps:
        results = {engine: {} for engine in [None, *(args.ztsql or ["ztsql"])]}
        expected = None
        for metric, runs in [("time", args.runs), ("rss", memory_runs if rss else 0), ("alloc", memory_runs)]:
            for _ in range(runs):
                for engine, samples in results.items():
                    if metric == "alloc" and not engine and not native:
                        continue
                    measurements, counts = trial(dump, engine, metric)
                    if expected is None:
                        expected = counts
                        print(f"{dump}  {len(counts)} tables, {sum(counts.values()):,} rows", flush=True)
                    if counts != expected:
                        raise SystemExit(f"Row counts differ for {engine or 'sqlite3'}: {counts} vs {expected}")
                    for label, value in measurements.items():
                        samples.setdefault(label, []).append(value)
            if metric == "time":
                for engine, samples in results.items():
                    times = samples["seconds"]
                    print(f"  {engine or 'sqlite3'}  median {median(times):.3f}s  " +
                          " ".join(f"{sample:.3f}s" for sample in times), flush=True)
        if memory_runs:
            print(f"  Memory medians ({memory_runs} separate trials per metric)")
            for engine, samples in results.items():
                values = [f"{label} {median(v) / 2**20:.2f} MiB" for label, v in samples.items() if label != "seconds"]
                print(f"  {engine or 'sqlite3'}  " + ",  ".join(values), flush=True)


if __name__ == "__main__":
    main()
