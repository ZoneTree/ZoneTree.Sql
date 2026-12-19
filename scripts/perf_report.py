"""Update the published tables, highlights and SVGs together from a complete run."""
from datetime import date
from decimal import Decimal, ROUND_HALF_UP
import math
import re
import sys

import perf_charts
import query_charts
import readme_charts
from perf_results import ROOT, REFERENCE, Results, csv_rows, positive, query_results, require, warn


def number(value, digits=0):
    return f"{value:_.{digits}f}"


def ratio(value, digits=2):
    return number(value, digits) + "×"


def label(name):
    """A chart label inside a sentence."""
    return name[0].lower() + name[1:]


def unit(value, suffix="ms"):
    return number(value, 0 if suffix == "ops/s" else 1) + " " + suffix


class Document:
    """Edit the existing Markdown in memory. Refuse to guess when the report structure changes."""
    def __init__(self, path):
        self.text = (ROOT / path).read_text()

    def update(self, template, *values):
        pattern = r"\d(?:[\d_.-]*\d)?".join(map(re.escape, template.split("{}")))
        self.text, count = re.subn(pattern, lambda _: template.format(*values), self.text)
        require(count == 1, f"Expected one match for {template!r}, found {count}")

    def range(self, image, low, high):
        """Name the smallest and largest speedups, each a (ratio, label) pair, in the alt text of an image."""
        pattern = r"from [\d_.]+× for .+? to [\d_.]+× for .+?(?=\.\]\([^)]*" + re.escape(image) + r"\))"
        text = "from {} for {} to {} for {}".format(*low, *high)
        self.text, count = re.subn(pattern, lambda _: text, self.text)
        require(count == 1, f"Expected one speedup range for {image}, found {count}")

    def table(self, header, rows, first=""):
        blocks = [b for b in self.text.split("\n\n") if b.startswith("| " + header)
                  and b.splitlines()[2].startswith("| " + first)]
        require(len(blocks) == 1, f"Expected one table for {header} {first}")
        lines = blocks[0].splitlines()
        for i, (line, values) in enumerate(zip(lines[2:], rows, strict=True), 2):
            cells = line[2:-2].split(" | ")
            require(0 < len(values) < len(cells), f"Invalid row for {header}")
            cells[-len(values):] = values
            lines[i] = "| " + " | ".join(cells) + " |"
        self.text = self.text.replace(blocks[0], "\n".join(lines))


