Sections for setk how. The heading is the name, then words it is also found by.

## setk.ini | config, mod settings, folders
At the mod's root, paths relative to it. setk init writes one, guessing from the repository. Commands use the nearest one above the working directory, or SETK_CONFIG. Comments start with ; after a space.
    [mod]    name = Grid Garage
             project = gridstorage.csproj         an MDK2 project: packed to Mods/<project name>
             folder = GridGarage                  or a plain mod: copied to Mods/<folder>
             copy = Data Models metadata.mod      ...only these (default: the usual folders)
             scripts = Source / content = Content where .cs files are, what ships at the mod's root
             workshop = 1893742731                the published id: for upgrade and LT_MOD=workshop
             load = none                          what to load: local (default), workshop or none (LT_MOD wins)
             keep = no                            takes the mod out of the Mods folder again when the game stops
    [log]    mine = regex                         the mod's own log lines (setk live log)
             errors = regex                       lines that fail a run, besides compile errors and exceptions
    [world]  name = GarageLive                    the test world, built beside your saves
             source = ToastyBugs                  the save its planet and character are copied from (never changed)
             set = EnableSpectator=true, X=1      session settings
             copy = Storage/<mod id>_<script folder>/cfg.xml=tests/live/cfg.xml    files placed in the world
             grids = tests/live/grids.py          grids that are always there (setk how grids.py)
    [mods]   extra = AddOn=examples/AddOn         local mods loaded beside it
             workshop = 1965654081 2756894170     dependencies, subscribed once
    [probe]  dir, mode, tag, timeout              setk how probe
    [live]   scenarios, commands                  other folders than tests/live/scenarios and tests/live/commands
    [tests]  command = python tools/validate.py   what setk test and setk mutate run

## scenarios | live test, keep a test, regression
tests/live/scenarios/<name>.txt: setk do commands, one per line, # for comments. setk live test [name ...] runs them in one game session and prints failures only. Each starts clean. One that checks nothing fails.
    save; reload          does it survive a save?
    upgrade               the world so far was made by the published version, from here your code runs
Check the state before the action as well as after it, or the test cannot fail. Examples: tests/features in the kit.

## commands of a mod's own | internals, ModCommands, custom command, custom value
For what only the mod knows. Classes in tests/live/commands/*.cs, compiled into the mod while the test game runs, so they can use its internal members. C# 6.
    [MySessionComponentDescriptor(MyUpdateOrder.NoUpdate)]
    public class GarageCommands : SETestKit.ModCommands
    {
        protected override void Register()
        {
            Adds<IMyTerminalBlock>("stored", "how many grids the garage holds", block => Garage.Of(block).Count);
            On("fill", "fill <count>", "fills every garage", words => { Garage.FillAll(int.Parse(words[0])); return null; });
        }
    }
Then: setk do "fill 3; expect base/Garage stored=3 within=5". Throw an exception to fail: its message is what is printed.

## probe | e2e, every tick, in-game test code, ProbeBase
Test code that runs every tick; prefer scenarios. Subclass probe/ProbeBase.cs in [probe] dir (Data/Scripts/<folder>/). mode=inject compiles it into the mod (give it the mod's script folder), mode=mod loads it as a mod of its own. tag is its log tag.
    protected override string Tag { get { return "GarageProbe"; } }
    protected override void Schedule()
    {
        At(60, () => Require(Core.Instance != null, "the mod loaded"));     // tick 60; stops the run if false
        At(120, () => Check(Core.Instance.Max > 0, "settings loaded"));
        At(600, () => { if (bug) Defect("R01", "known, does not fail the run"); });
    }
setk live e2e: new world, runs it, stops the game, exits 1 on a failure. setk live probe shows its lines.

## grids.py | world grids, kit.block, kit.grid
[world] grids: grids(kit) returns grids every test world starts with. Prefer build in a scenario. Cells count from 15 m ahead of the player, 3 m up: +X right, +Y up, +Z back.
    def grids(kit):
        head = kit.block('LargeRotor', (0, 0, 0), xsi='MyObjectBuilder_MotorRotor', key='rotor')
        stator = kit.block('LargeStator', (0, 1, 0), xsi='MyObjectBuilder_MotorStator', extra=lambda: '<TopBlockId>%d</TopBlockId>' % kit.id('rotor'))
        return [kit.grid('Rig', [stator], kit.at(), static=True), kit.grid('Head', [head], kit.at((0, 2, 0)))]
Also: kit.block(subtype, min, xsi=, extra=, key=, forward=, up=), kit.grid(name, blocks, at, static=, size='Large'|'Small'), kit.at(cell, size, lift), kit.offset(position, cells).

## unit tests | offline tests, xunit, test project, SETestKit.props
tests/Directory.Build.props imports the kit's testing/SETestKit.props (setk new does it): the real game assemblies on .NET 9, and SETestKit.Testing. Link the mod's code, never copy it:
    <Compile Include="$(SetkModRoot)Source/**/*.cs" LinkBase="Mod" />
    [assembly: CollectionBehavior(DisableTestParallelization = true)]      needed with FakeGame
