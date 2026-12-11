#!/bin/sh
# Builds CoreMark three ways from one checkout of https://github.com/eembc/coremark:
#
#   coremark-wasi.wasm     WASI preview 1 command; prints the CoreMark report
#   coremark-minimal.wasm  imports env.clock_ms, exports run () -> f32 (iterations/s)
#   coremark-native        host executable, the baseline the modules are compared with
#
# usage: build.sh COREMARK_SRC [OUT_DIR]
#
#   CC       a clang that targets wasm32 and the host (default: clang)
#   WASM_LD  wasm-ld (default: wasm-ld on PATH, else the one rustup ships)
#
# The modules are freestanding: port/ supplies time, output, memset and memcpy, so
# no WASI sysroot is needed. The CoreMark sources are compiled as published.
set -eu

SRC=${1:?usage: build.sh COREMARK_SRC [OUT_DIR]}
HERE=$(cd "$(dirname "$0")" && pwd)
OUT=${2:-$HERE}
CC=${CC:-clang}

if [ -z "${WASM_LD:-}" ]; then
    if command -v wasm-ld >/dev/null 2>&1; then
        WASM_LD=wasm-ld
    else
        WASM_LD=$(find "${RUSTUP_HOME:-$HOME/.rustup}/toolchains" -name wasm-ld -path '*gcc-ld*' 2>/dev/null | head -1)
    fi
fi
[ -n "$WASM_LD" ] || { echo "build.sh: no wasm-ld found; set WASM_LD" >&2; exit 1; }

CORE="core_list_join.c core_main.c core_matrix.c core_state.c core_util.c"
OPT="-O3"
OBJ=$(mktemp -d "${TMPDIR:-/tmp}/coremark-build.XXXXXX")

build_wasm() { # name define entry-export
    name=$1; define=$2; entry=$3
    flags="$OPT --target=wasm32 -ffreestanding -nostdlib"
    objs=""
    for f in $CORE; do
        "$CC" $flags -I"$HERE/port" -I"$SRC" -DITERATIONS=0 -DPERFORMANCE_RUN=1 \
            -DFLAGS_STR="\"$flags\"" -c "$SRC/$f" -o "$OBJ/$name-${f%.c}.o"
        objs="$objs $OBJ/$name-${f%.c}.o"
    done
    # -fno-builtin keeps the port's own memset and memcpy loops from being turned
    # into calls to themselves.
    "$CC" $flags -fno-builtin -I"$HERE/port" -I"$SRC" -DITERATIONS=0 -DPERFORMANCE_RUN=1 \
        -DFLAGS_STR="\"$flags\"" -D"$define" -c "$HERE/port/core_portme.c" -o "$OBJ/$name-portme.o"
    "$WASM_LD" --no-entry --export="$entry" --export-memory --strip-debug \
        -z stack-size=65536 $objs "$OBJ/$name-portme.o" -o "$OUT/$name.wasm"
}

build_wasm coremark-wasi COREMARK_WASI _start
build_wasm coremark-minimal COREMARK_MINIMAL run

native_flags="$OPT"
"$CC" $native_flags -I"$SRC/posix" -I"$SRC" -DITERATIONS=0 -DPERFORMANCE_RUN=1 \
    -DFLAGS_STR="\"$native_flags\"" \
    $(for f in $CORE; do printf '%s ' "$SRC/$f"; done) "$SRC/posix/core_portme.c" \
    -o "$OUT/coremark-native"

echo "CoreMark source: $(git -C "$SRC" rev-parse HEAD 2>/dev/null || echo unknown)"
echo "Compiler:        $("$CC" --version | head -1)"
echo "Linker:          $("$WASM_LD" --version)"
ls -l "$OUT/coremark-wasi.wasm" "$OUT/coremark-minimal.wasm" "$OUT/coremark-native"
