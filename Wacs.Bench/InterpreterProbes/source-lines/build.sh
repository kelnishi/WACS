#!/bin/sh
# Builds the probe's modules with debug information and records the line table
# of each as the DWARF dumper prints it.
#
#   trap-O0.wasm, trap-O2.wasm   trap.c, DWARF 4
#   trap-O2-v5.wasm              trap.c, DWARF 5
#   OUT_DIR/large.wasm           gen-large.py output, for the size measurement
#   expected/NAME.txt            the dumper's .debug_line output for each trap module
#
# usage: build.sh OUT_DIR
#
#   CC         a clang that targets wasm32 (default: clang)
#   WASM_LD    wasm-ld (default: wasm-ld on PATH, else the one rustup ships)
#   DWARFDUMP  llvm-dwarfdump (default: llvm-dwarfdump on PATH, else dwarfdump)
#   LARGE_N    functions in the large module (default: 12000)
set -eu

OUT=${1:?usage: build.sh OUT_DIR}
HERE=$(cd "$(dirname "$0")" && pwd)
CC=${CC:-clang}
if [ -z "${WASM_LD:-}" ]; then
    if command -v wasm-ld >/dev/null 2>&1; then WASM_LD=wasm-ld
    else WASM_LD=$(find "${RUSTUP_HOME:-$HOME/.rustup}/toolchains" -name wasm-ld -path '*gcc-ld*' 2>/dev/null | head -1); fi
fi
[ -n "$WASM_LD" ] || { echo "build.sh: no wasm-ld found; set WASM_LD" >&2; exit 1; }
if [ -z "${DWARFDUMP:-}" ]; then
    if command -v llvm-dwarfdump >/dev/null 2>&1; then DWARFDUMP=llvm-dwarfdump; else DWARFDUMP=dwarfdump; fi
fi

mkdir -p "$OUT" "$HERE/expected"
flags="--target=wasm32 -ffreestanding -nostdlib"
link="--no-entry --export-memory -z stack-size=65536"

build() { # name source cflags...
    name=$1; src=$2; shift 2
    # shellcheck disable=SC2086
    "$CC" $flags "$@" -c "$src" -o "$OUT/$name.o"
}

# The object is compiled from inside the source directory so that the file
# names in the line table do not depend on where the checkout is.
cd "$HERE"
for spec in "trap-O0:-O0 -g" "trap-O2:-O2 -g" "trap-O2-v5:-O2 -g -gdwarf-5"; do
    name=${spec%%:*}
    # shellcheck disable=SC2086
    build "$name" trap.c ${spec#*:} -fdebug-compilation-dir=.
    # shellcheck disable=SC2086
    "$WASM_LD" $link "$OUT/$name.o" -o "$HERE/$name.wasm"
    "$DWARFDUMP" --debug-line "$name.wasm" 2>/dev/null > "expected/$name.txt"
done

python3 "$HERE/gen-large.py" "${LARGE_N:-12000}" > "$OUT/large.c"
build large "$OUT/large.c" -O1 -g
# shellcheck disable=SC2086
"$WASM_LD" $link "$OUT/large.o" -o "$OUT/large.wasm"
"$DWARFDUMP" --debug-line "$OUT/large.wasm" 2>/dev/null > "$OUT/large.txt"

echo "Compiler: $("$CC" --version | head -1)"
echo "Linker:   $("$WASM_LD" --version)"
ls -l "$HERE"/trap-*.wasm "$OUT/large.wasm"