A public method that lost its [Fact] is a build error. Keep rules free of game calls where you can.

## FakeGame | fake, mock, MyAPIGateway, Fake<T>
FakeGame.Server(), DedicatedServer() or Client() puts fakes behind MyAPIGateway: Utilities (storage, serializers, InvokeOnGameThread until Pump()), Multiplayer (Sent, Deliver), Session, Entities (World), Parallel, Players. What is not set up throws and names the member: game.Utilities.On("Name", ...). Fake<T> does any other interface. ToBinary/FromBinary/ToXml/FromXml use the game's serializers. ModPaths finds the mod's and the game's files.

## FakeNetwork | multiplayer, client, server, messages, network
The only way multiplayer is tested: a server and its players in one unit test, each with its own copy of the mod's statics, by the game's message rules. Never start a real server.
    var player = net.Join(); player.Do(() => Core.Ask()); net.Deliver(); net.Server.Get(() => Core.Asked)
The rules: a player's SendMessageToOthers reaches the others as if from the server (fromServer=true proves nothing). A player cannot message another player directly: SendMessageTo goes nowhere. The server's messages to itself arrive at once, with sender 0 on a dedicated server. Unreliable messages over 1024 bytes are refused. It does not fake the game's own syncing of blocks and grids.

## Cost | performance, slow, speed
Fails a unit test when mod code takes over 3% more instructions than before; a busy machine does not matter.
    Cost.Check("a tick with 100 garages", () => core.Tick());
The first run records it in tests/costs.json: commit that. Accept a new cost with SETK_ACCEPT=1.

## KnownDefect | known bug
[Fact, KnownDefect("R01", "what is wrong")] passes while the bug exists and fails once it is fixed: then remove the attribute.

## looks | screenshot, picture, compare, visual, HUD, rendering
looks <name> [part] compares the screen with tests/live/scenarios/looks/<name>.png. The first run saves the picture: look at it, then commit it. SETK_ACCEPT=1 accepts a new one. Compare a part, not the whole screen: the sky moves.

## live options | environment, LT_MOD, LT_PROBE, SETK_MAX_LOAD, LIVE_LOW, resources, load
LT_MOD=workshop the published version, none no mod. LT_PROBE=1 adds the probe to up. LT_COLD=1 restarts on reload. LT_IDLE=30 minutes until an unused game stops. setk how live lists the rest.
The game runs hidden (Linux: gamescope, Windows: a small window behind yours) at the lowest settings and priority on 8 cores, so it starts on a busy machine too. LIVE_LOW=0 runs it full size, and waits up to SETK_LOAD_WAIT seconds (3600) for the load to drop under SETK_MAX_LOAD (40). Builds run at SETK_NICE (10).
There is one game: setk commands take turns with it, whoever runs them.
It never touches other saves, puts the player's settings and last session back, and takes test code out of the Mods folder when it stops.

## this machine | install, local.ini, paths, Windows, Linux
Python 3.8+, .NET SDK 9+, the game; on Linux also gamescope and Proton. setk doctor says what is missing and writes local.ini (binarypath: Bin64, output: the Mods folder). SETK_BIN64 and SETK_MODS win over it. On Linux link setk into ~/.local/bin, on Windows add the kit to PATH.
Windows: only the parts up to setk live e2e have run there, under Wine.

## published mods | rename, script folder, publishing, upgrade
Never rename an MDK2 project or a script folder after publishing: the game names each world's Storage/<mod id>_<script folder> after it, so every world would lose its settings. setk lint compares it with the published copy. An upgrade scenario proves old worlds still load.
