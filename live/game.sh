# The game driver: Space Engineers in a headless gamescope, input by XTEST on gamescope's own
# XWayland display, frames read back with XGetImage. Nothing appears on the desktop. Sourced by lt
# after lib/common.sh (bin64, mods, state, app). Generalised from the GrappleHook, Thermodynamics
# and GridGarage harnesses, which shared it almost line for line.
#
# Environment: LIVE_LOW (1: 960x540 at 20 fps, lowest graphics, niced and pinned; 0: full size),
# LIVE_WIDTH/HEIGHT/FPS, LIVE_NICE (10), LIVE_CPUS (0-7), LIVE_PULSAR (0: bare game; 1: through
# Pulsar and its plugins), LIVE_PROTON, LIVE_RUNTIME, LIVE_STEAM, LIVE_ALLOW_PREFIX_CHANGE,
# LIVE_CONTINUE_Y (Continue Game's height in 1/10000 of the window; 5139 since update 1.211).

live_dir="$kit/live"
xse="$live_dir/bin/xse"
# Machine-wide: there is one game. Display, audio sink, the player's saved graphics settings.
live_state="$kit/out/live"; mkdir -p "$live_state"

# LIVE_LOW=1 (default): the smallest footprint the game allows. A 960x540 nested screen capped at
# LIVE_FPS (default 20) frames a second through the game's VSync, every render setting at its lowest
# (lowcfg.py, the player's SpaceEngineers.cfg restored on stop), no -useallavailablecores, and the
# whole process tree at nice LIVE_NICE (10) on LIVE_CPUS (0-7). LIVE_LOW=0 is the old full-size run.
low="${LIVE_LOW:-1}"
if [ "$low" = 1 ]; then
  : "${LIVE_WIDTH:=960}" "${LIVE_HEIGHT:=540}" "${LIVE_FPS:=20}"
else
  : "${LIVE_WIDTH:=2560}" "${LIVE_HEIGHT:=1440}" "${LIVE_FPS:=60}"
fi

game="$(dirname "$bin64")"
roaming="$(dirname "$mods")"
compat="${mods%%/pfx/*}"
library="${compat%/compatdata/*}"
steam="${LIVE_STEAM:-$HOME/.local/share/Steam}"

proton_dir() {
  [ -n "${LIVE_PROTON:-}" ] && { echo "$LIVE_PROTON"; return; }
  # Only the tool Steam maps to this app. Never guess: another Proton rewrites the prefix.
  local name
  # The game's own mapping, else the global default ("0"), which is what Steam itself falls back to.
  local key
  for key in "$app" 0; do
    name=$(awk -v app="\"$key\"" '/"CompatToolMapping"/{m=1} m&&$1==app{f=1} f&&$1=="\"name\""{gsub(/"/,"",$2); print $2; exit}' \
      "$steam/config/config.vdf" 2>/dev/null)
    [ -n "$name" ] && break
  done
  [ -n "$name" ] || return
  for d in "$steam/compatibilitytools.d/$name" "$steam/steamapps/common/$name" "$library/common/$name"; do
    [ -x "$d/proton" ] && { echo "$d"; return; }
  done
}

# The prefix records the Proton that last ran it; a different one upgrades or downgrades it.
prefix_matches() {
  local want have
  want=$(sed -n 's/^CURRENT_PREFIX_VERSION="\(.*\)"/\1/p' "$1/proton")
  have=$(head -1 "$compat/version" 2>/dev/null)
  [ -z "$have" ] || [ "$want" = "$have" ] || [ "${LIVE_ALLOW_PREFIX_CHANGE:-}" = 1 ] && return 0
  echo "$want would rewrite the prefix, which $have last ran; set LIVE_PROTON, or LIVE_ALLOW_PREFIX_CHANGE=1 to accept" >&2
  return 1
}

runtime_dir() {
  [ -n "${LIVE_RUNTIME:-}" ] && { echo "$LIVE_RUNTIME"; return; }
  for d in SteamLinuxRuntime_4 SteamLinuxRuntime_sniper; do
    [ -x "$steam/steamapps/common/$d/_v2-entry-point" ] && { echo "$steam/steamapps/common/$d"; return; }
  done
}

display() { cat "$live_state/display" 2>/dev/null; }
window() { DISPLAY=$(display) "$xse" find "Space Engineers" | head -1; }
newest_log() { ls -t "$roaming"/SpaceEngineers_*.log 2>/dev/null | head -1; }
# Through Pulsar the game is ../Pulsar/Legacy.exe; bare, Proton shows it on a drive letter (S:\...).
game_pid() { pgrep -f '^(\.\./Pulsar/Legacy\.exe|/[^ ]*/Bin64/SpaceEngineers\.exe|[A-Z]:\\.*\\Bin64\\SpaceEngineers\.exe)( |$)' | head -1; }
gamescope_running() { pgrep -f '^gamescope ' >/dev/null; }

build_xse() {
  mkdir -p "$live_dir/bin"
  [ "$xse" -nt "$live_dir/xse.c" ] || gcc -O2 -o "$xse" "$live_dir/xse.c" -lXtst -lX11
}

