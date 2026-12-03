# Shared by every setk command: where the kit, the mod and the game are, how heavy to run, and the
# mod's setk.ini. Sourced, never run. Bash 4+.
#
# The mod: the nearest setk.ini at or above the working directory, or SETK_CONFIG=<file>. The
# mod root is that file's directory; every path in it is relative to the mod root.
#
# The game: binarypath (Bin64) and output (the game's Mods folder), first match wins:
#   SETK_BIN64 / SETK_MODS, then the mod's mdk.local.ini, then the kit's own local.ini.

kit="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
app=244850

die() { echo "setk: $*" >&2; exit 2; }

# Heavy work runs niced on one node: this machine is often busy with more important things.
SETK_NICE="${SETK_NICE:-10}"
heavy() { nice -n "$SETK_NICE" "$@"; }
dotnet_build() { heavy dotnet build "$@" -m:1 -nr:false -v quiet -clp:NoSummary; }

# --- the mod -------------------------------------------------------------------------------------

find_config() {
  if [ -n "${SETK_CONFIG:-}" ]; then
    [ -f "$SETK_CONFIG" ] || die "SETK_CONFIG=$SETK_CONFIG does not exist"
    readlink -f "$SETK_CONFIG"; return
  fi
  local d; d="$(pwd)"
  while [ "$d" != / ]; do
    [ -f "$d/setk.ini" ] && { echo "$d/setk.ini"; return; }
    d="$(dirname "$d")"
  done
}

# ini_get <file> <section> <key>: the value, trimmed, without a trailing ; comment.
ini_get() {
  [ -f "$1" ] || return 0
  awk -v want="$2" -v key="$3" '
    /^[ \t]*[;#]/ { next }
    /^[ \t]*\[/ { s=$0; gsub(/^[ \t]*\[|\][ \t]*$/, "", s); next }
    s == want {
      i = index($0, "="); if (i == 0) next
      k = substr($0, 1, i - 1); gsub(/^[ \t]+|[ \t]+$/, "", k)
      if (k != key) next
      v = substr($0, i + 1); sub(/[ \t]+;.*$/, "", v); gsub(/^[ \t]+|[ \t]+$|\r/, "", v)
      print v; exit
    }' "$1"
}

config="$(find_config)"
root="${config:+$(dirname "$config")}"
cfg() { local v; v=$(ini_get "$config" "$1" "$2"); echo "${v:-${3:-}}"; }
# A path from setk.ini, made absolute against the mod root.
cfg_path() { local v; v=$(cfg "$1" "$2" "${3:-}"); [ -z "$v" ] && return 0; case "$v" in /*) echo "$v" ;; *) echo "$root/$v" ;; esac; }
need_mod() { [ -n "$config" ] || die "no setk.ini here or above $(pwd) (setk init writes one; SETK_CONFIG names one)"; }

# --- the game ------------------------------------------------------------------------------------

machine_value() {
  local key="$1" v=""
  [ -n "$root" ] && v=$(ini_get "$root/mdk.local.ini" mdk "$key")
  [ -z "$v" ] && v=$(ini_get "$kit/local.ini" mdk "$key")
  echo "$v"
}
bin64="${SETK_BIN64:-$(machine_value binarypath)}"
mods="${SETK_MODS:-$(machine_value output)}"
need_game() {
  [ -f "$bin64/SpaceEngineers.exe" ] || die "no game at binarypath '$bin64' (set it in $kit/local.ini or the mod's mdk.local.ini, or SETK_BIN64)"
  [ -d "$mods" ] || die "no Mods folder at output '$mods' (set it in $kit/local.ini or the mod's mdk.local.ini, or SETK_MODS)"
}

# State the harness keeps between commands: the mod's out/setk, or the kit's when there is no mod.
state="${root:+$root/out/setk}"; state="${state:-$kit/out}"
mkdir -p "$state"

# --- load gate -----------------------------------------------------------------------------------

# wait_for_load [what]: before something heavy (booting the game), wait until the 1-minute load
# average is under SETK_MAX_LOAD (default 40), up to SETK_LOAD_WAIT seconds (default 3600).
# SETK_MAX_LOAD=0 skips the gate.
wait_for_load() {
  local max="${SETK_MAX_LOAD:-40}" waited=0 limit="${SETK_LOAD_WAIT:-3600}" load
  [ "$max" = 0 ] && return 0
  while :; do
    load=$(cut -d' ' -f1 /proc/loadavg)
    awk -v l="$load" -v m="$max" 'BEGIN { exit !(l < m) }' && return 0
    (( waited == 0 )) && echo "setk: load $load is over $max; waiting before ${1:-starting} (SETK_MAX_LOAD, SETK_LOAD_WAIT)" >&2
    (( waited >= limit )) && { echo "setk: load still $load after ${limit}s; giving up" >&2; return 1; }
    sleep 30; waited=$((waited + 30))
  done
}
