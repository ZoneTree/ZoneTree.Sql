#!/usr/bin/env python3
"""Rebuild the four SVGs in docs/perf.md from its published result tables."""
import math
from pathlib import Path

from bench_charts import Chart, GOLD, GRID, MINT, MUTED, WHITE, scale


DOCS = Path(__file__).resolve().parents[1] / "docs"


def table(markdown, header, count, width):
    """Only read the simple pipe tables used by the charts."""
    matches = [block for block in markdown.split("\n\n") if block.startswith(header)]
    if len(matches) != 1:
        raise ValueError(f"Expected one table starting with {header}")
    rows = [[cell.strip() for cell in line.strip("|").split("|")]
            for line in matches[0].splitlines()[2:]]
    if len(rows) != count or any(len(row) != width for row in rows):
        raise ValueError(f"Expected {count} rows and {width} columns under {header}")
    return rows


def number(cell):
    value = float(cell.removesuffix(" ms").removesuffix("×"))
    if not math.isfinite(value) or value <= 0:
        raise ValueError(f"Invalid measurement {cell!r}")
    return value


def label(chart, y, workload):
    code, name = workload.split(" ", 1)
    chart.text(36, y, code, 15, MUTED, 600)
    chart.text(82, y, name, 17, WHITE, 500)


def profiles(rows):
    chart = Chart(660, "Reads and writes by API", "ZoneTree.Sql throughput relative to SQLite   ·   Higher is better",
                  "Each bar uses the same scale. Values above 1× favor ZoneTree.Sql. Gold marks a SQLite lead.")
    chart.text(36, 140, "Operation", weight=600)
    chart.text(340, 140, "Clients", weight=600, anchor="middle")
    limit = scale(max(number(cell) for row in rows for cell in row[-3:]))
    for column, api in enumerate(("Native", "ADO.NET", "Dapper")):
        chart.text(485 + 216 * column, 140, api, 18, WHITE, 600, "middle")
    for i, (name, clients, _, _, *ratios) in enumerate(rows):
        y = 180 + 45 * i
        label(chart, y + 6, name)
        chart.text(340, y + 6, clients, 17, anchor="middle")
        for column, ratio in enumerate(ratios):
            x = 393 + 216 * column
            value = number(ratio)
            color = MINT if value >= 1 else GOLD
            chart.rect(x, y - 6, 112, 12, GRID, 4)
            chart.rect(x, y - 6, 112 * value / limit, 12, color, 3)
            chart.text(x + 190, y + 6, ratio, 18, color, 600, "end")
    return chart.render()


def comparison(rows, title, subtitle, metric):
    # Use the reported ratios. The times in the table have already been rounded.
    height = 172 + 48 * len(rows)
    chart = Chart(height, title, subtitle,
                  "Bars show the relative speed of ZoneTree.Sql. SQLite is the 1× baseline.")
    chart.text(36, 139, metric, weight=600)
    chart.text(779, 139, "ZoneTree.Sql", 16, MINT, 600, "end")
    chart.text(905, 139, "SQLite", 16, GOLD, 600, "end")
    chart.text(975, 139, "Speedup", weight=600, anchor="middle")
    limit = scale(max(number(row[-1]) for row in rows))
    for i in range(6):
        x = 340 + 62 * i
        chart.line(x, 153, x, height - 23)
        chart.text(x, 139, f"{limit * i / 5:_g}×", 14, anchor="middle")
    for i, (name, zone, sqlite, ratio) in enumerate(rows):
        y = 177 + 48 * i
        label(chart, y + 6, name)
        value = number(ratio)
        chart.rect(340, y - 8, 310 * value / limit, 16, MINT if value >= 1 else GOLD, 4)
        for x, cell, color in [(779, zone, MINT), (905, sqlite, GOLD)]:
            precision = 1 if cell.endswith(" ms") else 0
            chart.text(x, y + 6, f"{number(cell):_.{precision}f}", 18, color, 600, "end")
        chart.rect(929, y - 17, 92, 34, "#1c364b", 9)
        chart.text(975, y + 6, ratio, 18, WHITE, 700, "middle")
    return chart.render()


