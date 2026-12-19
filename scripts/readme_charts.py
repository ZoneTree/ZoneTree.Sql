#!/usr/bin/env python3
"""Rebuild the README graphics from the published tables, without running benchmarks."""
import math
import xml.etree.ElementTree as ET
from decimal import Decimal, ROUND_HALF_UP

from bench_charts import Chart, GRID, MINT, MUTED, WHITE
from perf_charts import DOCS, number, table


def overview(height, title, subtitle, description):
    chart = Chart(height, title, subtitle, description)
    gradient = ET.SubElement(chart.svg.find("defs"), "linearGradient", id="teal")
    for offset, color in (("0", "#1abacd"), ("1", MINT)):
        ET.SubElement(gradient, "stop", offset=offset, **{"stop-color": color})
    return chart


def microseconds(cell):
    value, unit = cell.split()
    return float(value.replace("_", "")) * {"µs": 1, "ms": 1_000, "s": 1_000_000}[unit]


def areas(perf, sample):
    """Every speed comparison with SQLite in the published reports, by area: ZoneTree.Sql's speedup in each."""
    profiles = table(perf, "| Workload | Clients | ZT native/s |", 11, 7)
    transactions = table(perf, "| Workload | Clients | ZoneTree.Sql ops/s |", 12, 5)
    analytics = table(perf, "| Query | ZoneTree.Sql | SQLite raw |", 10, 4)
    tpch = table(perf, "| Query | SF1 ZoneTree.Sql |", 22, 7)
    header = "| ID | Query | Rows | Prepared ZT | Prepared SQLite |"
    blocks = [block for block in sample.split("\n\n") if block.startswith(header)]
    if len(blocks) != 3:
        raise ValueError("Expected three warm query tables")
    queries = [microseconds(row[4]) / microseconds(row[3])
               for block, count in zip(blocks, (10, 8, 8)) for row in table(block, header, count, 7)]

    def apis(workloads):
        return [number(row[k]) for row in profiles if row[0].split()[0] in workloads for k in (4, 5, 6)]

    return [
        ("Reads", "Lookups and ranges · 3 APIs", apis({"O1", "O2", "O3"})),
        ("Writes", "Single and bulk writes · 3 APIs", apis({"O4", "O5", "O6", "O7"})),
        ("Transactions", "Transfers, orders, counters", [number(row[4]) for row in transactions]),
        ("Sample databases", "Sakila, Northwind, Employees", queries),
        ("Analytics", "10 queries on 2 million rows", [number(row[3]) for row in analytics]),
        ("TPC-H-derived", "22 queries at SF1 and SF10", [number(row[k]) for row in tpch for k in (3, 6)]),
    ]


def average(speedups):
    """The arithmetic mean: every comparison counts at its full size, the largest ones included."""
    return sum(speedups) / len(speedups)


def times(value):
    if value < 1:
        return f"{value:.2f}×"
    if value >= 1_000:
        return f"{value:_.0f}×"
    return f"{value:.0f}×" if value >= 100 else f"{value:.1f}×"


def figure(value):
    """A speedup as the overview prints it, without its sign."""
    return times(value).removesuffix("×")


def summary(perf, sample):
    """The overview's figures: comparisons won and in all, and each area's name, scope, speedups and average."""
    rows = [(name, scope, speedups, average(speedups)) for name, scope, speedups in areas(perf, sample)]
    won = sum(s > 1 for *_, speedups, _ in rows for s in speedups)
    total = sum(len(speedups) for *_, speedups, _ in rows)
    return won, total, rows


