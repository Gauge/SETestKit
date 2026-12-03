#!/usr/bin/env bash
# setk new <Name> [--folder <script folder>] [--dir <parent>] [--no-git]
#
# A new MDK2 mod, ready for every setk command, in <parent>/<Name> (default: beside this kit):
#
#   <folder>.csproj, mdk.ini      the mod (MDK2); the project name is the script folder, which names
#                                 every world's storage folder: never rename it after publishing
#   mdk.local.ini                 this machine's game and Mods folder (from the kit's local.ini; not committed)
#   Source/                       a session component and a pure rules class
#   Content/metadata.mod          everything in Content/ ships at the mod root
#   tests/<Name>.Tests            xunit on .NET 9 over the real game assemblies, with SETestKit.Testing
#   tests/live/                   the in-game probe and the test world's grids, for setk live e2e
#   tools/validate.sh             build and test, niced
#   setk.ini, README.md, .gitignore, <Name>.slnx, and a fresh git repository
set -euo pipefail
kit="$(cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/.." && pwd)"
usage() { sed -n '2,3p' "$0" | sed 's/^# //' >&2; exit 2; }

name=""; folder=""; parent="$(dirname "$kit")"; git=1
while [ $# -gt 0 ]; do
  case "$1" in
    --folder) folder="${2:?}"; shift 2 ;;
    --dir) parent="${2:?}"; shift 2 ;;
    --no-git) git=0; shift ;;
    -h|--help) usage ;;
    -*) usage ;;
    *) [ -z "$name" ] || usage; name="$1"; shift ;;
  esac
done
[ -n "$name" ] || usage
# Pascal: "Blink drive" -> BlinkDrive, for the folder, namespace and test project
pascal=$(echo "$name" | sed -E 's/[^A-Za-z0-9]+/ /g' | awk '{ for (i = 1; i <= NF; i++) printf "%s", toupper(substr($i,1,1)) substr($i,2) }')
[[ "$pascal" =~ ^[A-Za-z][A-Za-z0-9]*$ ]] || { echo "setk: '$name' needs to start with a letter" >&2; exit 2; }
folder="${folder:-$pascal}"
[[ "$folder" =~ ^[A-Za-z][A-Za-z0-9_]*$ ]] || { echo "setk: --folder must be letters, digits and _" >&2; exit 2; }
mkdir -p "$parent"; parent=$(cd "$parent" && pwd)
dir="$parent/$pascal"
[ -e "$dir" ] && { echo "setk: $dir already exists" >&2; exit 2; }

# beside the kit: a relative path, so the pair can move together; elsewhere: absolute
if [ "$parent" = "$(dirname "$kit")" ]; then kitrel=$(realpath -m --relative-to="$dir/tests" "$kit"); else kitrel="$kit"; fi
binpath=$(awk -F= '/^[ \t]*binarypath/ { sub(/^[ \t]+/, "", $2); print $2 }' "$kit/local.ini" 2>/dev/null | head -1)
outpath=$(awk -F= '/^[ \t]*output/ { sub(/^[ \t]+/, "", $2); print $2 }' "$kit/local.ini" 2>/dev/null | head -1)

mkdir -p "$dir"/{Source,Content,tools,"tests/$pascal.Tests","tests/live/probe/Data/Scripts/$folder/${pascal}Probe"}
w() { cat > "$dir/$1"; }

w "$folder.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <!--
    $name, as an MDK2 project. Space Engineers compiles the scripts itself at world load; the
    assembly this builds is never shipped. Building it compiles Source/ against the installed game,
    checks every call against the game's script whitelist (MDK01), and packs the mod into the
    game's Mods folder (output in mdk.local.ini) unless -p:MdkBuildConfiguration=NoPackage.

    The project name is the mod's script folder (Data/Scripts/$folder). The game names each world's
    storage folder after it (<mod id>_$folder), so renaming the project after publishing makes the
    mod forget every world's saved settings. setk lint checks it against the published copy.
  -->
  <PropertyGroup>
    <TargetFramework>net48</TargetFramework>
    <RootNamespace>$pascal</RootNamespace>
    <LangVersion>6</LangVersion>
    <Platforms>x64</Platforms>
    <GenerateAssemblyInfo>false</GenerateAssemblyInfo>
    <GenerateTargetFrameworkAttribute>false</GenerateTargetFrameworkAttribute>
    <GenerateNeutralResourcesLanguageAttribute>false</GenerateNeutralResourcesLanguageAttribute>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <EnableDefaultNoneItems>false</EnableDefaultNoneItems>
    <NuGetAudit>false</NuGetAudit>
    <MdkInteractive>no</MdkInteractive>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Source/**/*.cs" />
    <AdditionalFiles Include="Content/**/*" />
    <PackageReference Include="Mal.Mdk2.ModAnalyzers" Version="2.1.16" PrivateAssets="all" />
    <PackageReference Include="Mal.Mdk2.ModPackager" Version="2.2.11" PrivateAssets="all" />
    <PackageReference Include="Mal.Mdk2.References" Version="2.2.9" PrivateAssets="all" />
    <PackageReference Include="Microsoft.NETFramework.ReferenceAssemblies" Version="1.0.3" PrivateAssets="all" />
  </ItemGroup>
