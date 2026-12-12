#!/bin/sh
# Builds kernels.c twice: with -msimd128 (kernels-simd.wasm) and without
# (kernels-scalar.wasm), so the SIMD module has a scalar reference.
#
# usage: build-modules.sh
#
#   CC       a clang that targets wasm32 (default: clang)
#   WASM_LD  wasm-ld (default: wasm-ld on PATH, else the one rustup ships)
set -eu

HERE=$(cd "$(dirname "$0")" && pwd)
CC=${CC:-clang}
if [ -z "${WASM_LD:-}" ]; then
    if command -v wasm-ld >/dev/null 2>&1; then WASM_LD=wasm-ld
    else WASM_LD=$(find "${RUSTUP_HOME:-$HOME/.rustup}/toolchains" -name wasm-ld -path '*gcc-ld*' 2>/dev/null | head -1); fi
fi
[ -n "$WASM_LD" ] || { echo "build-modules.sh: no wasm-ld found; set WASM_LD" >&2; exit 1; }
OBJ=$(mktemp -d "${TMPDIR:-/tmp}/simd-build.XXXXXX")

for spec in "simd:-msimd128" "scalar:-mno-simd128"; do
    name=kernels-${spec%%:*}
    # -fno-builtin keeps the clearing loop from becoming a call to memset.
    "$CC" -O2 "${spec#*:}" --target=wasm32 -ffreestanding -nostdlib -fno-builtin \
        -c "$HERE/kernels.c" -o "$OBJ/$name.o"
    "$WASM_LD" --no-entry --export-memory --strip-debug -z stack-size=65536 \
        "$OBJ/$name.o" -o "$HERE/$name.wasm"
done

echo "Compiler: $("$CC" --version | head -1)"
echo "Linker:   $("$WASM_LD" --version)"
ls -l "$HERE"/kernels-*.wasm
