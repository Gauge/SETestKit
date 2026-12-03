#!/usr/bin/env bash
# setk decompile <Full.Type.Name> [assembly.dll]
#
# The decompiled C# of one game type, to see what the game really does (save order, script loading,
# storage paths, whitelists) instead of guessing. Without an assembly, the usual game assemblies are
# searched for the type. Output is cached in <kit>/out/decompiled/<Type>.cs and printed as its path.
# ilspycmd is installed into <kit>/.tools on first use (one NuGet download).
source "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/../lib/common.sh"

type="${1:-}"; [ -n "$type" ] || { sed -n '2,8p' "$0" | sed 's/^# \{0,1\}//'; exit 2; }
[ -f "$bin64/SpaceEngineers.exe" ] || die "no game at binarypath '$bin64'"
tools="$kit/.tools"; ilspy="$tools/ilspycmd"
if [ ! -x "$ilspy" ]; then
  echo "installing ilspycmd into $tools" >&2
  heavy dotnet tool install ilspycmd --tool-path "$tools" >/dev/null || die "could not install ilspycmd"
fi
out="$kit/out/decompiled"; mkdir -p "$out"
dest="$out/$type.cs"
[ -s "$dest" ] && { echo "$dest"; exit 0; }

# ilspycmd targets an older .NET; let it run on whatever runtime is installed
export DOTNET_ROLL_FORWARD=Major
try() { heavy "$ilspy" -t "$type" "$1" > "$dest.tmp" 2>/dev/null && grep -qE "(class|struct|interface|enum) " "$dest.tmp"; }
if [ -n "${2:-}" ]; then
  dll="$2"; [ -f "$dll" ] || dll="$bin64/$2"
  try "$dll" || die "$type not found in $dll"
else
  found=""
  for a in Sandbox.Game Sandbox.Common VRage.Game VRage SpaceEngineers.Game SpaceEngineers.ObjectBuilders VRage.Library VRage.Scripting VRage.Math VRage.Input VRage.Render VRage.Render11 Sandbox.Graphics VRage.Platform.Windows; do
    [ -f "$bin64/$a.dll" ] && try "$bin64/$a.dll" && { found=$a; break; }
  done
  [ -n "$found" ] || { rm -f "$dest.tmp"; die "$type not found in the usual game assemblies; name the dll"; }
  echo "found in $found.dll" >&2
fi
mv "$dest.tmp" "$dest"
echo "$dest"
