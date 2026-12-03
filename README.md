# SETestKit

One test kit for every Space Engineers mod in this folder, current or new. It came from the
harnesses GrappleHook, Thermodynamics and GridGarage each grew by themselves. What they shared now
lives here, driven by a small `setk.ini` in each mod.

| Layer | Command | What it catches | Needs |
|---|---|---|---|
| Definitions | `setk lint` | broken `.sbc` XML, duplicate ids, missing models/icons, scripts in the wrong place, descriptor subtypes that don't exist, unregistered ModStorage Guids, a renamed script folder | python3 |
| Compile | `setk check` | what the game's compiler rejects: C# 6, .NET 4.8, removed game API, whitelist violations (MDK01), in the mod and in its probe | dotnet, the game |
| Unit | the mod's `tests/` | logic, save and wire formats, server/client flows, using the real game assemblies with `FakeGame` | dotnet 9, the game |
| Mutation | `setk mutate` | tests that pass whether the code is right or wrong | the mod's tests |
| Live | `setk live e2e` | everything else: the real game, headless, with a scripted probe inside it | Linux, gamescope, Proton |

```
setk new "Blink Drive"        # a new MDK2 mod beside the kit, with all of the above wired up
cd ../BlinkDrive
bash tools/validate.sh        # build + offline tests
setk lint && setk check
setk live e2e                 # boots the game (waits while the machine is busy), runs the probe, stops
```

For an existing mod, `setk init` writes a `setk.ini` by guessing from the repository. Review it, then
run `setk lint` and `setk check`. Put `setk` on your PATH, e.g.
`ln -s ~/Content/git/SpaceEngineers/One/SETestKit/setk ~/.local/bin/setk`. `setk doctor` lists what
this machine has and what it is missing.

## This machine: `local.ini`

Where the game and its Mods folder are, in MDK2's format (not committed):

```ini
[mdk]
binarypath=/home/you/Steam/SteamLibrary/steamapps/common/SpaceEngineers/Bin64
output=/home/you/Steam/SteamLibrary/steamapps/compatdata/244850/pfx/drive_c/users/steamuser/AppData/Roaming/SpaceEngineers/Mods
```

Lookup order: `SETK_BIN64`/`SETK_MODS`, then the mod's `mdk.local.ini`, then the kit's `local.ini`.
The test props also accept `-p:GameBin=`, `SE_BIN64`/`SE_BIN` and the default Steam paths.

## A mod: `setk.ini`

The file lives at the mod's root, and every path in it is relative to that root. Each command finds
the nearest `setk.ini` above the working directory, or the one named by `SETK_CONFIG`.

```ini
[mod]
name = Grid Garage                 ; display name; also the default log filter
project = gridstorage.csproj       ; an MDK2 project; setk live packs it to Mods/<project name>
; folder = GridGarage              ; a plain (non-MDK) mod: Mods/<folder>, deployed by copying...
; copy = Data Models Textures metadata.mod   ; ...these (the default list covers the usual folders)
; scripts = Source                 ; where the .cs are (default: the project folder's Source/, or
; content = Content                ;  Data/Scripts); what ships at the mod root (default: Content/ or .)
workshop = 1893742731              ; the published id: LT_MOD=workshop, and lint's storage-folder check

[log]
mine = Grid Garage|NetworkAPI      ; regex: the mod's own log lines (setk live log)
errors = \[Grid Garage\].*rror     ; regex: lines that fail e2e, besides compile errors and exceptions

[world]
name = GarageLive                  ; the test world, created beside your saves and rebuilt by e2e
source = ToastyBugs                ; one of your saves; its planet and character are copied, never changed
grids = tests/live/grids.py        ; the test grids (below)
set = TrashRemovalEnabled=false, EnableSpectator=true      ; session settings
copy = Storage/<mod id>_<script folder>/settings.cfg=tests/live/settings.cfg   ; files placed in the world

[mods]
extra = MyAddon=examples/MyAddon   ; local mods loaded beside this one (name=path, comma separated)
workshop = 1965654081 2756894170   ; workshop dependencies (subscribe once; linked as Mods/LT.<id>)

[probe]
dir = tests/live/probe             ; holds Data/Scripts/<folder>/...
mode = inject                      ; inject: compiled into the mod (same script folder) and can read
                                   ;   its internals; mod: loaded as a mod of its own
tag = GarageProbe                  ; its log tag
timeout = 180                      ; seconds e2e waits for DONE

[tests]
command = bash tools/validate.sh   ; what setk mutate runs (from the mod root)
```

