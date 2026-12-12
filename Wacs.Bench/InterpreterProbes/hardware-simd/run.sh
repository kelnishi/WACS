#!/bin/sh
# Runs both kernel modules for 20 iterations on both builds build.sh produced, on
# every interpreter, on CoreCLR and NativeAOT. The two builds take turns within
# each round. Writes one line per run to OUT_DIR/results.tsv:
#
#   runtime  variant  mode  module  result  run_ms  alloc_mb  gen0  gen2  heap_mb  rss_mb
#
# usage: run.sh OUT_DIR [ROUNDS]       ROUNDS defaults to 3
set -eu

OUT=${1:?usage: run.sh OUT_DIR [ROUNDS]}
ROUNDS=${2:-3}
HERE=$(cd "$(dirname "$0")" && pwd)
RES="$OUT/results.tsv"

r=0
while [ "$r" -lt "$ROUNDS" ]; do
    r=$((r + 1))
    for rt in jit aot; do
        for module in simd scalar; do
            for mode in poly switch switch-super regvm; do
                for v in base intrinsics; do
                    if [ "$rt" = aot ]; then set -- "$OUT/$v/aot/SimdHost"
                    else set -- dotnet "$OUT/$v/Wacs.Bench/SimdHost/bin/Release/net8.0/SimdHost.dll"; fi
                    line=$("$@" "$mode" "$HERE/kernels-$module.wasm" run 20)
                    printf '%s\t%s\t%s\t%s\t%s\n' "$rt" "$v" "$mode" "$module" \
                        "$(echo "$line" | tr ' ' '\n' | sed 's/^[a-z0-9_]*=//' | tr '\n' '\t' | sed 's/\t$//')" >> "$RES"
                done
            done
        done
    done
    echo "round $r done"
done