def query_report(run, doc, readme):
    data = query_results(run)
    readers = query_charts.READERS
    concurrent = query_charts.CONCURRENT

    def pair(phase, query, field="median_us", mode="prepared", n=1):
        return tuple(float(row[field]) for row in data[phase][query, mode, n])

    def latency(us, extra=0):
        if us >= 1000:
            return number(us / 1000, 2 + extra) + " ms"
        return number(us, (3 if us < 10 else 2) + extra) + " µs"

    def tenth(z, s):
        return (Decimal(str(s)) / Decimal(str(z))).quantize(Decimal("0.1"), rounding=ROUND_HALF_UP)

    def prepared(q):
        z, s = warm[q, 1]
        # Keep the README chart's ratio from the printed medians consistent with the raw samples.
        for extra in range(6):
            a, b = latency(z, extra), latency(s, extra)
            if a.split()[1] != b.split()[1]:
                a = number(z / 1000, 3 + extra) + " ms"
            if q.endswith("w") or tenth(a.split()[0], b.split()[0]) == tenth(z, s):
                return a, b
        raise ValueError(f"Cannot round prepared medians for {q}")

    queries = [r["query"] for r in csv_rows(REFERENCE / "check.csv")]
    warm = {(q, 1): pair("warm", q) for q in queries}
    rates = {(q, n): pair("readers", q, "queries_per_second", n=n) for q in concurrent for n in readers}
    speed = {q: s / z for (q, _), (z, s) in warm.items()}
    fastest = max(speed, key=speed.get)
    warn(fastest == "N6", f"{fastest}, not N6, has the largest query speedup. Review docs/perf-query.md.")
    for mode in ("prepared", "adhoc"):
        for q in queries:
            z, s = pair("warm", q, mode=mode)
            warn(z < s, f"SQLite led warm query {q} ({mode}). Review the claims of lower latency on all 24 queries.")
    warn(all(z > s for z, s in rates.values()), "SQLite led a concurrent reader run. Review the concurrent reader summary.")
    warn(all(pair("first", q, mode="adhoc")[0] > pair("first", q, mode="adhoc")[1] for q in concurrent),
         "ZoneTree.Sql led a first query after reopening. Review the first query summary.")

    doc.table("Readers |", ([number(value) for q in concurrent for value in rates[q, n]] for n in readers))
    doc.table("Query | ZoneTree.Sql median", (
        [latency(v) for field in ("median_us", "p95_us") for v in pair("first", q, field, "adhoc")]
        for q in concurrent))
    for prefix in "SNE":
        doc.table("ID | Query |", ((*prepared(q), *map(latency, pair("warm", q, mode="adhoc")))
                                   for q in queries if q.startswith(prefix)), first=prefix + "1 ")
    doc.table("ID | Prepared ZT", (
        [number(v, 1).removesuffix(".0") for mode in ("prepared", "adhoc")
         for v in pair("memory", q, "allocated_bytes_per_query", mode)] for q in queries))

    def ms(q, engine=0):
        return number(warm[q, 1][engine] / 1000, 2)

    doc.update("by product. With a prepared statement, ZoneTree.Sql took **{} ms**", ms("N6"))
    doc.update("SQLite took **{} ms**, a", ms("N6", 1))
    doc.update("a **{}× speedup**", number(speed["N6"], 1))
    doc.update("orders in {} ms**", ms("N7"))
    doc.update("SQLite took {} ms. On Employees", ms("N7", 1))
    doc.update("300_024 people took **{} ms**", ms("E6"))
    doc.update("ZoneTree.Sql and {} ms in SQLite", ms("E6", 1))
    doc.update("prepared statement, ZoneTree.Sql took {} ms and SQLite", ms("E5"))
    doc.update("and SQLite took {} ms.", ms("E5", 1))
    analytics = sorted(query_charts.ANALYTICS, key=speed.get)
    doc.range("images/query-analytics.svg", *((ratio(speed[q]), label(query_charts.ANALYTICS[q]))
                                              for q in (analytics[0], analytics[-1])))
    lookups = [warm[q, 1][0] for q in query_charts.LOOKUPS]
    doc.update("{}–{} nanoseconds", number(min(lookups) * 1000), number(max(lookups) * 1000))
    doc.update("ZoneTree.Sql took {} to {} microseconds", number(min(lookups), 3), number(max(lookups), 3))
    lite = [warm[q, 1][1] for q in query_charts.LOOKUPS]
    doc.update("SQLite took {} to {} microseconds", number(min(lite), 3), number(max(lite), 3))
    doc.update("**{} µs** in SQLite and", number(pair("first", "E1", mode="adhoc")[1], 3))
    doc.update("in SQLite and **{} ms** in ZoneTree.Sql", number(pair("first", "E1", mode="adhoc")[0] / 1000, 2))
    z, s = rates["E1", 20]
    doc.update("{} million employee lookups", number(z / 1e6, 1))
    doc.update("**{}×** SQLite's throughput", number(z / s, 1))
    doc.update("{} million range queries", number(rates["S3", 20][0] / 1e6, 2))
    doc.update("{} million\nfour-table joins", number(rates["N4", 20][0] / 1e6, 2))
    readme.range("readme-queries.svg", *((ratio(speed[q], 1), label(readme_charts.QUERY_LABELS[q]))
                                         for q in (min(speed, key=speed.get), fastest)))
    readme.update("by product took **{} ms** in ZoneTree.Sql and **{} ms**", ms("N6"), ms("N6", 1))
    readme.update("served **{} lookups per second**", number(z))
    readme.update("{}× SQLite’s throughput", number(z / s, 1))
    return query_charts.render(warm, rates)


