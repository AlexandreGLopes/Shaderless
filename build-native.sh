#!/usr/bin/env bash
# Builds Shaderless's three Windows-side binaries with mingw-w64 (they run inside Proton):
#   recorder  src/Shaderless.Core/Native/d3d12.dll           (recorder.cpp, exports as in d3d12.def)
#   dxgi      src/Shaderless.Core/Native/dxgi.dll            the Streamline companion proxy (dxgi.cpp, exports as in dxgi.def)
#   warmer    src/Shaderless.Core/Native/shaderless_warm.exe (warmer.cpp + upstream proxy/warm11.cpp)
# Usage: ./build-native.sh [--container] [recorder|dxgi|warmer ...]     (no target: all three)
# Needs: x86_64-w64-mingw32-g++ with recent DirectX 12 headers (Arch: mingw-w64-gcc), or --container
#        (docker or podman; it downloads the Arch image and compiler, so it is never picked by itself).
# A binary is replaced only when every requested build passes and each DLL exports what its .def says.
set -euo pipefail
DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
N="$DIR/src/Shaderless.Core/Native"
FLAGS=(-O2 -s -std=c++20 -static -static-libgcc -static-libstdc++)

die() { echo "error: $*" >&2; exit 1; }

container=0
targets=()
for arg in "$@"; do
    case "$arg" in
        --container) container=1 ;;
        recorder|dxgi|warmer) targets+=("$arg") ;;
        -h|--help) sed -n '2,10p' "${BASH_SOURCE[0]}"; exit 0 ;;
        *) die "unknown argument '$arg' (use: [--container] [recorder|dxgi|warmer ...])" ;;
    esac
done
[ ${#targets[@]} -gt 0 ] || targets=(recorder dxgi warmer)

binary_of() {
    case "$1" in
        recorder) echo d3d12.dll ;;
        dxgi) echo dxgi.dll ;;
        warmer) echo shaderless_warm.exe ;;
    esac
}

# "name ordinal" per export; '-' for a name without a fixed ordinal or an ordinal without a name
def_exports() {
    awk '/^[ \t]*EXPORTS/ { on = 1; next }
         on && NF && $1 !~ /^;/ {
             ord = "-"; noname = 0
             for (i = 2; i <= NF; i++) { if ($i ~ /^@[0-9]+$/) ord = substr($i, 2); if ($i == "NONAME") noname = 1 }
             print (noname ? "-" : $1), ord
         }' "$1" | tr -d '\r'
}