def overview_banner(perf, sample):
    won, total, rows = summary(perf, sample)
    chart = overview(428, f"Faster than SQLite in {won} of {total} comparisons",
                     "Average speedup per area is the arithmetic mean of its comparisons   ·   20-core machine",
                     f"ZoneTree.Sql was faster than SQLite in {won} of {total} speed comparisons. " +
                     " ".join(f"{name}: {times(mean)} on average, up to {times(max(speedups))}, faster in "
                              f"{sum(s > 1 for s in speedups)} of {len(speedups)}."
                              for name, _, speedups, mean in rows))
    # Six cards in two rows, each led by its average speedup.
    width, height, gap = 320, 130, 14
    for i, (name, scope, speedups, mean) in enumerate(rows):
        x = 36 + (i % 3) * (width + gap)
        top = 126 + (i // 3) * (height + gap)
        chart.rect(x, top, width, height, "#163249", 14)
        chart.text(x + 20, top + 35, name, 21, WHITE, 700)
        chart.text(x + 20, top + 58, scope, 15)
        chart.text(x + 18, top + 110, times(mean), 44, MINT, 700)
        chart.text(x + width - 20, top + 86, f"{sum(s > 1 for s in speedups)} of {len(speedups)} faster", 15,
                   MUTED, 400, "end")
        chart.text(x + width - 20, top + 110, f"up to {times(max(speedups))}", 20, WHITE, 600, "end")
    return chart.render()


QUERY_GROUPS = [
    ("Sakila", "S", ["Film title by ID", "Missing film", "50 film IDs", "Customer by name",
                     "Customer rentals", "Latest 20 rentals", "Rental count", "Customer totals"]),
    ("Northwind", "N", ["Customer by ID", "Order line by key", "Lines per order", "Order details",
                        "Orders in 2016", "Units by product", "Order totals", "Top 10 customers"]),
    ("Employees", "E", ["Employee by ID", "Salary history", "Latest salary", "Average salary",
                        "Pay over 100_000", "Peak by employee", "Top 100 salaries", "Dept. averages"]),
]
QUERY_LABELS = {prefix + str(i): label for _, prefix, labels in QUERY_GROUPS for i, label in enumerate(labels, 1)}


def queries(markdown):
    groups = QUERY_GROUPS
    header = "| ID | Query | Rows | Prepared ZT | Prepared SQLite |"
    blocks = [block for block in markdown.split("\n\n") if block.startswith(header)]
    if len(blocks) != 3:
        raise ValueError("Expected three warm query tables")
    chart = Chart(525, "24 queries on three databases",
                  "ZoneTree.Sql speedup over SQLite   ·   Prepared statements   ·   Median warm latency",
                  "Each cell divides the SQLite median by the ZoneTree.Sql median. Brighter cells show larger gains.")
    for i, (name, prefix, labels) in enumerate(groups):
        rows = table(blocks[i], header, 10 if prefix == "S" else 8, 7)
        times = {row[0]: row[3:5] for row in rows}
        x = 36 + i * 344
        if i:
            chart.line(x - 22, 127, x - 22, 496)
        chart.text(x, 151, name, 25, WHITE, 700)
        for j, label in enumerate(labels):
            key = f"{prefix}{j + 1}"
            (z, unit), (s, other) = (cell.split() for cell in times[key])
            if unit != other:
                raise ValueError(f"Different time units for {key}")
            ratio = Decimal(s) / Decimal(z)
            display = ratio.quantize(Decimal("0.1"), rounding=ROUND_HALF_UP)
            y = 189 + j * 42
            chart.text(x, y + 6, label, 19, WHITE)
            chart.rect(x + 212, y - 17, 88, 34, MINT, 8)
            intensity = 0.12 + math.log2(ratio) * 0.2
            chart.svg[-1].set("opacity", f"{min(1, max(0, intensity)):.3f}")
            chart.text(x + 256, y + 7, f"{display}×", 20,
                       "#041a24" if ratio >= 4 else WHITE, 700, "middle")
    return chart.render()


def analytics(perf):
    results = table(perf, "| Query | ZoneTree.Sql | SQLite raw |", 10, 4)
    totals = table(perf, "| Queries compared | ZoneTree.Sql | SQLite raw |", 2, 4)
    reduced = table(perf, "| Reduced query set | ZoneTree.Sql | SQLite raw |", 3, 4)
    chart = overview(554, "Analytical queries",
                     "ZoneTree.Sql speedup over SQLite   ·   Best execution time per query",
                     "The bars compare ten queries on two million fact rows. The TPC-H-derived totals sum "
                     "the best times for 22 queries and also show the speedup without SQLite’s slowest query.")
    chart.text(36, 152, "2 million fact rows", 25, WHITE, 700)
    chart.line(636, 129, 636, 520)
    maximum = max(number(row[-1]) for row in results)
    for i, (name, _, _, ratio) in enumerate(sorted(results, key=lambda row: -number(row[-1]))):
        y = 193 + i * 35
        chart.text(36, y + 6, name.split(" ", 1)[1], 19, WHITE)
        chart.rect(294, y - 6, 215, 12, GRID, 4)
        chart.rect(294, y - 6, 215 * number(ratio) / maximum, 12, "url(#teal)", 4)
        chart.text(604, y + 7, ratio, 20, MINT, 700, "end")

    chart.text(669, 152, "TPC-H-derived queries", 25, WHITE, 700)
    for i, (label, zone, sqlite, ratio) in enumerate(totals):
        scale = label.split(",")[0]
        excluded, _, _, reduced_ratio = reduced[i]
        if not excluded.startswith(f"{scale}, excluding "):
            raise ValueError(f"Expected a reduced query set for {scale}")
        y = 176 + 179 * i
        chart.rect(666, y, 358, 162, "#163249", 14)
        chart.text(686, y + 33, f"{scale}   ·   22 queries", 19, WHITE, 600)
        chart.text(684, y + 84, ratio, 45, MINT, 700)
        chart.text(686, y + 113, f"{number(zone) / 1000:_.2f} s vs {number(sqlite) / 1000:_.2f} s", 19, WHITE)
        chart.text(686, y + 141, f"{reduced_ratio} excluding {excluded.split()[-1]}", 18, MUTED)
    return chart.render()


if __name__ == "__main__":
    perf = (DOCS / "perf.md").read_text(encoding="utf-8")
    sample = (DOCS / "perf-query.md").read_text(encoding="utf-8")
    for name, svg in [("overview", overview_banner(perf, sample)), ("queries", queries(sample)),
                      ("analytics", analytics(perf))]:
        path = DOCS / "images" / f"readme-{name}.svg"
        path.write_text(svg, encoding="utf-8")
        print(path)