def tpch(totals, queries):
    chart = Chart(882, "TPC-H-derived queries", "Milliseconds   ·   Logarithmic scale   ·   Lower is better",
                  "Each row compares ZoneTree.Sql with SQLite. Both totals include all 22 queries.")
    if [row[0] for row in queries] != [f"Q{i}" for i in range(1, 23)]:
        raise ValueError("Expected Q1 through Q22 in order")
    for x, name, color in [(747, "ZoneTree.Sql", MINT), (934, "SQLite", GOLD)]:
        chart.point(x, 54, color)
        chart.text(x + 15, 60, name, 18, color, 600)
    for i, row in enumerate(queries):
        chart.text(30, 218 + i * 28, row[0], 15, MUTED, 600)
    chart.line(547, 121, 547, 859)
    chart.line(30, 825, 1024, 825)
    chart.text(30, 854, "Total", 16, WHITE, 600)

    # One shared axis covers milliseconds through more than a million milliseconds.
    times = [number(row[col]) for row in queries for col in (1, 2, 4, 5)]
    first = min(0, math.floor(math.log10(min(times))))
    last = max(1, math.ceil(math.log10(max(times))))
    step = 222 / (last - first)
    for panel, column in enumerate((1, 4)):
        name, zone, sqlite, ratio = totals[panel]
        left = 96 + 495 * panel
        chart.text(left, 144, name, 19, WHITE, 600)
        chart.text(left + 428, 144, f"{ratio} speedup", 19, MINT, 700, "end")
        for exponent in range(first, last + 1):
            x = left + step * (exponent - first)
            chart.line(x, 193, x, 816)
            if exponent % 2 == 0:
                tick = f"{10**(exponent - 6):_}M" if exponent >= 6 else f"{10**exponent:_}"
                chart.text(x, 181, tick, 13, anchor="middle")
        for x, engine, total, color in [(left + 309, "ZoneTree.Sql", zone, MINT),
                                        (left + 428, "SQLite", sqlite, GOLD)]:
            chart.text(x, 181, engine, 15, color, 600, "end")
            chart.text(x, 854, f"{number(total):_.1f}", 17, color, 700, "end")
        for i, row in enumerate(queries):
            y = 213 + i * 28
            z, s = row[column:column + 2]
            zx = left + step * (math.log10(number(z)) - first)
            sx = left + step * (math.log10(number(s)) - first)
            chart.rect(min(zx, sx), y - 1, abs(sx - zx), 2, MUTED, 1)
            chart.point(sx, y, GOLD)
            chart.point(zx, y, MINT)
            chart.text(left + 309, y + 5, z, 15, MINT, 500, "end")
            chart.text(left + 428, y + 5, s, 15, GOLD, 500, "end")
    return chart.render()


def render(markdown):
    oltp = table(markdown, "| Workload | Clients | ZT native/s |", 11, 7)
    transactions = table(markdown, "| Workload | Clients | ZoneTree.Sql ops/s |", 12, 5)
    concurrent = [[name, *results] for name, clients, *results in transactions if clients == "16"]
    if len(concurrent) != 7:
        raise ValueError("Expected seven transaction workloads with 16 clients")
    analytics = table(markdown, "| Query | ZoneTree.Sql | SQLite raw |", 10, 4)
    totals = table(markdown, "| Queries compared | ZoneTree.Sql | SQLite raw |", 2, 4)
    queries = table(markdown, "| Query | SF1 ZoneTree.Sql |", 22, 7)
    return {
        "oltp": profiles(oltp),
        "transactions": comparison(concurrent, "Transactions with 16 clients",
                                   "Bars show speedup over SQLite   ·   Rates in operations per second", "Workload"),
        "analytics": comparison(analytics, "Analytics on 2 million rows",
                                "Bars show speedup over SQLite   ·   Best of three times in milliseconds", "Query"),
        "tpch": tpch(totals, queries),
    }


if __name__ == "__main__":
    try:
        charts = render((DOCS / "perf.md").read_text(encoding="utf-8"))
        for name, svg in charts.items():
            path = DOCS / "images" / f"perf-{name}.svg"
            path.write_text(svg, encoding="utf-8")
            print(path)
    except (OSError, ValueError) as error:
        raise SystemExit(f"Cannot generate performance charts: {error}") from error