def profiles(results, doc, readme):
    rates = {}
    checks = None
    for name in ("native", "ado", "dapper", "single-native", "single-ado"):
        rates[name], current = results.profile(name)
        require(checks is None or checks == current, f"Profile checksums disagree in {name}")
        checks = current
    native = rates["native"]
    sqlite = {row["id"]: row for row in results.profiles}
    keys = "primary unique range primary16 range16 primary20 range20 insert update delete bulk".split()
    speed = {k: [rates[api][k] / positive(sqlite[k][api]) for api in ("native", "ado", "dapper")] for k in keys}
    doc.table("Workload | Clients | ZT native/s", (
        [number(native[k]), number(positive(sqlite[k]["native"])), *map(ratio, speed[k])] for k in keys))
    wins = sum(r > 1 for row in speed.values() for r in row)
    warn(min(speed["bulk"][1:]) > 1 and min(speed["insert"]) > 1,
         "SQLite led a bulk load through ADO.NET or Dapper, or an insert. Review the profile load summary.")
    # O7 is close enough to change leader from one run to the next.
    sqlite_won = speed["bulk"][0] < 1
    for with_lead, without_lead in [
        ("SQLite opened databases faster, used less peak resident memory during\n"
         "the profile load and led on the native bulk insert.",
         "SQLite opened databases faster and used less peak resident memory during\nthe profile load."),
        ("faster. SQLite led on the native bulk insert.](images/perf-oltp.svg)", "faster.](images/perf-oltp.svg)"),
    ]:
        before, after = (without_lead, with_lead) if sqlite_won else (with_lead, without_lead)
        doc.text = doc.text.replace(before, after)
    doc.update("{} of 33", wins)
    doc.update("{} million\nprimary key lookups", number(native["primary20"] / 1e6, 2))
    doc.update("committed **{} individual", number(native["insert"]))
    doc.update("**{} range queries per second**", number(native["range20"]))
    doc.update("Individual inserts were {}× to {}×", number(min(speed["insert"]), 2), number(max(speed["insert"]), 2))
    doc.update("native API and ZoneTree.Sql loaded {}.", number(native["bulk"]))
    doc.update("SQLite committed {}.", number(positive(sqlite["insert"]["native"])))
    doc.update("compared with {} for SQLite", number(positive(sqlite["range20"]["native"])))
    doc.update("SQLite loaded {} rows/s", number(positive(sqlite["bulk"]["native"])))
    doc.update("following checkpoint took {} ms", number(results.checkpoint()))
    doc.update("and {} ms for SQLite in the native run", number(positive(results.settings["native_checkpoint_ms"])))
    readme.update("**{} primary key lookups per second**", number(native["primary20"]))
    readme.update("writer committed **{} inserts", number(native["insert"]))
    return rates


def transactions(results, doc, readme, data):
    keys = "transfer transfer16 order order16 durable durable16 mix95 mix50 hot hot16 optimistic optimistic16".split()
    speed = {k: data[k] / results.sqlite[k] for k in keys}
    warn(all(speed[k] > 1 for k in keys if k.endswith("16") or k.startswith("mix")),
         "SQLite led a concurrent or mixed transaction workload. Review the concurrent transaction summary.")
    doc.table("Workload | Clients | ZoneTree.Sql", (
        [number(data[k]), number(results.sqlite[k]), ratio(speed[k])] for k in keys))
    doc.update("handled **{} operations per second**, {}×", number(data["mix95"]), number(speed["mix95"], 2))
    doc.update("handled **{} operations per\nsecond**, a {}×", number(data["mix50"]), number(speed["mix50"], 2))
    doc.update("including {}× the bank transfer rate and {}×", number(speed["transfer16"], 2),
               number(speed["durable16"], 2))
    doc.update("writer committed {} inserts/s", number(data["durable"]))
    doc.update("reached **{} inserts/s**", number(data["durable16"]))
    doc.update("ZoneTree.Sql and {} in SQLite", number(results.sqlite["durable"]))
    doc.update("SQLite\nreached {}.", number(results.sqlite["durable16"]))
    readme.update("it committed **{} inserts", number(data["durable16"]))
    readme.update("compared with SQLite’s **{}**", number(results.sqlite["durable16"]))
    readme.update("completed **{} transfers", number(data["transfer16"]))