[`examples/gridgarage/setk.ini`](examples/gridgarage/setk.ini) is a complete, working example. It
drives the GridGarage repository from outside, without changing it, and passes the same live run
(34/34) as GridGarage's own harness.

## Offline tests: `testing/`

A mod's `tests/Directory.Build.props` imports `testing/SETestKit.props` (`setk new` sets this up).
A test project then gets:

- the game assemblies (net472, loaded on .NET 9; copied next to the tests),
- **SETestKit.Testing**:
  - `FakeGame`: `FakeGame.Server()`, `DedicatedServer()` or `Client()` installs fakes behind
    `MyAPIGateway` for Utilities (XML/binary serializers, world/local/global storage, notifications,
    `InvokeOnGameThread` → `Pump()`), Multiplayer (handlers, `Sent`, `Deliver`), Session, Entities
    (`World`), Parallel (`DeferBackground`/`RunBackground`) and Players. Anything not set up throws
    and names the member. Add members with `game.Utilities.On("Name", ...)`.
  - `Fake<T>`: the same for any other game interface (a block, a grid, a player).
  - `KnownDefect`: `[Fact, KnownDefect("R01", "what is wrong")]`. The test passes while the defect
    exists, so the suite stays green and the defect stays documented. Fixing the code makes the test
    fail, which tells you to flip it.
  - `ModPaths`: `ModRoot`, `ContentRoot`, `GameBin`, `GameContent`, and `FindAsset`, which matches
    names without regard to case, as the game does.
  - `FakeGame.ToBinary/FromBinary/ToXml/FromXml` (the game's own serializers), `ResetStatics`.
- `xUnit1013` as an error: a public method that lost its `[Fact]` would otherwise silently never run.

Link the mod's code in rather than copying it, so the tests run the code that ships:
`<Compile Include="$(SetkModRoot)Source/**/*.cs" LinkBase="Mod" />`. Tests that use `FakeGame`
swap static services, so the test assembly must not run tests in parallel:
`[assembly: CollectionBehavior(DisableTestParallelization = true)]`.

## Live tests: `live/`

`setk live` runs the real game in a headless gamescope through Proton. Nothing appears on the
desktop. The game runs at 960x540, 20 fps, lowest settings, niced and pinned, and your graphics
settings are restored on stop. Input goes in through XTEST (`live/xse.c`, built on first use).

| | |
|---|---|
| `up` / `down` / `reload` | deploy, build the world if missing, boot, load it / stop |
| `e2e` | fresh world + probe, boot, wait for DONE, stop. Exits 1 on any FAIL, a compile error, an exception, or no DONE. Saves the log and report to `out/setk/` |
| `errors`, `log`, `probe` | compile errors and exceptions, the mod's own lines, the probe's lines |
| `shot [name]`, `say <text>`, `key <chord>`, `click x y` | drive the running game; screenshots go to `out/setk/` |
| `world`, `deploy`, `status` | the individual steps |

`LT_MOD=workshop` loads the published copy instead of the local one, and `LT_MOD=none` loads no mod
(the control run). `LT_PROBE=1` adds the probe to `up`.

**Safety.** With Steam running, the game signs in as you, so `LastSession.sbl` is pointed at the test
world for the load and put back straight away. If any other world starts loading, the game is
stopped before it can save. Other mods are linked into Mods/, never copied over a real folder. Only
the mod's own folder is replaced on each deploy.

**Load gate.** `up`/`e2e` first wait until the 1-minute load average is under `SETK_MAX_LOAD`
(default 40), for up to `SETK_LOAD_WAIT` seconds (default 3600). `SETK_MAX_LOAD=0` skips the gate.
Every build runs with `nice` (`SETK_NICE`, default 10) on one node.

### Probes

A probe is the in-game test: a session component that logs one line per check, which setk reads back
from the game log. Subclass `probe/ProbeBase.cs`; setk deploys it beside the probe.

```csharp
[MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
public class Probe : ProbeBase
{
	protected override string Tag { get { return "GarageProbe"; } }     // = [probe] tag
	protected override void Schedule()
	{
		At(60, () => Require(Core.Instance != null, "the mod loaded"));  // stops the run if false
		At(120, () => Check(Core.Instance.Settings.MaxGridCount > 0, "settings loaded"));  // inject: internals
		At(600, () => { if (bug) Defect("R01", "known, does not fail the run"); });
	}
}
```

The log lines: `[Tag] PASS`, `FAIL`, `DEFECT <id>` (a known defect reproduced; it doesn't fail the
run), `INFO`, `READY <name>` (a moment worth a screenshot), and `DONE pass= fail= defect=`. Steps run
at simulation ticks (60 a second). A step that throws counts as a FAIL. `DONE` is logged after the
last step. Probes are C# 6 and whitelisted API only, and `setk check` compiles them the way the game
will. Probes written before the kit, such as GridGarage's, only need to log the same lines.

### Grids

`[world] grids` names a Python file with `grids(kit)`, which returns the test grids. Positions are in
the player's frame (+X right, +Y up, +Z back toward the player), counted in cells from a point 15 m
ahead and 3 m up. Entity ids come from a fixed seed, so every build gives the same world.

```python
def grids(kit):
    floor = [kit.block(kit.LARGE_ARMOUR, (x, 0, z)) for x in range(-2, 3) for z in range(-4, 1)]
    head = kit.block('LargeRotor', (0, 0, 0), xsi='MyObjectBuilder_MotorRotor', key='rotor')
    stator = kit.block('LargeStator', (0, 1, 0), xsi='MyObjectBuilder_MotorStator',
                       extra=lambda: '<TopBlockId>%d</TopBlockId>' % kit.id('rotor'))
    return [kit.grid('Rig', floor + [stator], kit.at(), static=True),
            kit.grid('Head', [head], kit.at((0, 2, 0)))]
```

`kit.block(subtype, min, xsi=, extra=, key=, forward=, up=)`, `kit.grid(name, blocks, at, static=,
size='Large'|'Small')`, `kit.at(cell, size, lift)`, `kit.offset(position, cells)`, `kit.id(key)`.
Give the probe's grids distinctive names and find them by `DisplayName`.

## The other tools

- `setk mutate <file> <find> <replace> [-- cmd]` changes the code, runs the tests, and always puts
  the code back. KILLED is good. SURVIVED means nothing tests that line. A mutant the compiler rejects
  is reported as such.
- `setk decompile <Type> [dll]` shows a game type's source (it installs ilspycmd into `.tools/` on
  first use; output is cached in `out/decompiled/`). Use it before trusting what a game API does.
