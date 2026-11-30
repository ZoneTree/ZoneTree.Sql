#!/usr/bin/env python3
"""Downloads SQLite's public-domain sqllogictest corpus into tests/corpus/.

The corpus comes from a mirror of https://www.sqlite.org/sqllogictest/. It is test data
only: the files are read by tools/ZoneTree.Sql.Slt and never executed.

  python3 scripts/fetch-slt-corpus.py [all|select|index|evidence|random]
"""
import json, os, sys, urllib.request

MIRROR = "gregrahn/sqllogictest"
ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "tests", "corpus")
which = sys.argv[1] if len(sys.argv) > 1 else "select"

tree = json.load(urllib.request.urlopen(f"https://api.github.com/repos/{MIRROR}/git/trees/master?recursive=1"))
paths = [t["path"] for t in tree["tree"] if t["type"] == "blob" and t["path"].startswith("test/") and t["path"].endswith(".test")]
def wanted(p):
    if which == "all":
        return True
    if which == "select":
        return p.startswith("test/select")
    return p.startswith("test/" + which + "/")
paths = [p for p in paths if wanted(p)]
for p in paths:
    target = os.path.join(ROOT, p[len("test/"):])
    if os.path.exists(target):
        continue
    os.makedirs(os.path.dirname(target), exist_ok=True)
    data = urllib.request.urlopen(f"https://raw.githubusercontent.com/{MIRROR}/master/{p}").read()
    with open(target, "wb") as f:
        f.write(data)
    print(p, len(data))
print(len(paths), "files")
