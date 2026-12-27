#!/usr/bin/env bash
# Shaderless: Steam launch wrapper for offline sessions without EasyAntiCheat (docs/offline-eac-session.md, 5.4).
# Game launch options:  "<data folder>/bin/steam-launch.sh" %command%
# Written and updated by Shaderless: edits are lost. Without a session or a request it only runs the game.
# State files are read as data, never sourced or evaluated.

appid=
for arg in "$@"; do
    case $arg in AppId=*) appid=${arg#AppId=}; break ;; esac
done
# only digits: the id becomes a folder name below
case $appid in
    '' | *[!0-9]*) exec "$@" ;;
esac

self=${BASH_SOURCE[0]}
[[ $self == */* ]] || self=./$self
bin=${self%/*}
data=${bin%/*}
state=$data/offline/$appid
# a game Shaderless never asked a session for has no state folder (docs 5.10)
[ -d "$state" ] || exec "$@"
journal=$state/session.json
request=$state/request.json
taken=$state/request.taken.json

has_journal() { [ -e "$journal" ] || [ -L "$journal" ]; }
has_journal || [ -e "$request" ] || [ -e "$taken" ] || exec "$@"

# Shaderless's own tools run without the libraries and overlay Steam injects for the game
host() { LD_LIBRARY_PATH="${SYSTEM_LD_LIBRARY_PATH-}" LD_PRELOAD= "$@"; }
notify() {
    printf 'Shaderless: %s\n' "$1" >&2
    command -v notify-send >/dev/null 2>&1 && host notify-send -u critical Shaderless "$1" >/dev/null 2>&1 9>&-
}
fail() { notify "$1"; exit 1; }
# closes the lock: a normal launch doesn't keep it
run_normally() { exec 9>&-; exec "$@"; }

have_flock=
if command -v flock >/dev/null 2>&1; then
    have_flock=1
    exec 9>>"$state/wrapper.lock" || fail "can't open $state/wrapper.lock. The game was not opened."
    flock -w 2 9 || fail "another launch of this game is still being handled. The game was not opened."
fi

cli= dotnet_root=
[ -r "$bin/cli-path" ] && IFS= read -r cli < "$bin/cli-path"
[ -r "$bin/dotnet-root" ] && IFS= read -r dotnet_root < "$bin/dotnet-root"
run_cli() (
    [ -n "$dotnet_root" ] && export DOTNET_ROOT="${DOTNET_ROOT:-$dotnet_root}"
    XDG_DATA_HOME="${data%/*}" host "$cli" "$@"
)
have_cli() { [ -n "$cli" ] && [ -f "$cli" ] && [ -x "$cli" ]; }
# without flock this wrapper holds no lock, so the CLI must respect whoever does
cleanup() { run_cli offline-cleanup "$appid" ${have_flock:+--from-wrapper} >&2; }

recover="Run: \"$cli\" offline-recover $appid . Don't remove this script from the launch options until it is solved."

if has_journal; then
    have_cli || fail "a previous offline session is pending and shaderless-cli is missing. The game was not opened."
    if ! cleanup || has_journal; then
        fail "a previous offline session couldn't be cleaned up. The game was not opened. $recover"
    fi
fi
# left by a wrapper that was interrupted before its session had a journal
[ -e "$taken" ] && rm -f -- "$taken"
[ -e "$request" ] || run_normally "$@"

if [ -z "$have_flock" ] || ! have_cli; then
    written=$(stat -c %Y -- "$request" 2>/dev/null) && (( $(date +%s) - written > 120 )) && { rm -f -- "$request"; run_normally "$@"; }
    if [ -z "$have_flock" ]; then
        rm -f -- "$request"
        fail "an offline session needs the 'flock' tool (util-linux). The game was not opened."
    fi
    fail "an offline session was requested, but shaderless-cli is missing. The game was not opened."
fi

signal= child= interrupted=
on_signal() {
    signal=$1 interrupted=1
    [ -n "$child" ] && kill -s "$1" "$child" 2>/dev/null
}
trap 'on_signal TERM' TERM
trap 'on_signal INT' INT
trap 'on_signal HUP' HUP

# cleanup after a preparation that didn't end in a launch
abandon() {
    trap '' TERM INT HUP
    rm -f -- "$taken"
    if ! cleanup || has_journal; then notify "the game folder isn't restored yet. $recover"; fi
}
signal_status() { case $signal in HUP) echo 129 ;; INT) echo 130 ;; *) echo 143 ;; esac; }

mv -f -- "$request" "$taken" || fail "can't take the offline request. The game was not opened."
# the .exe arguments of Steam's command: where the launcher of a game outside the catalog comes from
exes=()
for arg in "$@"; do
    case $arg in *.[eE][xX][eE]) exes+=(--command-exe "$arg") ;; esac
done
output=$(run_cli offline-prepare "$appid" "${exes[@]}")
prepared=$?
if [ -n "$signal" ]; then
    abandon
    exit "$(signal_status)"
fi
if [ "$prepared" = 3 ] && ! has_journal; then
    trap - TERM INT HUP
    rm -f -- "$taken"
    run_normally "$@"
fi

nonce= launcher= exe=
while IFS= read -r line; do
    case $line in
        shaderless-session:nonce=*) nonce=${line#shaderless-session:nonce=} ;;
        shaderless-session:launcher=*) launcher=${line#shaderless-session:launcher=} ;;
        shaderless-session:exe=*) exe=${line#shaderless-session:exe=} ;;
        *) printf '%s\n' "$line" >&2 ;;
    esac
done <<< "$output"
if [ "$prepared" != 0 ] || [ -z "$nonce" ] || [ -z "$launcher" ] || [ -z "$exe" ]; then
    abandon
    fail "the offline session couldn't be prepared. The game was not opened."
fi

args=() replaced=0
for arg in "$@"; do
    if [[ $arg == "$launcher" ]] || [[ ${arg##*/} == "${launcher##*/}" && $arg -ef $launcher ]]; then
        args+=("$exe")
        replaced=$((replaced + 1))
    else
        args+=("$arg")
    fi
done
if [ "$replaced" != 1 ]; then
    abandon
    fail "expected the launcher ${launcher##*/} once in Steam's command, found $replaced. Remove any launch option that replaces the executable (bash -c ...). The game was not opened."
fi

export SHADERLESS_OFFLINE_SESSION="$nonce"
export WINEDLLOVERRIDES="${WINEDLLOVERRIDES:+$WINEDLLOVERRIDES;}d3d12=n,b"

status=
if [ -z "$signal" ]; then
    # a background command would otherwise ignore INT and lose stdin
    ( trap - INT QUIT; exec "${args[@]}" ) <&0 &
    child=$!
    [ -n "$signal" ] && kill -s "$signal" "$child" 2>/dev/null
    # a signal interrupts wait: wait again until the game has really ended
    while :; do
        interrupted=
        wait "$child"
        status=$?
        [ -n "$interrupted" ] || break
    done
fi

trap '' TERM INT HUP
if ! cleanup || has_journal; then
    notify "the game folder couldn't be restored after the session. $recover"
fi
exit "${status:-$(signal_status)}"
