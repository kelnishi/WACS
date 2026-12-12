#!/usr/bin/env python3
"""Medians of the runs run.sh recorded, as the tables the README shows.

usage: medians.py OUT_DIR/results.tsv
"""
import statistics
import sys
from collections import defaultdict

ms = defaultdict(list)
score = defaultdict(list)
alloc = {}
heap = defaultdict(list)
results = defaultdict(set)

for line in open(sys.argv[1]):
    rt, variant, mode, module, case, result, run_ms, alloc_mb, gen0, gen2, heap_mb, rss_mb = \
        line.rstrip("\n").split("\t")
    key = (module, case, rt, mode, variant)
    ms[key].append(float(run_ms))
    alloc[key] = float(alloc_mb)
    heap[key].append(float(heap_mb))
    if module == "coremark":
        score[key].append(float(result.split("=")[-1]))
    else:
        results[(module, case)].add(result)

med = statistics.median

if any(k[0] == "coremark" for k in ms):
    print("CoreMark score (higher is better)\n")
    print("| Runtime | Dispatch | base | prototype | Ratio |")
    print("|---|---|---:|---:|---:|")
    for rt in ("jit", "aot"):
        for mode in ("regvm", "regvm-tail"):
            b = med(score[("coremark", "run", rt, mode, "base")])
            p = med(score[("coremark", "run", rt, mode, "prototype")])
            print(f"| {rt} | {mode} | {b:,.0f} | {p:,.0f} | {p / b:.3f} |")
    print()

cases = sorted({k[1] for k in ms if k[0] == "workload"}, key=lambda c: (c != "run", c))
if cases:
    bad = {k: v for k, v in results.items() if len(v) != 1}
    print("results agree across every build and mode" if not bad else f"RESULTS DIFFER: {bad}")
    print()
    print("| Case | Runtime | poly | switch | regvm base | regvm | regvm-tail | regvm-tail vs switch |")
    print("|---|---|---:|---:|---:|---:|---:|---:|")
    for case in cases:
        for rt in ("jit", "aot"):
            g = lambda mode, v: med(ms[("workload", case, rt, mode, v)])
            sw = g("switch", "prototype")
            tail = g("regvm-tail", "prototype")
            print(f"| `{case.replace('_', ' ')}` | {rt} | {g('poly', 'prototype'):,.0f} | {sw:,.0f} | "
                  f"{g('regvm', 'base'):,.0f} | {g('regvm', 'prototype'):,.0f} | {tail:,.0f} | {sw / tail:.1f}× |")
    print()
    print("| Case | Runtime | Mode | allocated MiB | peak heap MiB |")
    print("|---|---|---|---:|---:|")
    for mode in ("switch", "regvm-tail"):
        k = ("workload", "run", "jit", mode, "prototype")
        print(f"| `run` | jit | {mode} | {alloc[k]:,.1f} | {med(heap[k]):,.1f} |")
