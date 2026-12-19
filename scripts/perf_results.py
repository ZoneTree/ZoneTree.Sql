"""Validate one engine's saved measurements before using them in reports or as a reference."""
import csv
import io
import math
from pathlib import Path
import re
import sys


ROOT = Path(__file__).resolve().parents[1]
REFERENCE = ROOT / "benchmarks/reference"
TPCH_REPEATS = {1: 2, 10: 3}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def warn(condition, message):
    """Report a published claim the run no longer supports, and keep refreshing."""
    if not condition:
        print(f"Warning: {message}", file=sys.stderr, flush=True)


def csv_rows(path):
    with path.open(newline="") as stream:
        return list(csv.DictReader(stream))


def positive(value):
    n = float(value.replace(",", ""))
    require(0 < n < math.inf, f"Invalid measurement {value}")
    return n


def measurement(pattern, text, name):
    match = re.search(pattern, text)
    require(match, f"Missing measurement in {name}")
    return positive(match[1])


def sqlite_version(header, phase):
    match = re.match(rf"{phase} / SQLite ([\d.]+) / server GC False\n", header)
    require(match, f"Unexpected SQLite runtime in {phase}")
    return match[1]


def query_results(run, engine="ZoneTree"):
    """Match by query, mode and reader count. Do not mix focused runs with full results."""
    folder = run / "query/results"
    checks = csv_rows(folder / "check.csv")
    require(checks == csv_rows(REFERENCE / "check.csv"), "Query inputs or row counts changed")
    result = {}
    for phase in ("warm", "first", "readers", "memory"):
        def load(source, engine):
            path = source / f"{phase}.csv"
            data = {}
            for row in csv_rows(path):
                key = row["query"], row["mode"], int(row.get("readers", 1))
                require(row["engine"] == engine and key not in data, f"Unexpected {key} in {path}")
                if phase == "memory":
                    require(0 <= float(row["allocated_bytes_per_query"]) < math.inf, f"Bad allocations for {key}")
                else:
                    require(positive(row["median_us"]) <= positive(row["p95_us"]), f"Bad latency for {key}")
                    positive(row["queries_per_second"])
                data[key] = row
            return data

        current, reference = load(folder, engine), load(REFERENCE, "SQLite")
        require(current.keys() == reference.keys(), f"Incomplete or changed {phase} workloads")
        for key in current:
            require(current[key]["executions"] == reference[key]["executions"], f"Trial count changed for {key}")
        result[phase] = {key: (current[key], reference[key]) for key in reference}
    return result


class Results:
    def __init__(self, run, sqlite_only=False):
        self.logs = run / "logs"
        self.sqlite_only = sqlite_only
        self.settings = csv_rows(REFERENCE / "run.csv")[0]
        self.profiles = csv_rows(REFERENCE / "profiles.csv")
        workloads = csv_rows(REFERENCE / "workloads.csv")
        self.sqlite = {r["id"]: positive(r["sqlite"]) for r in workloads}
        self.ids = {r["workload"]: r["id"] for r in workloads}
        self.ids["L3 peak memory, load of 1,000,000 profiles, workstation GC"] = "workstation"
        self.tpch = {(int(r["scale"]), int(r["query"])): r for r in csv_rows(REFERENCE / "tpch.csv")}

    def log(self, name):
        text = (self.logs / name).read_text()
        require(not re.search(r"mismatch|check failed|exception|error:|\bNaN\b", text, re.I), f"Failed check in {name}")
        if self.sqlite_only:
            expected = {"ado": "sqlite-ado", "dapper": "sqlite-dapper", "floor": "SQLite raw",
                        "workloads": "workload +sqlite$", "lifecycle": "workload +sqlite$"}.get(name, "sqlite-raw")
            require(re.search(expected, text, re.M) and "zonetree" not in text.lower(), f"Expected only SQLite in {name}")
        else:
            require("sqlite" not in text.lower(), f"Unexpected SQLite results in {name}")
        if name not in ("floor", "keys"):
            jit = name in ("lifecycle", "single-lifecycle", "lifecycle-full", "dapper")
            expected = f"CPUs=20 DOP=20 serverGC=True dynamicCode={jit} singleFile={name.startswith('single-')}"
            require(text.startswith(expected), f"Wrong runtime or layout for {name}")
        return text

    def profile(self, name):
        text = self.log(name)
        require("rows=1,000,000 ops=100,000" in text, f"Changed profile size in {name}")
        checks = re.findall(r"^PROFILE\|(.+)\|(-?\d+)$", text, re.M)
        require(len(checks) == 12, f"Missing checksums in {name}")
        rates = {k: positive(v) for k, v in re.findall(r"^(O\d .*?)  +([\d,]+) ops/s$", text, re.M)}
        require(rates.keys() == {r["workload"] for r in self.profiles}, f"Changed profile workloads in {name}")
        return {r["id"]: rates[r["workload"]] for r in self.profiles}, checks

    def checkpoint(self):
        return measurement(r"stabilize after load \(reported\)\s+([\d,]+) ms", self.log("native"), "native")

    def workloads(self, name):
        entries = re.findall(r"^DETAIL\|(.+)\|(.+)$", self.log(name), re.M)
        values = {self.ids[label]: positive(value) for label, value in entries}
        require(len(values) == len(entries), f"Duplicate workload in {name}")
        return values

    def analytics(self, name):
        text = self.log(name)
        require("rows=2,000,000, best of 3" in text, f"Unexpected analytics configuration in {name}")
        data = re.findall(r"^ANALYTICS\|(.+)\|(.+)\|(.+)\|(\d+)$", text, re.M)
        require(len(data) == 10, f"Incomplete analytics suite in {name}")
        times = {self.ids[key]: positive(ms) for key, ms, _, _ in data}
        checks = {key: (int(count), float(total)) for key, _, total, count in data}
        return times, checks, measurement(r"loaded 2,000,000 rows in ([\d.]+) s", text, name)

    def trials(self, name, scale, ids):
        times = {q: [] for q in ids}
        repeats = TPCH_REPEATS[scale]
        text = self.log(name)
        for q, trial, ms, total, count in re.findall(r"^TRIAL,(\d+),(\d+),([^,]+),([^,]+),(\d+)$", text, re.M):
            q = int(q)
            expected = self.tpch[scale, q]
            require(int(count) == int(expected["rows"]) and
                    math.isclose(float(total), float(expected["checksum"]), rel_tol=1e-8, abs_tol=1e-6),
                    f"Unexpected rows or checksum for {name} Q{q} trial {trial}")
            require(int(trial) == len(times[q]) + 1, f"Unexpected trial for {name} Q{q}")
            times[q].append(positive(ms))
        require(all(len(t) == repeats for t in times.values()), f"Incomplete trials in {name}")
        return times

    def scale(self, scale, prefix=""):
        name = f"{prefix}sf{scale}"
        load = measurement(rf"loaded SF {scale} in ([\d,.]+) s", self.log(name), name)
        trials = self.trials(name, scale, range(1, 23))
        best = {q: min(t) for q, t in trials.items()}
        sequential = sum(best.values())
        if scale == 1 and not self.sqlite_only:
            # The report also shows the sequential total, before substituting the isolated Q13.
            best[13] = min(self.trials(prefix + "q13", 1, [13])[13])
        return load, best, sequential, trials[14]


