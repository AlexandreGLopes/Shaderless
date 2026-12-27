#!/usr/bin/env bash
set -e

DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# Fix WebKitGTK DMA-BUF rendering compatibility on NVIDIA.
# The window backend (Wayland or X11) is chosen by Shaderless itself; SHADERLESS_WINDOW_BACKEND=x11|wayland overrides it.
export WEBKIT_DISABLE_DMABUF_RENDERER=1

# GPU driver shader caching optimizations
export __GL_SHADER_DISK_CACHE=1
export __GL_SHADER_DISK_CACHE_SKIP_CLEANUP=1

if [ -x "$DIR/bin/Shaderless" ]; then
    exec "$DIR/bin/Shaderless" "$@"
fi

if [ -x "$DIR/Shaderless" ]; then
    exec "$DIR/Shaderless" "$@"
fi

# Source checkout: the app and shaderless-cli are built together, in Release. The app looks for the CLI in the
# same configuration's output (Offline Record and the Steam wrapper need it), so one never goes without the other.
GUI="$DIR/src/Shaderless.App/bin/Release/net10.0/Shaderless"
CLI="$DIR/src/Shaderless.Cli/bin/Release/net10.0/shaderless-cli"
stale() {
    [ -x "$1" ] || return 0
    [ -n "$(find "$DIR/src" "$DIR/upstream" \( -name bin -o -name obj \) -prune -o -type f \( -name '*.cs' -o -name '*.csproj' -o -name '*.props' -o -name '*.dll' -o -name '*.exe' -o -name '*.sh' \) -newer "$1" -print -quit 2>/dev/null)" ]
}
if stale "$GUI" || stale "$CLI"; then
    echo "Building Shaderless (app and CLI, Release)..." >&2
    command -v notify-send >/dev/null 2>&1 && notify-send Shaderless "Building the app and CLI. It opens when done." >/dev/null 2>&1 || true
    for P in Shaderless.App Shaderless.Cli; do
        dotnet build "$DIR/src/$P/$P.csproj" -c Release -nologo -v quiet -clp:ErrorsOnly >&2 || { echo "error: building $P failed" >&2; exit 1; }
    done
    # a project with nothing to rebuild keeps its old timestamp
    touch "$GUI" "$CLI"
fi
exec "$GUI" "$@"
