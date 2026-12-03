#!/usr/bin/env bash
# setk selftest [--quick] [--live]: the kit's own tests.
#
#   always   every script parses; ini parsing; world.py builds a world from a synthetic save;
#            lint finds each planted mistake in a broken mod and nothing in a clean one
#   default  also: setk new scaffolds a mod into out/selftest, whose validate, lint and check pass;
#            init reads it back; check catches a whitelist violation; mutate kills a mutant
#   --quick  skip the scaffold (no dotnet builds)
#   --live   also: setk live e2e on the scaffold (boots the game; waits for the load gate), then
#            removes the scaffold's Mods folder and test world
# Exit 1 on any failure. Heavy steps run niced on one build node.
set -uo pipefail
kit="$(cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/.." && pwd)"
setk="$kit/setk"
quick=0; live=0
for a in "$@"; do case "$a" in --quick) quick=1 ;; --live) live=1 ;; *) sed -n '2,11p' "$0" | sed 's/^# \{0,1\}//'; exit 2 ;; esac; done
work="$kit/out/selftest"; rm -rf "$work"; mkdir -p "$work"
pass=0; fail=0
ok() { pass=$((pass + 1)); echo "  PASS $1"; }
bad() { fail=$((fail + 1)); echo "  FAIL $1"; [ -n "${2:-}" ] && sed 's/^/       /' <<< "$2" | head -15; }
expect() { local what="$1"; shift; local out; if out=$("$@" 2>&1); then ok "$what"; else bad "$what" "$out"; fi; }
expect_fail() { local what="$1"; shift; local out; if out=$("$@" 2>&1); then bad "$what (expected a failure)" "$out"; else ok "$what"; fi; }
contains() { grep -qF -- "$2" <<< "$1"; }