def analytics(results, doc, readme):
    data, checks, load = results.analytics("analytics")
    single, other, _ = results.analytics("single-analytics")
    for key, (count, checksum) in checks.items():
        rows, total = other[key]
        require(count == rows and math.isclose(checksum, total, rel_tol=1e-8), f"Analytics mismatch for {key}")
    keys = "aggregate groups many top sort join distinct window prefix infix".split()
    speed = {k: results.sqlite[k] / data[k] for k in keys}
    warn(min(speed.values()) > 1 and max(speed, key=speed.get) == "groups" and min(speed, key=speed.get) == "window",
         "The analytics speedups no longer run from window functions to groups above 1×. Review the analytics summary.")
    doc.table("Query | ZoneTree.Sql | SQLite raw", (
        [unit(data[k]), unit(results.sqlite[k]), ratio(speed[k])] for k in keys))
    doc.update("ten groups** took **{} ms**", number(data["groups"], 1))
    doc.update("**{}× speedup**. A query", number(speed["groups"], 2))
    doc.update("amounts by region took **{} ms**", number(data["join"], 1))
    doc.update("from {}× for window functions to {}×", number(speed["window"], 2), number(speed["groups"], 2))
    doc.update("**{} seconds** for ZoneTree.Sql", number(load, 1))
    seconds = number(positive(results.settings["analytics_load_seconds"]), 1)
    duration = seconds + (" second" if seconds == "1.0" else " seconds")
    doc.text = re.sub(r"\*\*[\d.]+ seconds?\*\* for SQLite", f"**{duration}** for SQLite", doc.text)
    doc.update("in ZoneTree.Sql and **{} ms** in SQLite.", number(results.sqlite["join"], 1))
    doc.update("and **{} ms** in SQLite, an", number(results.sqlite["groups"], 1))
    readme.update("ten buckets took **{} ms** in ZoneTree.Sql and **{} ms**",
                  number(data["groups"], 1), number(results.sqlite["groups"], 1))
    return data, single



def tpch(results, doc, readme):
    load1, sf1, sequential, _ = results.scale(1)
    load10, sf10, _, q14 = results.scale(10)
    load_file, sf_file, sequential_file, _ = results.scale(1, "single-")
    queries = range(1, 23)
    sqlite = {scale: {q: positive(results.tpch[scale, q]["ms"]) for q in queries} for scale in (1, 10)}
    runs = {1: sf1, 10: sf10}
    for f in runs:
        for q in queries:
            if runs[f][q] >= sqlite[f][q]:
                print(f"Warning: regression on SF{f} Q{q} ({number(runs[f][q], 1)} ms, SQLite {number(sqlite[f][q], 1)} ms).",
                      file=sys.stderr, flush=True)
    warn(max(queries, key=sqlite[1].get) == 7 and max(queries, key=sqlite[10].get) == 8,
         "SQLite's slowest TPC-H queries are no longer Q7 at SF1 and Q8 at SF10. Review the reduced query sets.")

    def total(scale, exclude=()):
        z = sum(runs[scale][q] for q in queries if q not in exclude)
        s = sum(sqlite[scale][q] for q in queries if q not in exclude)
        return [unit(z), unit(s), ratio(s / z, 1)]

    totals = [total(1), total(10)]
    reduced = [total(1, (7,)), total(10, (8,)), total(10, (7, 8))]
    doc.table("Queries compared |", totals)
    doc.table("Scale | Load", [[unit(load1, "s"), "2", totals[0][0]], [unit(load10, "s"), "3", totals[1][0]]])
    doc.table("Reduced query set |", reduced)
    doc.table("Query | SF1 ZoneTree.Sql", (
        [cell for f in runs for cell in (number(runs[f][q], 1), number(sqlite[f][q], 1),
                                        ratio(sqlite[f][q] / runs[f][q]))] for q in queries))
    doc.update("**{}× speedup at SF1**", totals[0][2][:-1])
    doc.update("**{}× at SF10**", totals[1][2][:-1])
    doc.update("Q7 accounts for {}% of SQLite's time at SF1 and Q8 for {}% at SF10",
               number(100 * sqlite[1][7] / sum(sqlite[1].values())), number(100 * sqlite[10][8] / sum(sqlite[10].values())))
    count = {"1": "one SQLite execution", "3": "three SQLite executions"}[results.tpch[10, 7]["trials"]]
    doc.text = re.sub(r"we timed (one|three) SQLite executions? after", f"we timed {count} after", doc.text)
    doc.update("**{}×**\nspeedup at SF1 and **{}×**", reduced[0][2][:-1], reduced[1][2][:-1])
    doc.update("Q14 ranged from {} ms to {} ms", number(min(q14), 1), number(max(q14), 1))
    doc.update("include Q13 at {} ms in a directory and {} ms", number(sf1[13], 1), number(sf_file[13], 1))
    doc.update("were {} ms in a directory and {} ms", number(sequential, 1), number(sequential_file, 1))
    readme.update("speedups of {}× at SF1 and {}× at SF10", totals[0][2][:-1], totals[1][2][:-1])
    readme.update("22 queries add up to **{} ms**", number(sum(sf1.values()), 1))
    readme.update("for ZoneTree.Sql and **{} ms**\nfor SQLite", number(sum(sqlite[1].values()), 1))
    readme.update("speedups of **{}×** and\n**{}×**", reduced[0][2][:-1], reduced[1][2][:-1])
    return (sum(sf1.values()), sum(sf_file.values())), (load1, load_file)