dll_exports() {
    "$OBJDUMP" -p "$1" | awk '
        /^Export Address Table -- Ordinal Base/ { base = $NF; table = "eat"; next }
        /^\[Ordinal\/Name Pointer\] Table/ { table = "names"; next }
        /^[^ \t\[]/ || /^[ \t]*$/ { table = ""; next }
        table != "" && /^[ \t]*\[/ {    # entries only: newer binutils also print a column header
            index_ = $0; sub(/^[^\[]*\[[ \t]*/, "", index_); sub(/\].*/, "", index_)
            if (table == "eat") used[base + index_] = 1
            else { print $NF, base + index_; named[base + index_] = 1 }
        }
        END { for (o in used) if (!(o in named)) print "-", o }'
}

check_exports() { # dll def
    local expected actual
    expected="$(def_exports "$2")"
    # the .def may leave the ordinal to the linker: compare those by name only
    actual="$(awk 'NR == FNR { if ($2 == "-") free[$1] = 1; next } { print $1, (($1 in free) ? "-" : $2) }' \
        <(echo "$expected") <(dll_exports "$1"))"
    if [ "$(echo "$expected" | LC_ALL=C sort)" != "$(echo "$actual" | LC_ALL=C sort)" ]; then
        echo "exports of $(basename "$1") differ from $(basename "$2") (only in the .def, then indented: only built):" >&2
        LC_ALL=C comm -3 <(echo "$expected" | LC_ALL=C sort) <(echo "$actual" | LC_ALL=C sort) >&2 || true  # no diff in the Arch image
        return 1
    fi
}

check_compiler() {
    command -v "$CXX" >/dev/null || die "$CXX not found. Install mingw-w64, or run: ./build-native.sh --container"
    command -v "$OBJDUMP" >/dev/null || die "$OBJDUMP not found (mingw-w64 binutils); it is needed to check the exports"
    local t
    for t in "${targets[@]}"; do
        [ "$t" = dxgi ] && continue
        if ! printf '#include <windows.h>\n#include <d3d12.h>\nID3D12StateObject* probe;\n' | "$CXX" -std=c++20 -x c++ -fsyntax-only - 2>/dev/null; then
            die "the DirectX 12 headers of $CXX are too old: they don't know ID3D12StateObject (ray tracing), which the $t uses.
Run ./build-native.sh --container to build with Arch's mingw-w64 (needs docker or podman, downloads packages)."
        fi
        break
    done
}

build() { # target outdir
    case "$1" in
        recorder)
            echo "== d3d12.dll (recorder)"
            "$CXX" "${FLAGS[@]}" -shared -o "$2/d3d12.dll" "$N/recorder.cpp" "$N/d3d12.def" -lbcrypt -ldxguid -luuid
            check_exports "$2/d3d12.dll" "$N/d3d12.def" ;;
        dxgi)
            echo "== dxgi.dll (Streamline companion proxy)"
            "$CXX" "${FLAGS[@]}" -shared -o "$2/dxgi.dll" "$N/dxgi.cpp" "$N/dxgi.def"
            check_exports "$2/dxgi.dll" "$N/dxgi.def" ;;
        warmer)
            echo "== shaderless_warm.exe (warmer)"
            "$CXX" "${FLAGS[@]}" -municode -I"$DIR/upstream/proxy" -o "$2/shaderless_warm.exe" "$N/warmer.cpp" "$DIR/upstream/proxy/warm11.cpp" \
                -ld3d12 -ld3d11 -ldxgi -ld3dcompiler -lbcrypt -ldxguid -luuid -lole32 ;;
    esac
}

build_all() { # outdir
    CXX="${CXX:-x86_64-w64-mingw32-g++}"
    OBJDUMP="${OBJDUMP:-x86_64-w64-mingw32-objdump}"
    check_compiler
    local t
    for t in "${targets[@]}"; do
        build "$t" "$1" || die "$t failed; no binary was replaced"
    done
}

# inside the container: build and check into the mounted folder, the host installs
if [ -n "${SHADERLESS_NATIVE_OUT:-}" ]; then
    build_all "$SHADERLESS_NATIVE_OUT"
    exit 0
fi

OUT="$(mktemp -d)"
trap 'rm -rf "$OUT"' EXIT

if [ "$container" = 1 ]; then
    runtime="$(command -v docker || command -v podman)" || die "--container needs docker or podman"
    echo "== building in an Arch Linux container ($(basename "$runtime")); downloads packages"
    # source read-only; only $OUT is writable. label=disable: SELinux hosts, without relabelling the source
    "$runtime" run --rm --security-opt label=disable -v "$DIR:/src:ro" -v "$OUT:/out" -e SHADERLESS_NATIVE_OUT=/out \
        docker.io/library/archlinux:latest bash -c \
        'pacman -Syu --noconfirm --needed mingw-w64-gcc && exec bash /src/build-native.sh "$@"' build-native "${targets[@]}" \
        || die "the container build failed; no binary was replaced"
else
    build_all "$OUT"
fi

for t in "${targets[@]}"; do
    [ -s "$OUT/$(binary_of "$t")" ] || die "$(binary_of "$t") was not produced; no binary was replaced"
done
for t in "${targets[@]}"; do
    f="$(binary_of "$t")"
    cp "$OUT/$f" "$N/.$f.new"
    mv -f "$N/.$f.new" "$N/$f"
done

echo "done: ${targets[*]}"
