#!/bin/sh
# Builds the measuring host (host/) twice from one commit of this repository, each
# in its own copy of the sources, so that Wacs.Core in the checkout is not touched:
#
#   base    the sources as committed
#   packed  StoreArray.cs replaces Runtime/GC/StoreArray.cs, and readers.patch is applied
#
# Each copy gets a CoreCLR build and a NativeAOT publish (in OUT_DIR/<variant>/aot).
#
# usage: build.sh OUT_DIR        OUT_DIR must not hold an earlier build
#
#   BASE          commit to build (default: HEAD)
#   RID           runtime identifier for the NativeAOT publish (default: osx-arm64)
#   DOTNET_FLAGS  extra arguments for dotnet build and dotnet publish
set -eu

OUT=${1:?usage: build.sh OUT_DIR}
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=$(git -C "$HERE" rev-parse --show-toplevel)
BASE=${BASE:-HEAD}
RID=${RID:-osx-arm64}
PROJ=Wacs.Bench/GcHost

mkdir -p "$OUT"
for v in base packed; do
    dir="$OUT/$v"
    [ ! -e "$dir" ] || { echo "build.sh: $dir exists; use a new OUT_DIR" >&2; exit 1; }
    mkdir "$dir"
    git -C "$ROOT" archive "$BASE" Directory.Build.props global.json \
        Wacs.Core/Wacs.Core Wacs.Core/Wacs.Compilation | tar -x -C "$dir"
    mkdir -p "$dir/$PROJ"
    cp "$HERE/host/GcHost.csproj" "$HERE/host/Program.cs" "$dir/$PROJ/"
    if [ "$v" = packed ]; then
        patch -s -p1 -d "$dir" < "$HERE/readers.patch"
        cp "$HERE/StoreArray.cs" "$dir/Wacs.Core/Wacs.Core/Runtime/GC/StoreArray.cs"
    fi
    # shellcheck disable=SC2086
    (cd "$dir" && dotnet build "$PROJ" -c Release ${DOTNET_FLAGS:-} > build.log 2>&1) \
        || { echo "build.sh: $v build failed, see $dir/build.log" >&2; exit 1; }
    # shellcheck disable=SC2086
    (cd "$dir" && dotnet publish "$PROJ" -c Release -r "$RID" -o aot ${DOTNET_FLAGS:-} > publish.log 2>&1) \
        || { echo "build.sh: $v publish failed, see $dir/publish.log" >&2; exit 1; }
    echo "built $v"
done