- `setk workshop <id> [--full]` shows a Workshop item's title, tags, dependencies and description,
  through Steam's public API.
- `setk selftest [--quick] [--live]` runs the kit's own tests. `--live` also boots the game for an
  e2e on a scaffolded mod, then removes it.

## Conventions the kit assumes (and checks)

- **The script folder is permanent.** The game names each world's storage folder
  `<mod id>_<script folder>`, and for an MDK2 project the script folder is the project name. Rename
  it after publishing and every world forgets its settings. `setk lint` compares it with the
  published copy.
- **ModStorage keys must be registered.** A Guid used with `Entity.Storage` has to be listed by a
  `ModStorageComponent` definition, or the game doesn't save it. `setk lint` warns.
- **Scripts are C# 6 on .NET Framework 4.8, whitelisted.** `setk check` uses MDK2's analyzer, the
  same rules as the game.
- **Keep game-independent rules pure** (a `Rules` class), so the offline tests can cover them fully.
  Keep the probe for what only the game can show.

## Not here yet

Two things in individual mods could become kit features:

- Thermodynamics' **live command bridge** (`tools/live-game/bridge`): an RPC channel for driving the
  running game from the test script.
- GrappleHook's and Thermodynamics' **benchmark harnesses**, which compare against a frozen baseline
  copy of the code.

## Layout

```
setk                  the command
lib/common.sh         config, paths, load gate, niced builds
check/                check.sh (compile + whitelist), lint.py (definitions)
testing/              SETestKit.props, SETestKit.Testing (FakeGame, Fake<T>, KnownDefect, ModPaths)
live/                 lt (setk live), game.sh (the game driver), world.py, lowcfg.py, xse.c
probe/ProbeBase.cs    the probe base class
tools/                new, init, doctor, mutate, decompile, workshop
selftest/run.sh       the kit's tests
examples/gridgarage/  GridGarage driven by the kit
```
