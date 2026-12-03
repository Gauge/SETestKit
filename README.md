# SETestKit

One test kit for every Space Engineers mod in this folder, current or new. It came from the
harnesses GrappleHook, Thermodynamics and GridGarage each grew by themselves. What they shared now
lives here, driven by a small `setk.ini` in each mod. Linux and Windows run the same code and commands.
`setk guide` is the one-page version of this file; `ROADMAP.md` says what it covers.

| Layer | Command | What it catches | Needs |
|---|---|---|---|
| Definitions | `setk lint` | broken `.sbc` XML, duplicate ids, missing models/icons, scripts in the wrong place, descriptor subtypes that don't exist, unregistered ModStorage Guids, a renamed script folder | python3 |
| Compile | `setk check` | what the game's compiler rejects: C# 6, .NET 4.8, removed game API, whitelist violations (MDK01), in the mod and in its probe | dotnet, the game |
| Unit | the mod's `tests/` | logic, save and wire formats, server/client flows, using the real game assemblies with `FakeGame` | dotnet 9, the game |
| Mutation | `setk mutate` | tests that pass whether the code is right or wrong | the mod's tests |
| Scenarios | `setk live test` | behaviour in the real game, written as text files of `setk do` commands | the game |
| Live | `setk live e2e` | everything else: the real game, headless, with a scripted probe inside it | the game, Steam; on Linux also gamescope, Proton |

```
setk new "Blink Drive"        # a new MDK2 mod beside the kit, with all of the above wired up
cd ../BlinkDrive
setk test                     # build + offline tests
setk lint
setk check
setk live e2e                 # boots the game (waits while the machine is busy), runs the probe, stops
```

For an existing mod, `setk init` writes a `setk.ini` by guessing from the repository. Review it, then
run `setk lint` and `setk check`.

## Install

Both systems need Python 3.8+ and the .NET SDK 9+. Then run `setk doctor`: it lists what this machine has
and what is missing, and writes `local.ini` when Steam knows where the game is.

- **Linux:** `ln -s <this folder>/setk ~/.local/bin/setk`
- **Windows:** add this folder to PATH; `setk` then runs `setk.cmd` in cmd and PowerShell. Install Git for
  Windows if a mod's test command is a bash script.

## This machine: `local.ini`

Where the game and its Mods folder are, in MDK2's format (not committed). On Windows the Mods folder is
`%AppData%\SpaceEngineers\Mods`. On Linux:

```ini
[mdk]
binarypath=/home/you/Steam/SteamLibrary/steamapps/common/SpaceEngineers/Bin64
output=/home/you/Steam/SteamLibrary/steamapps/compatdata/244850/pfx/drive_c/users/steamuser/AppData/Roaming/SpaceEngineers/Mods
```

Lookup order: `SETK_BIN64`/`SETK_MODS`, the mod's `mdk.local.ini`, the kit's `local.ini`,
then Steam's own library list.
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
command = python tools/validate.py ; what setk test and setk mutate run (from the mod root)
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
  - `FakeNetwork`: a server and its players in one test, for multiplayer. Each runs its own copy of the mod, so
    statics are separate, and messages follow the game's rules: who receives them, and who they seem to come from.
    Multiplayer is tested this way only, never with a real server. It does not fake the game's own syncing of
    blocks and grids.
    `var player = net.Join(); player.Do(() => Core.Ask()); net.Deliver(); net.Server.Get(() => Core.Asked)`
  - `Cost`: fails a test when mod code became slower. `Cost.Check("a tick with 100 garages", () => core.Tick())`
    records the cost in `tests/costs.json` the first time (commit it) and fails when it grows by more than 3%.
    It counts instructions, so a busy machine does not change the result. Accept a new cost: `SETK_ACCEPT=1`.
    On Windows it measures time instead, and only a quarter more fails.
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

## Live tests: `setk live`

`setk live` runs the real game at 960x540 with the lowest settings, low priority and 8 CPU cores, and
restores your graphics settings on stop. `LIVE_LOW=0` leaves the settings alone.

