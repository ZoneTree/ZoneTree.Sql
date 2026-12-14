"""Generate import comparisons from the individual trials in imports.csv."""
import csv
import math
from statistics import median

from bench_charts import Chart, GOLD, MINT, MUTED, WHITE, scale


SAMPLES = ("sakila", "northwind", "employees")
ENGINES = ("ztsql", "sqlite3")
METRICS = {
    "seconds": ("time", "SQL import time", "Milliseconds from startup through shutdown", 1000, 0),
    "disk bytes": ("disk", "Disk space after import", "MiB allocated on disk after shutdown", 2**-20, 2),
    "peak total": ("memory", "Peak memory during import", "MiB including the Linux file cache", 2**-20, 2),
}


def measurements(path):
    rows = {}
    samples = {}
    try:
        with path.open(newline="") as source:
            for record in csv.DictReader(source):
                metric = record["metric"]
                if metric not in METRICS:
                    continue
                dump, engine = record["dump"], record["engine"]
                count, trial, value = int(record["rows"]), int(record["trial"]), float(record["value"])
                if dump not in SAMPLES or engine not in ENGINES:
                    raise ValueError(f"unknown sample or engine {dump}/{engine}")
                if count <= 0 or rows.setdefault(dump, count) != count:
                    raise ValueError(f"inconsistent row counts for {dump}")
                trials = samples.setdefault(metric, {}).setdefault((dump, engine), {})
                if trial in trials or trial < 1 or not math.isfinite(value) or value <= 0:
                    raise ValueError(f"invalid or duplicate trial for {dump}/{engine}/{metric}")
                trials[trial] = value
        if "seconds" not in samples:
            raise ValueError("missing import times")
        for metric, series in samples.items():
            count = len(next(iter(series.values())))
            expected = set(range(1, count + 1))
            if any(series.get((d, e), {}).keys() != expected for d in SAMPLES for e in ENGINES):
                raise ValueError(f"incomplete {metric} trials")
    except (OSError, KeyError, TypeError, ValueError, csv.Error) as error:
        raise SystemExit(f"Cannot draw charts from {path} ({error}). Run the full import benchmark first.") from error
    return rows, samples


def comparison(rows, series, title, unit, factor, precision):
    values = {key: median(trials.values()) * factor for key, trials in series.items()}
    limit = scale(max(values.values()))
    runs = len(next(iter(series.values())))
    statistic = f"Median of {runs} trials" if runs > 1 else "One trial"
    chart = Chart(390, title, f"{unit}   ·   {statistic}   ·   Lower is better",
                  f"{unit} for each database. The percentage is the change for ztsql relative to sqlite3.")
    chart.text(36, 140, "Database", weight=600)
    chart.text(747, 140, "ztsql", 18, MINT, 600, "end")
    chart.text(864, 140, "sqlite3", 18, GOLD, 600, "end")
    chart.text(955, 140, "ztsql vs. sqlite3", weight=600, anchor="middle")
    divisions = next((n for n in (6, 5) if limit % n == 0), 4)
    for i in range(divisions + 1):
        x = 225 + 398 * i / divisions
        chart.line(x, 155, x, 360)
        chart.text(x, 140, f"{limit * i / divisions:_g}", 15, anchor="middle")
    for i, dump in enumerate(SAMPLES):
        y = 185 + 72 * i
        chart.text(36, y - 2, dump.title(), 20, WHITE, 600)
        chart.text(36, y + 20, f"{rows[dump]:_} rows", 15, MUTED)
        z, s = (values[dump, engine] for engine in ENGINES)
        chart.rect(225, y - 16, 398 * z / limit, 13, MINT, 4)
        chart.rect(225, y + 3, 398 * s / limit, 13, GOLD, 4)
        chart.text(747, y + 7, f"{z:_.{precision}f}", 20, MINT, 600, "end")
        chart.text(864, y + 7, f"{s:_.{precision}f}", 20, GOLD, 600, "end")
        change = (z / s - 1) * 100
        label = f"{change:+_.1f}%".replace("-", "−") if abs(change) >= 0.05 else "0.0%"
        chart.rect(895, y - 19, 120, 38, "#1c364b", 9)
        chart.text(955, y + 7, label, 19, WHITE, 700, "middle")
    return chart.render()


def write_charts(directory):
    rows, samples = measurements(directory / "imports.csv")
    for metric, (name, *settings) in METRICS.items():
        path = directory / f"import-{name}.svg"
        if metric not in samples:
            # Keep charts from an earlier memory pass out of a timing-only report.
            path.unlink(missing_ok=True)
            continue
        path.write_text(comparison(rows, samples[metric], *settings), encoding="utf-8")
        print(f"Chart: {path}")