start() {
  build_xse
  gamescope_running && { echo "gamescope is already running; live.sh stop first" >&2; return 1; }
  pgrep -f "AppId=$app" >/dev/null && { echo "the game is running outside this harness; close it first" >&2; return 1; }
  local proton runtime launcher
  proton=$(proton_dir); runtime=$(runtime_dir)
  [ -x "$proton/proton" ] && [ -n "$runtime" ] || { echo "no Proton mapped for $app ($proton) or no Steam Linux Runtime ($runtime)" >&2; return 1; }
  prefix_matches "$proton" || return 1
  # Steam's own launch goes through Pulsar when it is installed; match it so plugins load the same.
  # LIVE_PULSAR=0 (the default) starts the game bare: no plugins, a quicker boot.
  if [ "${LIVE_PULSAR:-0}" != 0 ] && [ -f "$game/Pulsar/Legacy.exe" ]; then launcher=(../Pulsar/Legacy.exe "$bin64/SpaceEngineers.exe" -useallavailablecores)
  else launcher=("$bin64/SpaceEngineers.exe" -useallavailablecores); fi
  local wrap=()
  if [ "$low" = 1 ]; then
    [ "${launcher[-1]}" = -useallavailablecores ] && unset 'launcher[-1]'
    python3 -I "$live_dir/lowcfg.py" apply "$roaming/SpaceEngineers.cfg" "$live_state/SpaceEngineers.cfg.user" "$LIVE_WIDTH" "$LIVE_HEIGHT" "$LIVE_FPS" || return 1
    wrap=(nice -n "${LIVE_NICE:-10}" taskset -c "${LIVE_CPUS:-0-7}")
  fi
  # Silence: a null sink, removed again by stop.
  if ! pactl list short sinks 2>/dev/null | grep -q live_game_null; then
    pactl load-module module-null-sink sink_name=live_game_null sink_properties=device.description=LiveGameNull > "$live_state/null-sink" 2>/dev/null || true
  fi
  rm -f "$live_state/display"
  newest_log > "$live_state/log-before"
  local width="$LIVE_WIDTH" height="$LIVE_HEIGHT"
  (
    cd "$bin64" || exit 1
    # Pulsar tells Proton from Windows by STEAM_COMPAT_PROTON and exits on the Windows path without it.
    export SteamAppId=$app SteamGameId=$app SteamOverlayGameId=$app STEAM_COMPAT_APP_ID=$app SteamClientLaunch=1 SteamEnv=1 STEAM_COMPAT_PROTON=1
    export STEAM_COMPAT_CLIENT_INSTALL_PATH="$steam" STEAM_COMPAT_DATA_PATH="$compat" STEAM_COMPAT_INSTALL_PATH="$game"
    export STEAM_COMPAT_LIBRARY_PATHS="$steam/steamapps:$library" STEAM_COMPAT_TOOL_PATHS="$proton:$runtime"
    export STEAM_COMPAT_MOUNTS="$steam/steamapps/common/Steamworks Shared:$runtime"
    export STEAM_COMPAT_SHADER_PATH="$library/shadercache/$app" STEAM_COMPAT_FLAGS=search-cwd
    export DISABLE_MANGOHUD=1 ENABLE_GAMESCOPE_WSI=0 PULSE_SINK=live_game_null
    exec "${wrap[@]}" setsid gamescope --backend headless -W "$width" -H "$height" -w "$width" -h "$height" -r "$LIVE_FPS" --force-windows-fullscreen -- \
      env -u WAYLAND_DISPLAY sh -c 'echo "$DISPLAY" > "$0"; exec "$@"' "$live_state/display" \
      "$runtime/_v2-entry-point" --verb=waitforexitandrun -- "$proton/proton" waitforexitandrun "${launcher[@]}"
  ) > "$live_state/gamescope.log" 2>&1 &
  for _ in $(seq 1 30); do [ -s "$live_state/display" ] && break; sleep 1; done
  [ -s "$live_state/display" ] || { echo "gamescope did not start; see $live_state/gamescope.log" >&2; return 1; }
  echo "gamescope display $(display)"
}

stop() {
  local pid; pid=$(game_pid)
  [ -n "$pid" ] && kill "$pid"
  for _ in $(seq 1 40); do gamescope_running || break; sleep 1; done
  gamescope_running && pkill -f '^gamescope '
  for _ in $(seq 1 20); do pgrep -f "$compat" >/dev/null || break; sleep 1; done
  [ -s "$live_state/null-sink" ] && pactl unload-module "$(cat "$live_state/null-sink")" 2>/dev/null
  rm -f "$live_state/null-sink" "$live_state/display"
  # the game is gone, so it can no longer write its config: give the player theirs back
  python3 -I "$live_dir/lowcfg.py" restore "$roaming/SpaceEngineers.cfg" "$live_state/SpaceEngineers.cfg.user"
}

snap() {
  build_xse
  local name="$1" scale="${2:-0.5}" id
  read -r id _ <<< "$(window)"
  DISPLAY=$(display) "$xse" shot "$id" "$state/$name.ppm" || return 1
  python3 -I -c 'import sys
from PIL import Image
im=Image.open(sys.argv[1]); s=float(sys.argv[3])
im.resize((max(1,int(im.width*s)),max(1,int(im.height*s)))).save(sys.argv[2])' "$state/$name.ppm" "$state/$name.png" "$scale"
  rm -f "$state/$name.ppm"
  echo "$state/$name.png"
}

input() { DISPLAY=$(display) "$xse" "$@"; }

input() { build_xse; DISPLAY=$(display) "$xse" "$@"; }
say() { input key Return; sleep .6; input type "$1"; sleep .3; input key Return; sleep 1; }
