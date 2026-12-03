#!/usr/bin/env bash
# setk init [dir] [--force]: write a setk.ini for an existing mod, guessing what it can from the
# repository: an MDK2 project (a .csproj using Mal.Mdk2, at the root or one folder down) or a
# plain mod (Data/ at the root), the Workshop id (modinfo.sbmi), a live-test probe and test command.
# Review the result: every guess is marked, and the sections it could not guess are left commented.
set -uo pipefail
kit="$(cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/.." && pwd)"
dir=.; force=0
for a in "$@"; do case "$a" in --force) force=1 ;; -*) echo "usage: setk init [dir] [--force]" >&2; exit 2 ;; *) dir="$a" ;; esac; done
dir=$(cd "$dir" && pwd) || exit 2
out="$dir/setk.ini"
[ -f "$out" ] && [ "$force" = 0 ] && { echo "setk: $out exists (--force replaces it)" >&2; exit 2; }

name=$(basename "$dir")
project=""
for f in "$dir"/*.csproj "$dir"/*/*.csproj; do
  [ -f "$f" ] && grep -q "Mal.Mdk2" "$f" && { project="${f#"$dir"/}"; break; }
done

# The Workshop id: modinfo.sbmi anywhere shallow (the game writes it on publish).
workshop=""
sbmi=$(find "$dir" -maxdepth 3 -name modinfo.sbmi -not -path '*/bin/*' -not -path '*/obj/*' 2>/dev/null | head -1)
[ -n "$sbmi" ] && workshop=$(grep -oE '<(Id|WorkshopId)>[1-9][0-9]*</' "$sbmi" | grep -oE '[0-9]+' | head -1)

# A probe: any Data/Scripts under tools/ or tests/ whose .cs logs "[Tag] " lines (or uses ProbeBase).
probe=""; probe_tag=""; probe_mode=inject
for p in $(find "$dir/tools" "$dir/tests" -path '*/Data/Scripts' -not -path '*/bin/*' -not -path '*/obj/*' 2>/dev/null | awk '{ print (/probe/ ? 0 : 1) "\t" $0 }' | sort | cut -f2); do
  file=$(grep -RlE 'MyLog\.Default\.[A-Za-z]+\("\[[A-Za-z0-9_]+\] |ProbeBase' "$p" --include=*.cs 2>/dev/null | head -1)
  [ -n "$file" ] || continue
  probe="${p%/Data/Scripts}"; probe="${probe#"$dir"/}"
  probe_tag=$(grep -oE '"\[[A-Za-z0-9_]+\] |Tag \{ get \{ return "[A-Za-z0-9_]+"' "$file" | head -1 | grep -oE '[A-Za-z0-9_]+' | tail -1)
  probe_folder=$(ls -1 "$p" | head -1)
  # inject when the probe sits in the mod's own script folder name
  if [ -n "$project" ]; then [ "$probe_folder" = "$(basename "${project%.csproj}")" ] || probe_mode=mod
  else [ -d "$dir/Data/Scripts/$probe_folder" ] || probe_mode=mod; fi
  break
done

tests=""
if [ -f "$dir/tools/validate.sh" ]; then tests="bash tools/validate.sh"
elif ls "$dir"/tests/*/*.csproj >/dev/null 2>&1 || ls "$dir"/*.slnx "$dir"/*.sln >/dev/null 2>&1; then tests="dotnet test"; fi

{
  echo "; setk.ini for $name, written by setk init $(date +%F). Paths are relative to this file."
  echo "; Every key is documented in $kit/README.md."
  echo "[mod]"
  echo "name = $name"
  if [ -n "$project" ]; then
    echo "project = $project              ; MDK2: setk live packs it to Mods/<project name>"
  else
    echo "folder = $name                  ; Mods/<folder>"
    echo "copy = Data Models Textures Audio metadata.mod modinfo.sbmi thumb.png thumb.jpg"
  fi
  if [ -n "$workshop" ]; then echo "workshop = $workshop            ; from ${sbmi#"$dir"/}"; else echo "; workshop = <published id>"; fi
  echo
  echo "[log]"
  echo "mine = $name                    ; regex for the mod's own log lines (setk live log)"
  echo "; errors = <regex for the mod's own error lines>"
  echo
  echo "[world]"
  echo "name = $(echo "$name" | tr -dc 'A-Za-z0-9')Live"
  echo "source = ToastyBugs             ; a save in your profile to copy the planet and player from"
  echo "; grids = tests/live/grids.py   ; the test grids (README: Grids)"
  echo "; set = TrashRemovalEnabled=false"
  echo
  echo "[mods]"
  echo "; extra = OtherMod=../OtherMod  ; local mods loaded beside this one"
  echo "; workshop = 1234567890         ; workshop dependencies (subscribed once)"
  echo
  if [ -n "$probe" ]; then
    echo "[probe]"
    echo "dir = $probe"
    echo "mode = $probe_mode                  ; inject: into the mod's script folder; mod: a mod of its own"
    echo "tag = ${probe_tag:-${name}Probe}"
    echo "timeout = 180"
  else
    echo "; [probe]                       ; setk live e2e needs one (README: Probes)"
    echo "; dir = tests/live/probe"
    echo "; mode = inject"
    echo "; tag = ${name}Probe"
  fi
  echo
  echo "[tests]"
  if [ -n "$tests" ]; then echo "command = $tests"; else echo "; command = dotnet test        ; what setk mutate runs"; fi
} > "$out"

echo "wrote $out"
[ -n "$project" ] && echo "  MDK2 project $project" || echo "  plain mod (no MDK2 project found)"
[ -n "$workshop" ] && echo "  workshop $workshop" || echo "  no workshop id (modinfo.sbmi not found)"
[ -n "$probe" ] && echo "  probe $probe ($probe_mode, tag ${probe_tag:-?})" || echo "  no probe found"
echo "next: setk lint && setk check"