| | Linux | Windows |
|---|---|---|
| Where it runs | headless gamescope; nothing appears on the desktop | a small window behind yours |
| Clicks, keys | sent to gamescope only | the window comes forward for a moment, then your window and cursor go back |
| Screenshots | read from gamescope | the game's own F4 |
| Sound | a silent output | game volume 0 |
| Frame rate | 20 (`LIVE_FPS`) | the monitor's |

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
stopped before it can save. `down` never stops a game you started yourself. Other mods are linked into Mods/, never copied over a real folder. Only
the mod's own folder is replaced on each deploy.

**Load gate.** At its default low settings the game runs at the lowest priority on 8 cores, so it starts however
busy the machine is. A full-size game (`LIVE_LOW=0`), or any run with `SETK_MAX_LOAD` set, first waits until the
1-minute load average is under `SETK_MAX_LOAD` (default 40), for up to `SETK_LOAD_WAIT` seconds (default 3600).
Windows has no load average, so setk measures the same thing, running plus waiting threads, for 3
seconds. Every build runs at low priority (`SETK_NICE`, default 10) on one node.

### Control: `setk do`

`setk live up` adds a small bridge mod (`bridge/`) to the test world, and `setk do` sends it commands: build,
change, operate and check anything in the running game, about a quarter of a second each.

```
setk do "build a LargeBlockBatteryBlock; until a/Battery working=true; expect a/Battery charge>90"
```

For menus, displays and hand tools, `key`, `click` and `type` use the keyboard and mouse, `shot` takes a screenshot
and `looks` checks that the screen, or a part of it, still looks as it did. The first time, `looks` keeps the picture
in `tests/live/scenarios/looks/`: check it, and commit it.

`setk do help` lists the targets, values and commands. The list is read from the bridge's source, so it is always
current. The bridge never stays in the Mods folder. `setk live reload` loads changed code into the running game in
about 9 seconds.

### Scenarios: `setk live test`

Each `tests/live/scenarios/*.txt` is a list of those commands, one per line. They all run in one game session, and
only failures are printed. `save` and `reload` test that data survives. The kit's own scenarios, which check the
commands against the plain game, are in `tests/features`.

### A mod's own commands

Classes in `tests/live/commands/*.cs` add values and commands that use the mod's internals, and work everywhere the
kit's own do: `expect base/Garage stored=3 within=5`. They are compiled into the mod when the test game starts and
removed when it stops. `probe/ModCommands.cs` explains them, and `examples/gridgarage` has an example.

### Probes

For code that runs every tick.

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

## What has been tested where

Linux: everything. Windows: nothing newer than `setk live e2e` has run there (`setk do`, scenarios, the screen
commands, `Cost`). Before that, Windows Python under Wine ran the offline selftest, and drove the real game in
Proton through a full `e2e` with clicks, chat and a screenshot. Not run on Windows yet: anything using
`dotnet` (`check`, `test`, packing an MDK2 mod), bringing your own window back after a click, and a real
Windows desktop in general. Start there with `setk doctor`, then `setk selftest`, then
`setk selftest --live`.

## Layout

```
setk, setk.cmd        the command (Linux, Windows)
bridge/               the mod that runs setk do's commands in the game (bridge/README.md)
tests/features/       the kit's own scenarios
docs/research/        each game feature: how a test reaches it
setkit/               one module per command, and:
  common.py             config, paths, links, load gate, low-priority builds
  game.py               the running game; game_linux.py and game_windows.py are the only per-system code
  world.py, lowcfg.py   the test world, the low graphics settings
templates/mod/        what setk new writes
testing/              SETestKit.props, SETestKit.Testing (FakeGame, FakeNetwork, Fake<T>, Cost, KnownDefect, ModPaths)
probe/                base classes for a mod's probe and its own setk do commands
examples/gridgarage/  GridGarage driven by the kit
```
