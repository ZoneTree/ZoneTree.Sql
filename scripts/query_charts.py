"""Render self-contained SVGs from the query benchmark's CSV reports."""
import csv
import math
import xml.etree.ElementTree as ET

from bench_charts import Chart, GOLD, MINT, MUTED, WHITE, scale


LOOKUPS = {
    "S1": "Film title by ID",
    "N1": "Customer by text ID",
    "N2": "Line by order and product",
    "E1": "Employee name by ID",
}
ANALYTICS = {
    "N6": "Quantity by product",
    "N7": "Gross amount by order",
    "N8": "Top 10 by net revenue",
    "E4": "Average salary",
    "E5": "Current salaries over 100k",
    "E6": "Peak salary per employee",
    "E7": "Top 100 salaries",
    "E8": "Avg. salary by department",
}
CONCURRENT = {"S3": "50 film IDs", "N4": "Order details", "E1": "Employee name"}
READERS = (2, 4, 8, 16, 20)
ENGINES = ("ZoneTree", "SQLite")


def measurements(path, metric, queries, counts):
    values = {}
    try:
        with path.open(newline="", encoding="utf-8-sig") as source:
            for row in csv.DictReader(source):
                if row["mode"] != "prepared":
                    continue
                key = row["query"], int(row["readers"]), row["engine"]
                value = float(row[metric])
                if key in values or not math.isfinite(value) or value <= 0:
                    raise ValueError(f"duplicate or invalid measurement for {key}")
                values[key] = value
        return {(q, n): tuple(values[q, n, engine] for engine in ENGINES)
                for q in queries for n in counts}
    except (OSError, KeyError, TypeError, ValueError, csv.Error) as error:
        raise SystemExit(f"Cannot draw charts from {path} ({error}). Run the full query benchmark first.") from error


def latency(data, queries, title, unit, divisor, precision):
    limit = scale(max(max(data[q, 1]) for q in queries) / divisor)
    height = 166 + 54 * len(queries)
    chart = Chart(height, title, f"Median time in {unit}   ·   Prepared statements   ·   Lower is better",
                  f"ZoneTree.Sql and SQLite latency in {unit}. Speedup is SQLite time divided by ZoneTree.Sql time.")
    chart.text(36, 136, "Query", weight=600)
    chart.text(806, 136, "ZoneTree.Sql", 16, MINT, 600, "end")
    chart.text(908, 136, "SQLite", 16, GOLD, 600, "end")
    chart.text(978, 136, "Speedup", weight=600, anchor="middle")
    divisions = 5 if limit % 5 == 0 else 4
    for i in range(divisions + 1):
        x = 340 + 336 * i / divisions
        chart.line(x, 150, x, height - 23)
        chart.text(x, 136, f"{limit * i / divisions:_g}", 14, anchor="middle")
    for i, (q, name) in enumerate(queries.items()):
        z, s = (value / divisor for value in data[q, 1])
        y = 172 + 54 * i
        chart.text(36, y + 6, q, 15, MUTED, 600)
        chart.text(78, y + 6, name, 18, WHITE, 500)
        chart.rect(340, y - 13, 336 * z / limit, 10, MINT, 3)
        chart.rect(340, y + 3, 336 * s / limit, 10, GOLD, 3)
        chart.text(806, y + 6, f"{z:_.{precision}f}", 18, MINT, 600, "end")
        chart.text(908, y + 6, f"{s:_.{precision}f}", 18, GOLD, 600, "end")
        chart.rect(932, y - 17, 92, 34, "#1c364b", 9)
        chart.text(978, y + 6, f"{s / z:_.2f}×", 18, WHITE, 700, "middle")
    return chart.render()


def throughput(data):
    chart = Chart(462, "Concurrent readers", "Prepared queries per second   ·   Higher is better",
                  "Total throughput by reader count. Each panel has its own vertical scale. "
                  "Circles show ZoneTree.Sql and squares show SQLite.")
    for x, name, color in [(758, "ZoneTree.Sql", MINT), (940, "SQLite", GOLD)]:
        chart.point(x, 56, color)
        chart.text(x + 15, 62, name, 18, color, 600)
    for i, (q, label) in enumerate(CONCURRENT.items()):
        left = 36 + i * 338
        if i:
            chart.line(left - 13, 130, left - 13, 430)
        chart.text(left, 151, q, 16, MUTED, 600)
        chart.text(left + 38, 151, label, 21, WHITE, 600)
        rates = [data[q, n] for n in READERS]
        limit = scale(max(max(pair) for pair in rates))
        divisor, suffix = (1e6, "M") if limit >= 1e6 else (1e3, "k")
        xs = [left + 64 + 230 * (n - READERS[0]) / (READERS[-1] - READERS[0]) for n in READERS]
        for j in range(3):
            y = 333 - 72 * j
            chart.line(xs[0], y, xs[-1], y)
            tick = f"{limit * j / 2 / divisor:_g}{suffix}" if j else "0"
            chart.text(xs[0] - 10, y + 5, tick, 14, anchor="end")
        for x, n in zip(xs, READERS):
            chart.text(x, 357, n, 15, anchor="middle")
        chart.text(left + 179, 381, "Readers", 14, anchor="middle")
        for series, color in enumerate((MINT, GOLD)):
            points = [(x, 333 - 144 * row[series] / limit) for x, row in zip(xs, rates)]
            ET.SubElement(chart.svg, "polyline", points=" ".join(f"{x:.2f},{y:.2f}" for x, y in points),
                          fill="none", stroke=color, **{"stroke-width": "3", "stroke-linejoin": "round"})
            for x, y in points:
                chart.point(x, y, color)
            value = rates[-1][series]
            text = f"{value / 1e6:_.2f}M" if value >= 1e6 else f"{value / 1e3:_.1f}k"
            chart.text(left + 207 + 90 * series, 426, text, 19, color, 700, "end")
        chart.text(left, 426, f"At {READERS[-1]} readers", 16)
    return chart.render()


def render(warm, readers):
    return {
        "lookups": latency(warm, LOOKUPS, "Primary key lookups", "microseconds", 1, 3),
        "analytics": latency(warm, ANALYTICS, "Reporting and analytics", "milliseconds", 1000, 2),
        "readers": throughput(readers),
    }


def write_charts(results):
    warm = measurements(results / "warm.csv", "median_us", LOOKUPS | ANALYTICS, (1,))
    readers = measurements(results / "readers.csv", "queries_per_second", CONCURRENT, READERS)
    for name, svg in render(warm, readers).items():
        path = results / f"query-{name}.svg"
        path.write_text(svg, encoding="utf-8")
        print(f"Chart: {path}")
