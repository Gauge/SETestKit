#!/usr/bin/env bash
# setk doctor: what each part of the kit needs on this machine, what is there, and what is missing.
# Read-only; starts nothing. Exit 1 when something the offline tools need is missing.
source "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/../lib/common.sh"
bad=0; warned=0
ok() { printf '  ok    %-22s %s\n' "$1" "$2"; }
no() { printf '  MISS  %-22s %s\n' "$1" "$2"; bad=1; }
meh() { printf '  warn  %-22s %s\n' "$1" "$2"; warned=1; }
have() { command -v "$1" >/dev/null 2>&1; }

echo "offline (setk check, lint, tests, new)"
if have dotnet; then
  sdks=$(dotnet --list-sdks 2>/dev/null | awk '{print $1}' | tr '\n' ' ')
  if grep -qE '(^| )(9|[1-9][0-9])\.' <<< "$sdks"; then ok dotnet "$sdks"; else no dotnet "SDK 9 or newer needed for the tests (have: ${sdks:-none})"; fi
else no dotnet "install the .NET SDK 9+"; fi
have python3 && ok python3 "$(python3 --version 2>&1)" || no python3 "lint, world building and workshop need it"
if [ -f "$bin64/VRage.Game.dll" ]; then ok "game (binarypath)" "$bin64"
else no "game (binarypath)" "'$bin64': set binarypath in $kit/local.ini ([mdk] section), a mod's mdk.local.ini, or SETK_BIN64"; fi
[ -f "$kit/local.ini" ] && ok "kit local.ini" "$kit/local.ini" || meh "kit local.ini" "missing: copy a mod's mdk.local.ini there so every mod finds the game"
if [ -n "$config" ]; then ok "mod (setk.ini)" "$config"; else meh "mod (setk.ini)" "none here; setk init writes one, setk new makes a mod"; fi

echo
echo "live (setk live)"
if [ -d "$mods" ]; then ok "Mods folder (output)" "$mods"; else no "Mods folder (output)" "'$mods': set output in local.ini or SETK_MODS"; fi
roaming="$(dirname "$mods")"
for t in gamescope gcc pactl pgrep; do have "$t" && ok "$t" "$(command -v "$t")" || no "$t" "needed by setk live"; done
if echo '#include <X11/extensions/XTest.h>' | gcc -E -x c - >/dev/null 2>&1; then ok "XTest headers" "libXtst-devel / libxtst-dev"
else no "XTest headers" "install libXtst-devel (Fedora) or libxtst-dev (Debian) to build live/xse.c"; fi
python3 -c 'import PIL' 2>/dev/null && ok "Pillow" "screenshots as PNG" || meh "Pillow" "pip install pillow: setk live shot needs it"
# shellcheck source=../live/game.sh
source "$kit/live/game.sh"
p=$(proton_dir)
if [ -n "$p" ]; then ok Proton "$p"; prefix_matches "$p" 2>/dev/null && ok "Proton prefix" "matches $compat" || meh "Proton prefix" "$(prefix_matches "$p" 2>&1)"
else no Proton "no compatibility tool mapped to Space Engineers in Steam (or set LIVE_PROTON)"; fi
r=$(runtime_dir); [ -n "$r" ] && ok "Steam Linux Runtime" "$r" || no "Steam Linux Runtime" "install SteamLinuxRuntime_sniper (or set LIVE_RUNTIME)"
src=$(cfg world source ToastyBugs)
found=$(ls -d "$roaming"/Saves/*/"$src" 2>/dev/null | head -1)
[ -n "$found" ] && ok "source world" "$found" || meh "source world" "no save named '$src' under $roaming/Saves ([world] source, LT_SOURCE)"
pgrep -x steam >/dev/null && ok Steam "running: the game signs in as you, LastSession.sbl is swapped and restored" \
  || ok Steam "not running: the game plays as the offline user"
load=$(cut -d' ' -f1 /proc/loadavg)
awk -v l="$load" -v m="${SETK_MAX_LOAD:-40}" 'BEGIN { exit !(l < m) }' && ok load "$load (gate ${SETK_MAX_LOAD:-40})" \
  || meh load "$load is over the gate (${SETK_MAX_LOAD:-40}): setk live up waits"

echo
if [ "$bad" = 1 ]; then echo "some tools are missing (MISS above)"; exit 1; fi
[ "$warned" = 1 ] && echo "ready, with warnings" || echo "ready"
