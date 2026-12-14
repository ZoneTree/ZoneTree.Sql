#!/usr/bin/env python3
"""Rebuild the README graphics from the published tables, without running benchmarks."""
import math
import xml.etree.ElementTree as ET
from decimal import Decimal, ROUND_HALF_UP

from bench_charts import Chart, GOLD, GRID, MINT, MUTED, WHITE
from perf_charts import DOCS, number, table


def overview(height, title, subtitle, description):
    chart = Chart(height, title, subtitle, description)
    gradient = ET.SubElement(chart.svg.find("defs"), "linearGradient", id="teal")
    for offset, color in (("0", "#1abacd"), ("1", MINT)):
        ET.SubElement(gradient, "stop", offset=offset, **{"stop-color": color})
    return chart


def throughput(perf):
    profiles = table(perf, "| Workload | Clients | ZT native/s |", 11, 7)
    transactions = table(perf, "| Workload | Clients | ZoneTree.Sql ops/s |", 12, 5)
    rates = {(name, clients): results[:3] for name, clients, *results in profiles + transactions}
    panels = [
        ("Primary key lookups", "20 readers", rates["O1 Primary key lookup", "20"]),
        ("Individual inserts", "1 writer · 3 indexes", rates["O4 Insert with 3 indexes", "1"]),
        ("95% reads, 5% writes", "16 clients", rates["O10 95% reads, 5% writes", "16"]),
    ]
    chart = overview(342, "Throughput versus SQLite",
                     "Native API   ·   Operations per second   ·   Each pair has its own scale",
                     " ".join(f"{name}, {clients}. ZoneTree.Sql {z} versus SQLite {s}, {ratio}."
                              for name, clients, (z, s, ratio) in panels))
    for x, name, color in [(731, "ZoneTree.Sql", MINT), (927, "SQLite", GOLD)]:
        chart.point(x, 54, color)
        chart.text(x + 16, 61, name, 20, color, 600)
    for i, (name, clients, (z, s, ratio)) in enumerate(panels):
        x = 36 + i * 344
        if i:
            chart.line(x - 22, 126, x - 22, 312)
        chart.text(x, 146, name, 24, WHITE, 700)
        chart.text(x, 175, clients, 19)
        chart.text(x - 2, 235, ratio, 54, MINT, 700)
        maximum = max(number(z), number(s))
        for y, value, color, fill in [(268, z, MINT, "url(#teal)"), (302, s, GOLD, GOLD)]:
            chart.rect(x, y - 7, 152, 14, GRID, 6)
            chart.rect(x, y - 7, 152 * number(value) / maximum, 14, fill, 5)
            chart.text(x + 300, y + 7, value, 21, color, 600, "end")
    return chart.render()


def queries(markdown):
    groups = [
        ("Sakila", "S", ["Film title by ID", "Missing film", "50 film IDs", "Customer by name",
                         "Customer rentals", "Latest 20 rentals", "Rental count", "Customer totals"]),
        ("Northwind", "N", ["Customer by ID", "Order line by key", "Lines per order", "Order details",
                            "Orders in 2016", "Units by product", "Order totals", "Top 10 customers"]),
        ("Employees", "E", ["Employee by ID", "Salary history", "Latest salary", "Average salary",
                            "Pay over 100_000", "Peak by employee", "Top 100 salaries", "Dept. averages"]),
    ]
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
    for name, svg in [("throughput", throughput(perf)), ("queries", queries(sample)), ("analytics", analytics(perf))]:
        path = DOCS / "images" / f"readme-{name}.svg"
        path.write_text(svg, encoding="utf-8")
        print(path)