def sqlite_files(run):
    """Build the complete replacement in memory, retaining the workload IDs and correctness checks."""
    data = Results(run, sqlite_only=True)
    queries = query_results(run, "SQLite")
    tables = {name: [row for row, _ in pairs.values()] for name, pairs in queries.items()}
    tables["check"] = csv_rows(run / "query/results/check.csv")
    versions = {sqlite_version((data.logs / f"query-{phase}").read_text(), phase) for phase in tables}
    require(len(versions) == 1, "SQLite version changed during the query run")

    checks = None
    for api in ("native", "ado", "dapper"):
        rates, current = data.profile(api)
        require(checks is None or checks == current, f"SQLite profile checksums disagree in {api}")
        checks = current
        for row in data.profiles:
            row[api] = int(rates[row["id"]])
    tables["profiles"] = data.profiles

    times, counts, load = data.analytics("analytics")
    require(all(n > 0 and math.isfinite(total) for n, total in counts.values()), "Invalid SQLite analytics result")
    values = times | data.workloads("workloads") | data.workloads("lifecycle")
    tables["run"] = [dict(sqlite_version=versions.pop(), native_checkpoint_ms=int(data.checkpoint()),
                          analytics_load_seconds=load)]
    require(values.keys() == data.sqlite.keys(), "Incomplete SQLite workloads")
    tables["workloads"] = csv_rows(REFERENCE / "workloads.csv")
    for row in tables["workloads"]:
        row["sqlite"] = values[row["id"]]

    for scale, trials in TPCH_REPEATS.items():
        _, best, _, _ = data.scale(scale)
        for q, ms in best.items():
            data.tpch[scale, q].update(ms=ms, trials=trials)
    tables["tpch"] = list(data.tpch.values())

    entries = re.findall(r"^(.+?) +[\d,]+ ops .*?([\d,.]+) ns/op$", data.log("floor"), re.M)
    tables["floor"] = csv_rows(REFERENCE / "floor.csv")
    require(len(entries) == len(tables["floor"]), "Incomplete SQLite storage measurements")
    floor = {label: positive(value) for label, value in entries}
    for row in tables["floor"]:
        row["ns"] = floor[row["workload"]]

    files = {}
    for name, rows in tables.items():
        path = REFERENCE / f"{name}.csv"
        out = io.StringIO()
        writer = csv.DictWriter(out, fieldnames=csv_rows(path)[0].keys(), lineterminator="\n")
        writer.writeheader()
        writer.writerows(rows)
        files[path] = out.getvalue()
    return files


def refresh_sqlite(run, check):
    files = sqlite_files(run)
    changed = [p for p, content in files.items() if p.read_text() != content]
    if check:
        require(not changed, "Outdated SQLite references: " + ", ".join(p.name for p in changed))
        print(f"Verified all {len(files)} SQLite reference files.")
    else:
        for path in changed:
            path.write_text(files[path])
        print(f"Updated {len(changed)} SQLite reference files. Reports and charts unchanged. Results in {run}")