</Project>
EOF

w mdk.ini <<'EOF'
; Shared MDK2 mod configuration. Machine-specific paths belong in mdk.local.ini (not committed):
;   [mdk]
;   binarypath=<SpaceEngineers/Bin64>
;   output=<the game's Mods folder>
[mdk]
type=mod
trace=off
ignores=obj/**/*,bin/**/*,out/**/*,tests/**/*,tools/**/*,docs/**/*,.git/**/*,**/*.ini,MDK/**/*,**/*.debug.cs
donotclean=metadata.mod,modinfo.sbmi
EOF

w mdk.local.ini <<EOF
; This machine only (not committed). MDK2, the tests and setk all read it.
[mdk]
binarypath=${binpath:-<SpaceEngineers/Bin64>}
output=${outpath:-<SpaceEngineers Mods folder>}
EOF

w .gitignore <<'EOF'
bin/
obj/
out/
mdk.local.ini
*.user
.vs/
__pycache__/
EOF

w setk.ini <<EOF
; setk.ini: what $name is, for SETestKit ($kit, see its README.md).
[mod]
name = $name
project = $folder.csproj

[log]
mine = \\[$name\\]
errors = \\[$name\\].*(rror|xception)

[world]
name = ${pascal}Live
source = ToastyBugs             ; a save in your profile: its planet and player are copied
grids = tests/live/grids.py
set = TrashRemovalEnabled=false

[mods]
; extra = OtherMod=../OtherMod
; workshop = 1234567890

[probe]
dir = tests/live/probe
mode = inject
tag = ${pascal}Probe
timeout = 120

[tests]
command = bash tools/validate.sh
EOF

w "Source/${pascal}Session.cs" <<EOF
using Sandbox.ModAPI;
using VRage.Game.Components;
using VRage.Utils;

namespace $pascal
{
	/// <summary>The mod's entry point: one per world, on every machine.</summary>
	[MySessionComponentDescriptor(MyUpdateOrder.NoUpdate)]
	public class ${pascal}Session : MySessionComponentBase
	{
		public static ${pascal}Session Instance { get; private set; }
		public bool Started { get; private set; }

		public override void LoadData()
		{
			Instance = this;
			Started = true;
			MyLog.Default.WriteLineAndConsole("[$name] loaded on the " + Rules.Role(MyAPIGateway.Session.IsServer, MyAPIGateway.Utilities.IsDedicated));
		}

		protected override void UnloadData()
		{
			Instance = null;
		}
	}
}
EOF

w Source/Rules.cs <<EOF
namespace $pascal
{
	/// <summary>
	/// Decisions that need no game: keep them here, pure, so the offline tests can cover them all.
	/// </summary>
	public static class Rules
	{
		public static string Role(bool isServer, bool isDedicated)
		{
			return isDedicated ? "dedicated server" : isServer ? "host" : "client";
		}
	}
}
EOF

w Content/metadata.mod <<'EOF'
<?xml version="1.0"?>
<ModMetadata xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <ModVersion>1.0</ModVersion>
</ModMetadata>
EOF

w tests/Directory.Build.props <<EOF
<Project>
  <!-- SETestKit finds the game, references its assemblies and links the kit's test library. -->
  <Import Project="$( [ "${kitrel:0:1}" = / ] || echo '$(MSBuildThisFileDirectory)')$kitrel/testing/SETestKit.props" />
</Project>
EOF

w "tests/$pascal.Tests/$pascal.Tests.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <!--
    Offline tests: the mod's own scripts compiled in (linked, never copied) on .NET 9 against the
    real game assemblies. MyAPIGateway's services come from SETestKit.Testing's FakeGame.
  -->
  <PropertyGroup>
    <TargetFramework>net9.0</TargetFramework>
    <LangVersion>latest</LangVersion>
    <IsTestProject>true</IsTestProject>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.14.1" />
    <PackageReference Include="xunit" Version="2.9.3" />
    <PackageReference Include="xunit.runner.visualstudio" Version="3.1.4" />
  </ItemGroup>
  <ItemGroup>
    <Compile Include="$(SetkModRoot)Source/**/*.cs" LinkBase="Mod" />
  </ItemGroup>
</Project>
EOF

w "tests/$pascal.Tests/SmokeTests.cs" <<EOF
using System.IO;
using SETestKit.Testing;

