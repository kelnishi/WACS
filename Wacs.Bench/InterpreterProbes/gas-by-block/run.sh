#!/bin/sh
# Runs CoreMark and recursive fib(35) on every variant build.sh produced, in both
# register dispatch modes, on CoreCLR and NativeAOT. The variants take turns
# within each round, so drift over the session falls on all of them alike.
# Writes one line per run to OUT_DIR/results.tsv:
#
#   runtime  variant  mode  workload  value
#
# value is iterations per second for coremark and milliseconds for fib.
#
# usage: run.sh OUT_DIR [ROUNDS]       ROUNDS defaults to 3
set -eu

OUT=${1:?usage: run.sh OUT_DIR [ROUNDS]}
ROUNDS=${2:-3}
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=$(git -C "$HERE" rev-parse --show-toplevel)
COREMARK="$ROOT/Wacs.Bench/coremark/coremark-minimal.wasm"
FIB="$ROOT/Wacs.Bench/Wacs.Bench/fib.wasm"
RES="$OUT/results.tsv"

# A limit no run reaches: CoreMark executes about 3.2e10 WebAssembly instructions.
WACS_PROBE_GAS=1000000000000000
export WACS_PROBE_GAS

field() { tr ' ' '\n' | sed -n "s/^$1=//p" | sed 's/^f32=//'; }

r=0
while [ "$r" -lt "$ROUNDS" ]; do
    r=$((r + 1))
    for rt in jit aot; do
        for mode in regvm regvm-tail; do
            for v in base insn block fold; do
                ( if [ "$rt" = aot ]; then exe="$OUT/$v/aot/Wacs.InterpBench"; set -- "$exe"
                  else set -- dotnet "$OUT/$v/Wacs.Bench/Wacs.InterpBench/bin/Release/net8.0/Wacs.InterpBench.dll"; fi
                  val=$("$@" "$mode" "$FIB" --export fib-rec --arg 35 | field run_ms)
                  printf '%s\t%s\t%s\tfib\t%s\n' "$rt" "$v" "$mode" "$val" >> "$RES"
                  val=$("$@" "$mode" "$COREMARK" | field result)
                  printf '%s\t%s\t%s\tcoremark\t%s\n' "$rt" "$v" "$mode" "$val" >> "$RES" )
            done
        done
    done
    echo "round $r done"
done
