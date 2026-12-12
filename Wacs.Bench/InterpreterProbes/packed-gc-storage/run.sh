#!/bin/sh
# Runs the workload and the microbenchmarks on both builds build.sh produced, on
# the polymorphic interpreter and the switch runtime, on CoreCLR and NativeAOT.
# The two builds take turns within each round, so drift over the session falls
# on both alike. Writes one line per run to OUT_DIR/results.tsv:
#
#   runtime  variant  mode  case  result  run_ms  alloc_mb  gen0  gen2  heap_mb  rss_mb
#
# usage: run.sh OUT_DIR [ROUNDS]       ROUNDS defaults to 3
set -eu

OUT=${1:?usage: run.sh OUT_DIR [ROUNDS]}
ROUNDS=${2:-3}
HERE=$(cd "$(dirname "$0")" && pwd)
RES="$OUT/results.tsv"

# module, export and arguments of each case
CASES="workload:strings:300000
workload:sieve:4000000
workload:refs:60000
workload:tree:18 40
workload:run:
micro:array_i8:10000
micro:array_i32:10000
micro:array_ref:10000
micro:struct_field:10000"

r=0
while [ "$r" -lt "$ROUNDS" ]; do
    r=$((r + 1))
    for rt in jit aot; do
        for mode in poly switch; do
            echo "$CASES" | while IFS=: read -r module export args; do
                for v in base packed; do
                    if [ "$rt" = aot ]; then set -- "$OUT/$v/aot/GcHost"
                    else set -- dotnet "$OUT/$v/Wacs.Bench/GcHost/bin/Release/net8.0/GcHost.dll"; fi
                    # shellcheck disable=SC2086
                    line=$("$@" "$mode" "$HERE/$module.wasm" "$export" $args)
                    printf '%s\t%s\t%s\t%s\t%s\n' "$rt" "$v" "$mode" "$export" \
                        "$(echo "$line" | tr ' ' '\n' | sed 's/^[a-z0-9_]*=//' | tr '\n' '\t' | sed 's/\t$//')" >> "$RES"
                done
            done
        done
    done
    echo "round $r done"
done
