#!/usr/bin/env python3
"""Compare queries on compacted Sakila, Northwind and Employees databases.

  python3 scripts/bench-query.py
  python3 scripts/bench-query.py --phase warm --only S1,S3w,S7
  python3 scripts/bench-query.py --phase check
  python3 scripts/bench-query.py --phase charts
"""
import argparse
import hashlib
import os
from pathlib import Path
import subprocess
import sys
import tempfile

from query_charts import write_charts


REPO = Path(__file__).resolve().parents[1]
SAMPLES = {"S": "sakila", "N": "northwind", "E": "employees"}
CHECK = "PRAGMA wal_checkpoint(TRUNCATE);"


def publish(project, work, destination):
    subprocess.run([
        "dotnet", "publish", REPO / project, "-c", "Release", "-r", "linux-x64",
        "--disable-build-servers", "-p:UseSharedCompilation=false", "-m:1",
        "--artifacts-path", work / "artifacts", "-o", work / destination,
    ], cwd=work, check=True)


def prepare(work, dump):
    # A complete directory is published only after both CLIs have closed cleanly.
    digest = hashlib.sha256()
    with dump.open("rb") as source:
        while chunk := source.read(1024 * 1024):
            digest.update(chunk)
    target = work / "databases" / dump.stem
    marker = target / "compacted.sha256"
    if target.exists() and (not marker.is_file() or marker.read_text() != digest.hexdigest()):
        raise SystemExit(f"{target} does not match {dump}. Choose a fresh --work directory.")
    ztsql = [work / "cli/ztsql", "-q", "--bail", "--sync", "normal", "-m", "list", "--no-header"]
    sqlite = ["sqlite3", "-batch", "-bail", "-list", "-noheader"]

    def verify(directory):
        # A fresh process must find no memory records or outstanding frames.
        if not (directory / "zt").is_dir() or not (directory / "sqlite.db").is_file():
            raise SystemExit(f"Incomplete databases in {directory}. Choose a fresh --work directory.")
        for command in ([*ztsql, directory / "zt", "-c", CHECK],
                        [*sqlite, "-init", os.devnull, directory / "sqlite.db", CHECK]):
            result = subprocess.check_output(command, text=True).strip()
            if result != "0|0|0":
                raise SystemExit(f"{dump.stem}: expected an empty WAL from {command[0]}, got {result!r}")

    if not target.exists():
        print(f"Importing and compacting {dump.stem}...", flush=True)
        target.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=target.parent) as temp:
            stage = Path(temp) / "db"
            stage.mkdir()
            subprocess.run([*ztsql, stage / "zt", "-f", dump, "-c", "VACUUM;"], check=True)
            # sqlite3 3.53.4 can exit after -cmd with -bail before reading stdin.
            init = Path(temp) / "setup.sql"
            init.write_text("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;\n")
            with dump.open("rb") as source:
                subprocess.run([*sqlite, "-init", init, stage / "sqlite.db"], stdin=source, check=True)
            subprocess.run([*sqlite, "-init", os.devnull, stage / "sqlite.db", "VACUUM; " + CHECK], check=True)
            verify(stage)
            (stage / marker.name).write_text(digest.hexdigest())
            stage.rename(target)
    else:
        verify(target)
    print(f"{dump.stem}: both checkpoints clean", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--phase", choices=["all", "check", "warm", "first", "readers", "charts"], default="all",
                        help="Check results before timing. Use warm to include allocations or charts to redraw SVGs from CSVs.")
    parser.add_argument("--only", help="Comma-separated query IDs, for example S1,S3w,N4,E1")
    parser.add_argument("--work", type=Path, default=REPO / ".tmp/query-bench", help="Build, database and report directory")
    parser.add_argument("--dumps", type=Path, default=REPO / ".tmp/import-bench/dumps", help="Verified sample dump cache")
    args = parser.parse_args()
    work = args.work.resolve()
    if args.phase == "charts":
        if args.only:
            parser.error("--phase charts uses complete reports and cannot be combined with --only")
        write_charts(work / "results")
        return
    dumps = args.dumps.resolve()
    temp = work / "temp"
    temp.mkdir(parents=True, exist_ok=True)
    os.environ["TMPDIR"] = str(temp)
    publish("benchmarks/ZoneTree.Sql.Query", work, "runner")
    runner = work / "runner/ZoneTree.Sql.Query"
    selected = args.only or ""
    ids = subprocess.check_output([runner, "list", selected, args.phase], cwd=work, text=True).split()
    if not ids:
        parser.error("No queries selected")
    subprocess.run([sys.executable, REPO / "scripts/fetch-import-dumps.py", dumps], cwd=work, check=True)
    publish("tools/ZoneTree.Sql.Cli", work, "cli")
    for prefix, name in SAMPLES.items():
        if any(query.startswith(prefix) for query in ids):
            prepare(work, dumps / f"{name}.sql")

    phases = ["check"]
    if args.phase in ("all", "warm"):
        phases.extend(["warm", "memory"])
    if any(query in ("S3", "N4", "E1") for query in ids):
        if args.phase in ("all", "first"):
            phases.append("first")
        if args.phase in ("all", "readers"):
            phases.append("readers")
    for phase in phases:
        subprocess.run([runner, phase, ",".join(ids)], cwd=work, check=True)
    if not selected and args.phase == "all":
        write_charts(work / "results")
    print(f"Reports: {work / 'results'}")


if __name__ == "__main__":
    try:
        main()
    except (OSError, subprocess.CalledProcessError) as error:
        raise SystemExit(f"Query benchmark failed: {error}") from error