// FakeGame swaps the game's static services: tests in this assembly must not run in parallel.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace $pascal.Tests
{
    public class SmokeTests
    {
        [Theory]
        [InlineData(true, true, "dedicated server")]
        [InlineData(true, false, "host")]
        [InlineData(false, false, "client")]
        public void Rules_name_the_machine_role(bool isServer, bool isDedicated, string role)
        {
            Assert.Equal(role, Rules.Role(isServer, isDedicated));
        }

        [Fact]
        public void The_session_component_loads_on_a_dedicated_server()
        {
            using var game = FakeGame.DedicatedServer();
            var session = new ${pascal}Session();
            session.LoadData();
            Assert.True(session.Started);
            Assert.Same(session, ${pascal}Session.Instance);
        }

        [Fact]
        public void The_mod_ships_its_metadata()
        {
            Assert.True(File.Exists(ModPaths.Content("metadata.mod")));
        }
    }
}
EOF

w "$pascal.slnx" <<EOF
<Solution>
  <Project Path="$folder.csproj" />
  <Project Path="tests/$pascal.Tests/$pascal.Tests.csproj" />
</Solution>
EOF

w tools/validate.sh <<EOF
#!/usr/bin/env bash
# Offline validation: build the mod (compiled against the game, checked against its script
# whitelist, not packed) and the tests, then run the tests. Niced, one build node.
#   bash tools/validate.sh [--build-only]
set -euo pipefail
cd "\$(dirname "\${BASH_SOURCE[0]}")/.."
run() { nice -n "\${VALIDATE_NICE:-10}" "\$@"; }
run dotnet build $pascal.slnx -m:1 -nr:false -v quiet -clp:NoSummary -p:MdkBuildConfiguration=NoPackage
[ "\${1:-}" = --build-only ] && exit 0
run dotnet test tests/$pascal.Tests --no-build -v quiet --results-directory out/validation
EOF
chmod +x "$dir/tools/validate.sh"

w "tests/live/probe/Data/Scripts/$folder/${pascal}Probe/Probe.cs" <<EOF
using System.Collections.Generic;
using Sandbox.ModAPI;
using SETestKit.Probe;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.ModAPI;

namespace $pascal.LiveTest
{
	/// <summary>
	/// The in-game test (setk live e2e). Deployed into the mod's own script folder (setk.ini
	/// [probe] mode=inject), so it can read the mod's internals; never shipped. Steps run at
	/// simulation ticks (60 a second); see SETestKit's probe/ProbeBase.cs.
	/// </summary>
	[MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
	public class Probe : ProbeBase
	{
		protected override string Tag { get { return "${pascal}Probe"; } }

		protected override void Schedule()
		{
			At(60, () => Require(${pascal}Session.Instance != null && ${pascal}Session.Instance.Started, "the session component loaded"));
			At(120, () =>
			{
				var found = new HashSet<IMyEntity>();
				MyAPIGateway.Entities.GetEntities(found, e => e is IMyCubeGrid && e.DisplayName == "TestRig");
				Check(found.Count == 1, "the test world has its TestRig grid (tests/live/grids.py)");
				Ready("rig");
			});
		}
	}
}
EOF

w tests/live/grids.py <<'EOF'
"""The test world's grids (setk.ini [world] grids). Positions count cells from a point 15 m in
front of the player and 3 m up: +X right, +Y up, +Z back toward the player. See SETestKit's
live/world.py (class Kit) for kit.block and kit.grid."""


def grids(kit):
    floor = [kit.block(kit.LARGE_ARMOUR, (x, 0, z)) for x in range(-2, 3) for z in range(-4, 1)]
    return [kit.grid('TestRig', floor, kit.at((0, 0, 0)), static=True)]
EOF

w README.md <<EOF
# $name

A Space Engineers mod (MDK2 project \`$folder.csproj\`), tested with [SETestKit]($kit/README.md).

| | |
|---|---|
| \`bash tools/validate.sh\` | build against the game, check the script whitelist, run the offline tests |
| \`setk lint\` | definitions: XML, duplicate ids, missing models and icons, script placement |
| \`setk check\` | the scripts and the probe compiled as the game compiles them |
| \`setk live e2e\` | the real game, headless: build the test world, load the mod and probe, report |
| \`dotnet build $folder.csproj\` | pack the mod into the game's Mods folder (\`output\` in mdk.local.ini) |

- \`Source/\` is the mod's code, \`Content/\` everything else it ships (Data/, Models/, Textures/, metadata.mod).
- Keep the project named \`$folder\`: the name is the script folder, and the game names every world's
  storage folder after it.
- \`mdk.local.ini\` is this machine's game path and Mods folder; it is not committed.
EOF

if [ "$git" = 1 ] && command -v git >/dev/null; then git -C "$dir" init -q -b main; fi
echo "created $dir"
echo "  next: cd $dir && bash tools/validate.sh && setk lint && setk check"
