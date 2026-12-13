#!/usr/bin/env python3
"""Time trusted SQL dumps with sqlite3 and one or more ztsql builds.

  python3 scripts/bench-import.py --ztsql ztsql --ztsql .tmp/new/ztsql dump.sql

Each process creates a fresh database under the current directory. The timer
includes startup, commit and close. Reopening and checking the rows are untimed.
"""
import argparse
from pathlib import Path
from statistics import median
import subprocess
import tempfile
import time


def trial(dump, ztsql):
    with tempfile.TemporaryDirectory(dir=".") as root:
        db = Path(root) / "db"
        if ztsql:
            command = [ztsql, "-q", "--bail", "-m", "list", "--no-header", db]
            load = [*command, "-f", dump]
        else:
            command = ["sqlite3", "-batch", "-bail", "-list", "-noheader", db]
            load = command
        with dump.open("rb") as source:
            start = time.perf_counter()
            subprocess.run(load, stdin=source, stdout=subprocess.DEVNULL, check=True)
            elapsed = time.perf_counter() - start

        def query(sql):
            return subprocess.check_output([*command, sql], text=True).splitlines()

        tables = query("SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")
        tables = [t for t in tables if not t.startswith("sqlite_")]
        if not tables:
            raise SystemExit(f"{dump} created no tables")
        counts = query("".join('SELECT count(*) FROM "' + t.replace('"', '""') + '";' for t in tables))
        return elapsed, dict(zip(tables, map(int, counts), strict=True))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dumps", type=Path, nargs="+")
    parser.add_argument("--ztsql", action="append", help="Path to ztsql, repeat to compare builds")
    parser.add_argument("--runs", type=int, default=3)
    args = parser.parse_args()
    if args.runs < 1:
        parser.error("--runs must be positive")
    for dump in args.dumps:
        times = {engine: [] for engine in [None, *(args.ztsql or ["ztsql"])]}
        expected = None
        for _ in range(args.runs):
            for engine, samples in times.items():
                elapsed, counts = trial(dump, engine)
                if expected is None:
                    expected = counts
                    print(f"{dump}  {len(counts)} tables, {sum(counts.values()):,} rows", flush=True)
                if counts != expected:
                    raise SystemExit(f"Row counts differ for {engine or 'sqlite3'}: {counts} vs {expected}")
                samples.append(elapsed)
        for engine, samples in times.items():
            print(f"  {engine or 'sqlite3'}  median {median(samples):.3f}s  " +
                  " ".join(f"{sample:.3f}s" for sample in samples), flush=True)


if __name__ == "__main__":
    main()