def lifecycle(results, doc, data):
    def row(k):
        suffix = "MiB" if k in ("rss", "workstation", "files", "settled") else "ms"
        return [unit(data[k], suffix), unit(results.sqlite[k], suffix) if k != "workstation" else "—"]

    doc.table("Profile load |", map(row, ("rss", "files", "settled")))
    doc.table("Workload | ZoneTree.Sql | SQLite", map(row, (
        "empty", "open", "recovery", "jit", "aot", "rss", "workstation", "files", "settled")), first="L1")
    doc.table("Workload | ZoneTree.Sql | SQLite", map(row, ("index", "erase", "drop")), first="L4")
    doc.update("million accounts. ZoneTree.Sql took **{} ms**", number(data["open"], 1))
    doc.update("SQLite opened the database and returned the first row in **{} ms**", number(results.sqlite["open"], 1))
    full = results.workloads("lifecycle-full")
    doc.update("took {} ms to open and read the first row, {} ms", number(full["open"], 1), number(full["jit"], 1))
    doc.update("and {} ms in a new Native AOT process", number(full["aot"], 1))


def layouts(doc, rates, regular, single, sf1):
    rows = []

    def add(a, b, suffix):
        rows.append([unit(a, suffix), unit(b, suffix), ratio(b / a if suffix == "ops/s" else a / b)])

    for k in "bulk primary unique range primary16 range16 primary20 range20 insert update delete".split():
        add(rates["native"][k], rates["single-native"][k], "ops/s")
    add(rates["ado"]["primary16"], rates["single-ado"]["primary16"], "ops/s")
    # The layout ratios compare the displayed measurements from each driver.
    for suffix, keys in [
        ("ops/s", "transfer16 order16 durable durable16 mix95 mix50"),
        ("ms", "open recovery"), ("MiB", "rss settled"), ("ms", "index erase aggregate many join distinct window")
    ]:
        for k in keys.split():
            digits = 0 if suffix == "ops/s" else 1
            add(round(regular[k], digits), round(single[k], digits), suffix)
    add(*sf1[0], "ms")
    add(*sf1[1], "s")
    doc.table("Workload | Directory", rows)


