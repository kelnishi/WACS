#!/usr/bin/env python3
"""Prints Markdown tables of medians from the results.tsv that run.sh writes.

usage: medians.py RESULTS_TSV

The first table compares time per case; `spread` is the larger of the two
builds' (max - min) / median, which is the run-to-run noise a difference has
to exceed. The second compares what the collector saw, which is the same on
every runtime and mode to within a megabyte, so it is shown for CoreCLR on the
polymorphic interpreter.
"""
import statistics
import sys
from collections import defaultdict

rows = defaultdict(list)
results = defaultdict(set)
for line in open(sys.argv[1]):
    rt, variant, mode, case, result, ms, alloc, gen0, gen2, heap, rss = line.rstrip("\n").split("\t")
    rows[(rt, mode, case, variant)].append(tuple(float(x) for x in (ms, alloc, gen0, gen2, heap, rss)))
    results[case].add(result)

cases = []
for rt, mode, case, variant in rows:
    if case not in cases:
        cases.append(case)

for case, seen in results.items():
    if len(seen) != 1:
        print(f"MISMATCH in {case}: {sorted(seen)}")


def med(key, column):
    return statistics.median(r[column] for r in rows[key])


def spread(key):
    times = [r[0] for r in rows[key]]
    return (max(times) - min(times)) / statistics.median(times)


print("| Case | Runtime | Mode | base ms | packed ms | Change | Spread |")
print("|---|---|---|---:|---:|---:|---:|")
for case in cases:
    for rt in ("jit", "aot"):
        for mode in ("poly", "switch"):
            b, p = (rt, mode, case, "base"), (rt, mode, case, "packed")
            if b not in rows:
                continue
            tb, tp = med(b, 0), med(p, 0)
            print(f"| `{case}` | {rt} | {mode} | {tb:,.0f} | {tp:,.0f} | {100 * (tp - tb) / tb:+.1f}% "
                  f"| {100 * max(spread(b), spread(p)):.1f}% |")

print()
print("| Case | Allocated MiB | Gen0 | Gen2 | Peak heap MiB | Peak working set MiB |")
print("|---|---:|---:|---:|---:|---:|")
for case in cases:
    b, p = ("jit", "poly", case, "base"), ("jit", "poly", case, "packed")
    if b not in rows:
        continue
    cells = []
    for column, fmt in ((1, "{:,.1f}"), (2, "{:.0f}"), (3, "{:.0f}"), (4, "{:,.1f}"), (5, "{:,.0f}")):
        cells.append(f"{fmt.format(med(b, column))} → {fmt.format(med(p, column))}")
    print(f"| `{case}` | " + " | ".join(cells) + " |")
