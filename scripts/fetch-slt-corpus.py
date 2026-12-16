#!/usr/bin/env python3
"""Download SQLite's public-domain sqllogictest corpus into tests/corpus/.

  python3 scripts/fetch-slt-corpus.py [all|select|index|evidence|random]
"""
import argparse
import hashlib
from pathlib import Path
import shutil
import tempfile
from urllib.request import urlopen
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1] / "tests" / "corpus"
URL = "https://puregate.dev/corpus/sqllogictest.zip"
SHA256 = "cdd593047ce589a698c54860f70ff4c8e6f04ebd3840c4e56fe65d51abfe3dff"
PREFIX = "sqllogictest-c93ac416f05635ff5cc490009add936d9753d01d/test/"


def verify(path):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    if digest.hexdigest() != SHA256:
        raise SystemExit(f"Unexpected SHA-256 for {path}. Check the archive from {URL}.")


def fetch_archive():
    cached = ROOT / f"sqllogictest-{SHA256}.zip"
    if cached.exists():
        verify(cached)
        return cached
    print(f"Downloading {URL}", flush=True)
    with tempfile.TemporaryDirectory(dir=ROOT) as temp:
        path = Path(temp) / cached.name
        with urlopen(URL, timeout=90) as response, path.open("wb") as stream:
            shutil.copyfileobj(response, stream)
        verify(path)
        path.replace(cached)
    return cached


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("suite", nargs="?", default="select", choices=["all", "select", "index", "evidence", "random"])
    suite = parser.parse_args().suite
    ROOT.mkdir(parents=True, exist_ok=True)
    prefix = PREFIX + {"all": "", "select": "select"}.get(suite, suite + "/")
    with ZipFile(fetch_archive()) as archive:
        files = [p for p in archive.namelist() if p.startswith(prefix) and p.endswith(".test")]
        if not files:
            raise SystemExit(f"No {suite} tests found in {URL}")
        for name in files:
            target = ROOT / name[len(PREFIX):]
            if target.exists():
                continue
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(archive.read(name))
    print(len(files), "files")


if __name__ == "__main__":
    main()
