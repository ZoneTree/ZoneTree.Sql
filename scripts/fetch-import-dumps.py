#!/usr/bin/env python3
"""Reproduce the three SQL files used in docs/perf-imports.md."""
import argparse
import bz2
from contextlib import closing
import hashlib
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import tempfile
from typing import NamedTuple
from urllib.request import urlopen


DEFAULT_DIRECTORY = Path(__file__).resolve().parents[1] / ".tmp/import-bench/dumps"


class Sample(NamedTuple):
    source: str
    download_sha256: str
    sql_sha256: str


SAMPLES = {
    "sakila": Sample(
        "bradleygrant/sakila-sqlite3/9394b42d13888c3d3d3d56cd7e9c84fadafb71c7/sakila_master.db",
        "88c91a4a1a6b61f9d3f35904c0a173c887b25e73f20c3c2fdb073818c06f4268",
        "37d9d526b818a29f1c61ae055b3e94f6a915386a109e6a4478c1741f37ff96f1",
    ),
    "northwind": Sample(
        "jpwhite3/northwind-SQLite3/4f56e7f5906dfd23b25244c5bfe8fb5da6402efd/dist/northwind.db",
        "2f4f5c68dfcd33ba27373eae48c7a4869800c68095ee0f9f0da494f83382a877",
        "97387c23b22d17e275e98bfbc308c50d314784c5c7ba0a3a6bb5dd6f7155dad9",
    ),
    "employees": Sample(
        "siara-cc/employee_db/c63c6646b239830d50d72d1a732b0184f485f694/employees.db.bz2",
        "8d39add6d30272638674c45b493fafead85b055798c4db00ef10ac4378e3e075",
        "cd2dd2894dc39268445febd675f3ce632e03677951625d910134e41bc5b580ca",
    ),
}

EMPLOYEES_HEADER = b"""-- Employees sample database, adapted for SQLite and ZoneTree.Sql.
-- Original data by Fusheng Wang and Carlo Zaniolo at Siemens Corporate Research.
-- Relational schema by Giuseppe Maxia and export by Patrick Crews.
-- https://github.com/datacharmer/test_db
-- SQLite port by siara-cc, https://github.com/siara-cc/employee_db
-- This adaptation uses INTEGER salaries and single-quoted gender literals.
-- Licensed under CC BY-SA 3.0, https://creativecommons.org/licenses/by-sa/3.0/
"""


def sha256(path):
    digest = hashlib.sha256()
    with path.open("rb") as source:
        while chunk := source.read(1024 * 1024):
            digest.update(chunk)
    return digest.hexdigest()


def download(sample, directory):
    archive = directory / Path(sample.source).name
    with urlopen("https://raw.githubusercontent.com/" + sample.source, timeout=60) as source:
        with archive.open("wb") as target:
            shutil.copyfileobj(source, target)
    if sha256(archive) != sample.download_sha256:
        raise SystemExit(f"Download checksum failed for {archive.name}.")
    if archive.suffix != ".bz2":
        return archive
    db = archive.with_suffix("")
    with bz2.open(archive, "rb") as source, db.open("wb") as target:
        shutil.copyfileobj(source, target)
    return db


def export_northwind(db, output):
    # Preserve the original Python dump's quoting, including multiline text and blobs.
    output.write(b"PRAGMA foreign_keys=OFF;\nBEGIN TRANSACTION;\n")
    with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True)) as connection:
        for statement in connection.iterdump():
            if statement.startswith('INSERT INTO "sqlite_sequence"'):
                continue
            if statement.startswith(("CREATE TABLE ", 'INSERT INTO "')):
                output.write(statement.encode() + b"\n")
    output.write(b"COMMIT;\n")


def export_sqlite(name, db, output):
    if name == "employees":
        output.write(EMPLOYEES_HEADER)
    command = ["sqlite3", "-batch", "-bail", "-init", os.devnull, "-readonly", db, ".dump"]
    with subprocess.Popen(command, stdout=subprocess.PIPE) as process:
        for line in process.stdout:
            if line.startswith(b"       case when cu.active=1 "):
                line = line.replace(b"cu.active=1", b"cu.active='1'")
            elif name == "sakila" and line.startswith(b"  description BLOB SUB_TYPE TEXT"):
                line = line.replace(b"BLOB SUB_TYPE TEXT", b"TEXT")
            elif line.startswith(b"    gender      CHAR "):
                line = b"    gender      CHAR     NOT NULL CHECK (gender = 'M' OR gender = 'F'),\n"
            elif line.startswith(b"    salary      NUMBER "):
                line = b"    salary      INTEGER         NOT NULL,\n"
            output.write(line)
        if process.wait():
            raise SystemExit(f"sqlite3 could not export {db.name}.")


def prepare(name, sample, destination):
    target = destination / f"{name}.sql"
    if target.exists():
        if sha256(target) != sample.sql_sha256:
            raise SystemExit(f"{target} differs from the benchmark dump. Choose another directory or move it first.")
        print(f"Verified {target}")
        return

    print(f"Fetching and preparing {name}...", flush=True)
    with tempfile.TemporaryDirectory(dir=destination) as work:
        db = download(sample, Path(work))
        dump = Path(work) / target.name
        with dump.open("wb") as output:
            if name == "northwind":
                export_northwind(db, output)
            else:
                export_sqlite(name, db, output)
        if sha256(dump) != sample.sql_sha256:
            raise SystemExit(f"{target.name} differs from the benchmark dump. "
                             "Use SQLite 3.53.4 for the CLI and Python sqlite3 module.")
        dump.replace(target)
    print(f"Created {target}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path, nargs="?", default=DEFAULT_DIRECTORY,
                        help="Output directory (default: .tmp/import-bench/dumps in the repository)")
    args = parser.parse_args()
    destination = args.directory.resolve()
    destination.mkdir(parents=True, exist_ok=True)
    for name, sample in SAMPLES.items():
        try:
            prepare(name, sample, destination)
        except (OSError, sqlite3.Error) as error:
            raise SystemExit(f"Could not prepare {name}: {error}") from error


if __name__ == "__main__":
    main()