echo "scripts parse"
for f in "$setk" "$kit"/lib/*.sh "$kit"/live/lt "$kit"/live/game.sh "$kit"/tools/*.sh "$kit"/check/*.sh "$kit"/selftest/*.sh; do
  expect "bash -n ${f#"$kit"/}" bash -n "$f"
done
for f in "$kit"/live/*.py "$kit"/check/*.py "$kit"/tools/*.py; do
  expect "python ${f#"$kit"/}" python3 -I -c 'import ast, sys; ast.parse(open(sys.argv[1]).read())' "$f"
done

echo "ini parsing"
cat > "$work/t.ini" <<'EOF'
; comment
[mod]
name = Grid Garage        ; trailing comment
project=gridstorage.csproj
[world]
set = A=1, B = two
name =
EOF
ini() { (source "$kit/lib/common.sh"; ini_get "$work/t.ini" "$1" "$2"); }
[ "$(ini mod name)" = "Grid Garage" ] && ok "value with a trailing comment" || bad "value with a trailing comment" "$(ini mod name)"
[ "$(ini mod project)" = gridstorage.csproj ] && ok "no spaces around =" || bad "no spaces around =" "$(ini mod project)"
[ "$(ini world set)" = "A=1, B = two" ] && ok "a value containing =" || bad "a value containing =" "$(ini world set)"
[ -z "$(ini world name)" ] && [ -z "$(ini mod missing)" ] && ok "empty and missing keys" || bad "empty and missing keys"
[ "$(cd "$work" && SETK_CONFIG="$work/t.ini" bash -c 'source "'"$kit"'/lib/common.sh"; cfg world name Fallback')" = Fallback ] \
  && ok "cfg falls back to the default" || bad "cfg falls back to the default"

echo "world.py"
src="$work/save/Source"; mkdir -p "$src"
cat > "$src/SANDBOX_0_0_0_.sbs" <<'EOF'
<MyObjectBuilder_Sector xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <SectorObjects>
    <MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_CubeGrid"><DisplayName>PlayerShip</DisplayName></MyObjectBuilder_EntityBase>
    <MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_Character">
      <PositionAndOrientation><Position x="100" y="200" z="300" /><Forward x="0" y="0" z="-1" /><Up x="0" y="1" z="0" /><Orientation><X>0</X><Y>0</Y><Z>0</Z><W>1</W></Orientation></PositionAndOrientation>
    </MyObjectBuilder_EntityBase>
  </SectorObjects>
</MyObjectBuilder_Sector>
EOF
for f in Sandbox.sbc Sandbox_config.sbc; do
  printf '<MyObjectBuilder_Checkpoint>\n  <SessionName>Old</SessionName>\n  <Settings>\n    <EnableSpectator>false</EnableSpectator>\n  </Settings>\n  <Mods />\n</MyObjectBuilder_Checkpoint>\n' > "$src/$f"
done
echo planet > "$src/planet.vx2"; echo '{"a":1}' > "$work/cfg.json"
cat > "$work/grids.py" <<'EOF'
def grids(kit):
    a = kit.grid('Rig', [kit.block(kit.LARGE_ARMOUR, (0, 0, 0)), kit.block('LargeRotor', (1, 0, 0), xsi='MyObjectBuilder_MotorRotor', key='r')], kit.at(), static=True)
    b = kit.grid('Ship', [kit.block('LargeStator', (0, 0, 0), extra=lambda: '<TopBlockId>%d</TopBlockId>' % kit.id('r'))], kit.at((0, 2, 0)), size='Small')
    return [a, b]
EOF
build() { python3 -I "$kit/live/world.py" build --src "$src" --dst "$1" --mods ModA,LT.123 --grids "$work/grids.py" \
  --set TrashRemovalEnabled=false --set EnableSpectator=true --copy "Storage/x/cfg.json=$work/cfg.json"; }
out=$(build "$work/save/World" 2>&1) && ok "builds" || bad "builds" "$out"
w="$work/save/World"
s=$(cat "$w/SANDBOX_0_0_0_.sbs" 2>/dev/null); c=$(cat "$w/Sandbox.sbc" 2>/dev/null)
contains "$s" PlayerShip && bad "drops the save's grids" || ok "drops the save's grids"
contains "$s" "<DisplayName>Rig</DisplayName>" && contains "$s" "<GridSizeEnum>Small</GridSizeEnum>" && ok "adds the test grids" || bad "adds the test grids"
rotor=$(grep -oE '<SubtypeName>LargeRotor</SubtypeName>[^<]*<EntityId>[0-9]+' <<< "$(tr -d '\n' < "$w/SANDBOX_0_0_0_.sbs")" | grep -oE '[0-9]+$')
contains "$s" "<TopBlockId>$rotor</TopBlockId>" && [ -n "$rotor" ] && ok "kit.id(key) links blocks across grids" || bad "kit.id(key) links blocks across grids"
contains "$s" '<Position x="100.0" y="203.0" z="285.0" />' && ok "places grids 15 m ahead, 3 m up" || bad "places grids 15 m ahead, 3 m up" "$(grep -o '<Position[^>]*>' <<< "$s")"
contains "$c" "<Name>ModA</Name>" && contains "$c" "<Name>LT.123</Name>" && ok "loads exactly --mods" || bad "loads exactly --mods"
contains "$c" "<SessionName>World</SessionName>" && contains "$c" "<EnableSpectator>true</EnableSpectator>" && ok "sets existing settings" || bad "sets existing settings"
contains "$c" "<TrashRemovalEnabled>false</TrashRemovalEnabled>" && contains "$c" "<AutoSaveInMinutes>0</AutoSaveInMinutes>" && ok "adds missing settings" || bad "adds missing settings"
[ -f "$w/planet.vx2" ] && [ -f "$w/Storage/x/cfg.json" ] && ok "copies the planet and --copy files" || bad "copies the planet and --copy files"
build "$work/save/Again" >/dev/null 2>&1
cmp -s "$w/SANDBOX_0_0_0_.sbs" "$work/save/Again/SANDBOX_0_0_0_.sbs" && ok "the same world every build (fixed seed)" || bad "the same world every build (fixed seed)"

echo "lint"
m="$work/broken"; mkdir -p "$m/Data/Scripts/Broken" "$m/Models"
cat > "$m/setk.ini" <<'EOF'
[mod]
name = Broken
folder = Broken
EOF
cat > "$m/Data/Blocks.sbc" <<'EOF'
<?xml version="1.0"?>
<Definitions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <CubeBlocks>
    <Definition xsi:type="MyObjectBuilder_UpgradeModuleDefinition">
      <Id><TypeId>UpgradeModule</TypeId><SubtypeId>Box</SubtypeId></Id>
      <CubeSize>Large</CubeSize><BlockPairName>Box</BlockPairName>
      <Model>Models\box.mwm</Model>
      <Icon>Textures\GUI\Icons\Cubes\nothing_here.dds</Icon>
    </Definition>
    <Definition>
      <Id><TypeId>MyObjectBuilder_UpgradeModule</TypeId><SubtypeId>Box</SubtypeId></Id>
      <CubeSize>Large</CubeSize><BlockPairName>Crate</BlockPairName>
      <Model>Models\BOX.mwm</Model>
    </Definition>
    <Definition>
      <Id><TypeId>UpgradeModule</TypeId><SubtypeId>Crate</SubtypeId></Id>
      <CubeSize>Large</CubeSize><BlockPairName>Crate</BlockPairName>
      <BuildProgressModels><Model BuildPercentUpperBound="1.0" File="Models\gone.mwm" /></BuildProgressModels>
    </Definition>
  </CubeBlocks>
  <EntityContainers>
    <Container><Id><TypeId>UpgradeModule</TypeId><SubtypeId>Box</SubtypeId></Id></Container>
  </EntityContainers>
</Definitions>
EOF
echo '<Definitions><Bad xsi:type="X"></Bad></Definitions>' > "$m/Data/Unbound.sbc"
echo mwm > "$m/Models/box.mwm"
echo 'class Loose {}' > "$m/Data/Scripts/Loose.cs"
echo 'class Stray {}' > "$m/Data/Stray.cs"
cat > "$m/Data/Scripts/Broken/Comp.cs" <<'EOF'
[MyEntityComponentDescriptor(typeof(MyObjectBuilder_UpgradeModule), false, "Box", "NoSuchBlock")]
public class Comp { static readonly Guid Key = new Guid("0f8a7c55-1111-2222-3333-444455556666"); void Save() { Entity.Storage[Key] = "x"; } }
EOF
out=$(cd "$m" && python3 -I "$kit/check/lint.py" --no-game 2>&1); code=$?
[ "$code" = 1 ] && ok "fails the broken mod" || bad "fails the broken mod (exit $code)" "$out"
for want in "Unbound.sbc: not well-formed" "Definition UpgradeModule/Box is also in" "both have BlockPairName Crate" "nothing_here.dds is not in" \
            "gone.mwm is not in" "Data/Scripts/Loose.cs: directly in Data/Scripts" "Data/Stray.cs: outside Data/Scripts" \
            'subtype "NoSuchBlock"' "Guid 0f8a7c55-1111-2222-3333-444455556666" "no metadata.mod"; do
  contains "$out" "$want" && ok "finds: $want" || bad "finds: $want" "$out"
done
contains "$out" 'subtype "Box"' && bad "a defined subtype is not reported" || ok "a defined subtype is not reported"
contains "$out" "BOX.mwm" && bad "asset paths ignore case, as the game does" || ok "asset paths ignore case, as the game does"
contains "$out" "Container UpgradeModule/Box" && bad "a block and its entity container may share an id" || ok "a block and its entity container may share an id"
n=$(grep -c '^ERROR' <<< "$out"); [ "$n" = 7 ] && ok "exactly the 7 planted errors" || bad "exactly the 7 planted errors (got $n)" "$out"

if [ "$quick" = 0 ]; then
  echo "scaffold (setk new) — builds run niced"
  mod="$work/SetkSelftest"
  expect "new" bash "$kit/tools/new.sh" "Setk Selftest" --dir "$work"
  expect "validate (build + offline tests)" bash "$mod/tools/validate.sh"
  expect "lint" bash -c "cd '$mod' && '$setk' lint"
  expect "check" bash -c "cd '$mod' && '$setk' check"
  out=$(cd "$mod" && mv setk.ini setk.ini.new && bash "$kit/tools/init.sh" . 2>&1; diff <(grep -E '^(project|tag|dir|mode) ' setk.ini.new) <(grep -E '^(project|tag|dir|mode) ' setk.ini | sed 's/ *;.*//'); r=$?; mv -f setk.ini.new setk.ini; exit $r)
  [ $? = 0 ] && ok "init reads the scaffold back" || bad "init reads the scaffold back" "$out"
  probe="$mod/tests/live/probe/Data/Scripts/SetkSelftest/SetkSelftestProbe/Probe.cs"
  cp "$probe" "$work/probe.orig"
  sed -i 's|Ready("rig");|Ready("rig"); System.IO.File.Exists("x");|' "$probe"
  out=$(cd "$mod" && "$setk" check 2>&1); code=$?
  cp "$work/probe.orig" "$probe"
  [ "$code" = 1 ] && contains "$out" "MDK01" && ok "check catches a whitelist violation in the probe" || bad "check catches a whitelist violation in the probe" "$out"
  out=$(cd "$mod" && "$setk" mutate Source/Rules.cs '"host"' '"hots"' 2>&1)
  contains "$out" "KILLED: the tests failed" && ok "mutate: the tests kill a mutant" || bad "mutate: the tests kill a mutant" "$out"
  grep -q '"host"' "$mod/Source/Rules.cs" && ok "mutate puts the file back" || bad "mutate puts the file back"
  out=$(cd "$mod" && "$setk" mutate Source/Rules.cs 'return isDedicated' 'return false && isDedicated' 2>&1)
  contains "$out" "KILLED" && ok "mutate: a second mutant killed" || bad "mutate: a second mutant killed" "$out"

  if [ "$live" = 1 ]; then
    echo "live (setk live e2e on the scaffold)"
    out=$(cd "$mod" && "$setk" live e2e 2>&1); code=$?
    echo "$out" | sed 's/^/       /'
    [ "$code" = 0 ] && contains "$out" "E2E PASSED" && ok "e2e passes" || bad "e2e passes"
    contains "$out" "PASS the session component loaded" && ok "the probe ran inside the mod" || bad "the probe ran inside the mod"
    # leave nothing behind in the game's folders
    (cd "$mod" && source "$kit/lib/common.sh" && source "$kit/live/game.sh" && {
      [ -d "$mods/SetkSelftest" ] && [ ! -L "$mods/SetkSelftest" ] && rm -rf "${mods:?}/SetkSelftest"
      for d in "$roaming"/Saves/*/SetkSelftestLive; do [ -d "$d" ] && rm -rf "$d"; done; true; })
  fi
fi

echo
echo "selftest: $pass passed, $fail failed"
[ "$fail" = 0 ]
