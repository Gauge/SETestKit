# SETestKit: working on the kit itself

It tests Space Engineers mods, anyone's. To use it on a mod, stop reading: `./setk guide`.

## Rules

1. Mostly AI uses it: every token it reads costs. One question, one answer, in one line where it can be. Passing is quiet.
2. A failure says what was expected, what was found, what would have worked, and what the mod threw meanwhile.
3. Nothing passes by not running. No value the game has not computed yet.
4. Wait in the game, not outside it.
5. Leave no trace: test code never stays in the Mods folder (mods are published from there), the player's saves, settings and last session stay as they were. `Live.note` and `Live.put` remember what to take out.
6. Every command and value has a scenario in `tests/features`, every feature a line in `docs/features.txt`, every setting and variable a text. `setk selftest` fails otherwise.
7. Multiplayer is synthetic only: joined players in the engine, or `FakeNetwork`. No real server, no way around the game's checks. `setk publish` uploads only releases the mod's owner approved. Tests never upload.
8. Runs on Linux and Windows. Per-system code lives in `game_linux.py` and `game_windows.py` only. Python standard library only.
9. No mod, player or machine is special: nothing may need the author's own mods, saves or folders. Plain mods and MDK2 projects work alike.
10. Builds run at low priority on one node (`heavy`), and the game at the lowest settings: the machine is often busy.

## Versions

The kit's version and the game version it last passed a full selftest on (`GAME_VERSION`) live in `setkit/version.py`. Raise the kit's version once per release, compared with the last release: the first number when users must change their mods' setk.ini, scenarios or test code, the second for new features, and the third for fixes. Make a release only with `GAME_VERSION` up to date for the installed game. A release is a git tag `v<version>` and a GitHub release that tells users what they need to know. Only Gauge decides when to release.

## Where things are

    setkit/             one module per command; its docstring is its help (and what setk how prints)
      live.py             the game: deploy, world, start, reload, stop          faults.py   what broke, from the game's log
      sim.py              the same for the engine                               tests.py    setk test
      control.py          setk do: sends commands to the bridge                 steps.py    those of its commands that are not the bridge's
      screen.py           keys, clicks, screenshots                             selftest.py
      update.py           builds the engine, and checks it after game updates (below)
      scenarios.py        the scenarios, in either                              how.py      setk how
      world.py            builds the test world from a save                     common.py   setk.ini, paths, builds, the lock
      lint.py             the mod's files, without the game                     mwm.py      reads model files, for lint
      init.py             setk.ini for a mod there is                           mdk.py      a plain mod becomes an MDK2 project
    bridge/             the mod that runs the commands in the game (below)
    testing/            SETestKit.Engine: the game's code without the game (below); SETestKit.Sim: its program
                        SETestKit.Testing: the unit test library: FakeGame, FakeNetwork, Cost, KnownDefect
    templates/mod/      what setk new writes
    docs/               what setk how searches: features.txt (the game), reference.md (the kit)
    tests/features/     the scenarios, and a small fixture mod for what the plain game has no example of

## Checking a change

    ./setk selftest --quick                         seconds, no builds
    ./setk selftest                                 also the test library, the engine, a game update, and a scaffolded mod: 4 minutes
    cd tests/features && ../../setk test [name]         in the engine: 2 minutes for all
    cd tests/features && ../../setk live test [name]    in the game: 4 minutes for all. Each must pass in both
    cd bridge && ../setk check                      compiles the bridge with the game's script whitelist

## The engine

The game's own assemblies in a plain .NET 9 process. What is missing is replaced, not imitated: native wrappers (`Natives.cs`), Havok by BepuPhysics (`Physics*.cs`), Windows and .NET Framework differences (`Platform.cs`, `Patches.cs`), the null renderer (`Screens.cs`, `Particles.cs`). `Host.cs` is the loop: time passes only while a command runs, by the mods' clock too (`Clock.cs`). A joined player is a second process (`Guest.cs`) that ticks when the server does, with the game's own replication over `Network*.cs`.

- A difference from the game is a bug: fix the cause for every mod, never a special case for one.
- Never make the engine own, unlock or skip what the game checks for (DLC, skins, developer keys, Steam).
- Where it stands: `output.txt` and `game.log` in `out/sim/<mod>-<hash>/`, a player's in `players/` there. A hang: `dotnet-stack report -p <pid>`.

## Game updates

The engine is built with the game's private members, so an update can break it. `setk update help` says what happens then and how to repair it. What keeps it going:

- `Changes.cs` finds what is gone or new, and writes an engine that does without it. It and `Program.cs` may not use the game's types.
- A patch that no longer fits is skipped, and so is a bridge command that no longer compiles: both are named in `output.txt`. Do not make one depend on another.
- Tests run on the newest game only: players have no other. `out/game/fitted` is the code of the last game all scenarios passed on, to build and compare with, never to run.
- `Next.cs` makes a game update up for the selftest. When a real one breaks something in a new way, add that way.
- New code: prefer members that mods may use, then public ones. Nothing the engine can do without may stop it: `?.` after reflection. `Idle.Of<T>` fits any version of an interface.

## The bridge

C# 6, and only what the game's mod whitelist allows (setk check, setk decompile <Type>).

- Prefer a value to a command: `Adds("name", "explanation", read, write)` works in get, set, expect and until at once. Saved fields are readable without any code.
- A command does one thing: `On("verb", "usage", "explanation", args => ...)`. Both texts are plain one-line strings; `setk do help` reads them from the source.
- Say nothing on success. Fail by throwing, with what would have worked: `Close(wanted, names)`. What is wrong with the command itself (usage, unknown names) is a `Mistake`: `fails` never passes on one.
- When the game does it later, hold the next command: `WaitFor(() => done, seconds, "what")` or `resumeAt = tick + n`.
- What a command leaves behind, `clear` must undo (`Clean.cs`).
- Helpers: `Find` (targets), `Items` (what a target holds), `Site` (places), `BlockDefinition`, `Item`, `Give`, `Number`, `Bool`, `Vector`, `Choice<T>`, `Some`, `NameOf`.
- Files: `Bridge.cs` queue and registration, `Commands.cs` basics, `Targets.cs`, `Values.cs`, `Saved.cs`, `Building.cs`, `Terminal.cs`, `Clean.cs`, `FromMods.cs`, then one per area. `ModCommands.cs` beside `Data` is the base class of a mod's own commands.
