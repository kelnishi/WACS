#!/bin/sh
# Times both builds build.sh produced, on CoreCLR and NativeAOT, the two builds
# taking turns within each round. Writes one line per run to OUT_DIR/results.tsv:
#
#   runtime  variant  mode  module  case  result  run_ms  alloc_mb  gen0  gen2  heap_mb  rss_mb
#
# usage: run.sh OUT_DIR SUITE [ROUNDS]     ROUNDS defaults to 3
#
#   SUITE numeric   CoreMark on both register dispatchers. It uses no reference, so
#                   the two builds should score the same.
#   SUITE gc        The GC workload, whole and by case, on every interpreter.
set -eu

OUT=${1:?usage: run.sh OUT_DIR SUITE [ROUNDS]}
SUITE=${2:?usage: run.sh OUT_DIR SUITE [ROUNDS]}
ROUNDS=${3:-3}
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=$(git -C "$HERE" rev-parse --show-toplevel)
RES="$OUT/results.tsv"

one() { # runtime variant mode module-path module-name case...
    rt=$1; v=$2; mode=$3; path=$4; name=$5; shift 5
    if [ "$rt" = aot ]; then host="$OUT/$v/aot/RegGcHost"
    else host="dotnet $OUT/$v/Wacs.Bench/RegGcHost/bin/Release/net8.0/RegGcHost.dll"; fi
    # shellcheck disable=SC2086
    line=$($host "$mode" "$path" "$@")
    printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$rt" "$v" "$mode" "$name" "$(echo "$*" | tr ' ' '_')" \
        "$(echo "$line" | tr ' ' '\n' | sed 's/^[a-z0-9_]*=//' | tr '\n' '\t' | sed 's/\t$//')" >> "$RES"
}

r=0
while [ "$r" -lt "$ROUNDS" ]; do
    r=$((r + 1))
    for rt in jit aot; do
        if [ "$SUITE" = numeric ]; then
            for mode in regvm regvm-tail; do
                for v in base prototype; do
                    one "$rt" "$v" "$mode" "$ROOT/Wacs.Bench/coremark/coremark-minimal.wasm" coremark run
                done
            done
        else
            for c in "run" "strings 300000" "sieve 4000000" "refs 60000" "tree 18 40"; do
                for mode in poly switch regvm regvm-tail; do
                    for v in base prototype; do
                        # shellcheck disable=SC2086
                        one "$rt" "$v" "$mode" "$HERE/workload.wasm" workload $c
                    done
                done
            done
        fi
    done
    echo "round $r done"
done
