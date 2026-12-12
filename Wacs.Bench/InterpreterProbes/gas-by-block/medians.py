#!/usr/bin/env python3
"""Reads results.tsv from run.sh and prints the median of each cell and its cost
against the base build, as Markdown tables.

usage: medians.py OUT_DIR/results.tsv
"""
import statistics
import sys
from collections import defaultdict

cells = defaultdict(list)
for line in open(sys.argv[1]):
    runtime, variant, mode, workload, value = line.split()
    cells[(workload, runtime, mode, variant)].append(float(value))

VARIANTS = ["base", "insn", "block", "fold"]
for workload, unit in (("coremark", "iterations/s"), ("fib", "ms")):
    print(f"\n**{workload}, {unit}** (cost: throughput lost against base)\n")
    print("| Runtime | Dispatch | " + " | ".join(VARIANTS) + " |")
    print("|---|---|" + "---:|" * len(VARIANTS))
    for runtime in ("jit", "aot"):
        for mode in ("regvm", "regvm-tail"):
            med = {v: statistics.median(cells[(workload, runtime, mode, v)])
                   for v in VARIANTS if cells[(workload, runtime, mode, v)]}
            if "base" not in med:
                continue
            row = []
            for v in VARIANTS:
                if v not in med:
                    row.append("")
                elif v == "base":
                    row.append(f"{med[v]:,.0f}")
                else:
                    # fib reports time, so throughput is its reciprocal.
                    ratio = med[v] / med["base"] if workload == "coremark" else med["base"] / med[v]
                    row.append(f"{med[v]:,.0f} ({(1 - ratio) * 100:.1f}%)")
            print(f"| {runtime} | {mode} | " + " | ".join(row) + " |")