def storage(results, doc):
    ops = re.findall(r"([\d,]+) ns\s+([\d,]+) B$", results.log("breakdown"), re.M)
    require(len(ops) == 8, "Missing breakdown operations")
    doc.table("Operation | Time", ([ops[i][0].replace(",", "_") + " ns", ops[i][1].replace(",", "_") + " B"]
                                  for i in (0, 1, 2, 4, 5)))
    bulk = [tuple(map(positive, row)) for row in re.findall(
        r"bulk load\s+([\d,]+) rows/s: statements\s+([\d,]+) ns/row, commit\s+([\d,]+) ns/row; create index ([\d,]+) ms",
        results.log("bulk"))]
    require(len(bulk) == 3, "Missing bulk load trials")
    trial = sorted(bulk)[1]
    doc.update("**{} rows/s**, with {} ns per row in statements and {} ns", *map(number, trial[:3]))
    doc.update("index builds took {}–{} ms", number(min(r[3] for r in bulk)), number(max(r[3] for r in bulk)))

    def times(name, expected):
        values = list(map(positive, re.findall(r"([\d,.]+) ns/op$", results.log(name), re.M)))
        require(len(values) == expected, f"Missing {name} operations")
        return values

    floor = times("floor", 16)
    sqlite = [positive(row["ns"]) for row in csv_rows(REFERENCE / "floor.csv")]
    z = [unit(v, "ns") for v in floor]
    s = [unit(v, "ns") for v in sqlite]
    doc.table("Operation | ZoneTree MVCC", [
        [z[0], s[0], s[9]], [z[2], s[1], "—"], [z[4], s[2], "—"], [z[5], s[3], s[7]],
        [z[6], s[4], "—"], ["—", "—", s[8]],
        [z[13] + " disk / " + z[8] + " memory", s[5] + " (step + column)", "—"], ["—", s[6], "—"]])
    keys = times("keys", 12)
    doc.update("reads at {} ns with", number(keys[6], 1))
    doc.update("keys and {} ns with inline keys", number(keys[9], 1))
    doc.update("tree the times were {} and {} ns", number(keys[0], 1), number(keys[5], 1))
    doc.update("MVCC time to {} ns", number(keys[8], 1))
    doc.update("throughput was {}× that", number(sqlite[0] / floor[0], 1))
    doc.update("no index and {}× with four", number(sqlite[1] / floor[2], 1))
    doc.update("aggregate in {} ns per row", number(sqlite[6], 1))


def report_files(run):
    results = Results(run)
    doc = Document("docs/perf.md")
    queries = Document("docs/perf-query.md")
    readme = Document("README.md")
    query_svgs = query_report(run, queries, readme)
    queries.update("SQLite {} uses a 1 GiB page cache", results.settings["sqlite_version"])
    stamp = run / "date"
    day = date.fromisoformat(stamp.read_text().strip()) if stamp.exists() else date.fromtimestamp(
        (results.logs / "sf1").stat().st_mtime)
    doc.update("The reference run on {} used", day)
    rates = profiles(results, doc, readme)
    regular = results.workloads("workloads") | results.workloads("lifecycle")
    single = results.workloads("single-workloads") | results.workloads("single-lifecycle")
    transactions(results, doc, readme, regular)
    data, other = analytics(results, doc, readme)
    sf1 = tpch(results, doc, readme)
    lifecycle(results, doc, regular)
    layouts(doc, rates, regular | data, single | other, sf1)
    storage(results, doc)

    # The README's overview: every speed comparison in the reports, by area.
    won, total, areas = readme_charts.summary(doc.text, queries.text)
    readme.update("faster than SQLite in **{} of {}** speed comparisons", won, total)
    readme.update("![ZoneTree.Sql was faster than SQLite in {} of {} comparisons. Average speedups, with the largest in "
                  "parentheses: {}× ({}×) for reads, {}× ({}×) for writes, {}× ({}×) for transactions, {}× ({}×) on "
                  "sample databases, {}× ({}×) for analytics and {}× ({}×) for TPC-H-derived queries.]", won, total,
                  *(value for *_, speedups, mean in areas
                    for value in (readme_charts.figure(mean), readme_charts.figure(max(speedups)))))

    files = {"docs/perf.md": doc.text, "docs/perf-query.md": queries.text, "README.md": readme.text}
    for prefix, charts in [
        ("perf", perf_charts.render(doc.text)),
        ("query", query_svgs),
        ("readme", {"overview": readme_charts.overview_banner(doc.text, queries.text),
                    "analytics": readme_charts.analytics(doc.text), "queries": readme_charts.queries(queries.text)}),
    ]:
        for name, svg in charts.items():
            files[f"docs/images/{prefix}-{name}.svg"] = svg
    return files


def render(run, check):
    files = report_files(run)
    changed = [name for name, content in files.items() if not (ROOT / name).exists() or (ROOT / name).read_text() != content]
    if check:
        require(not changed, "Outdated files: " + ", ".join(changed))
        print(f"Verified all {len(files)} report and chart files.")
    else:
        for name in changed:
            (ROOT / name).write_text(files[name])
        print(f"Refreshed {len(files)} files ({len(changed)} changed). Results in {run}")
