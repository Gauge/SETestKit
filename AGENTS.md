# SETestKit: working on the kit itself

Only AI uses it, to test Space Engineers mods. To use it on a mod, stop reading: `./setk guide`.

## Rules

1. Every token an AI reads costs. One question, one answer, in one line where it can be. Passing is quiet.
2. A failure says what was expected, what was found, what would have worked, and what the mod threw meanwhile.
3. Nothing passes by not running. No value the game has not computed yet.
4. Wait in the game, not outside it.
5. Leave no trace: test code never stays in the Mods folder (mods are published from there), the player's saves, settings and last session stay as they were. `Live.note` and `Live.put` remember what to take out.
6. Every command and value has a scenario in `tests/features`, every feature a line in `docs/features.txt`, every setting and variable a text. `setk selftest` fails otherwise.
7. Multiplayer is synthetic only (`FakeNetwork`), by the user's decision. No server, no uploads, no way around the game's checks.
8. Runs on Linux and Windows. Per-system code lives in `game_linux.py` and `game_windows.py` only. Python standard library only.
9. Builds run at low priority on one node (`heavy`), and the game at the lowest settings: the machine is often busy.

## Where things are

    setkit/             one module per command; its docstring is its help (and what setk how prints)
      live.py             the game: deploy, world, start, reload, stop          faults.py   what broke, from the game's log
      control.py          setk do: sends commands to the bridge                 screen.py   keys, clicks, screenshots
      scenarios.py        setk live test                                        how.py      setk how
      world.py            builds the test world from a save                     common.py   setk.ini, paths, builds, the lock
    bridge/             the mod that runs the commands in the game (below)
    probe/              base classes for a mod's own commands (ModCommands) and in-game test code (ProbeBase)
    testing/            the unit test library: FakeGame, FakeNetwork, Cost, KnownDefect
    templates/mod/      what setk new writes
    docs/               what setk how searches: features.txt (the game), reference.md (the kit)
    tests/features/     the scenarios, and a small fixture mod for what the plain game has no example of
    examples/gridgarage/  a real mod driven from outside its repository

## Checking a change

    ./setk selftest --quick                         seconds, no builds
    ./setk selftest                                 also the test library, and a scaffolded mod
    cd tests/features && ../../setk live test [name]    in the game; 4 minutes for all
    ./setk check                                    in tests/features: compiles the bridge with the game's script whitelist

## The bridge

C# 6, and only what the game's mod whitelist allows (setk check, setk decompile <Type>).

- Prefer a value to a command: `Adds("name", "explanation", read, write)` works in get, set, expect and until at once. Saved fields are readable without any code.
- A command does one thing: `On("verb", "usage", "explanation", args => ...)`. Both texts are plain one-line strings; `setk do help` reads them from the source.
- Say nothing on success. Fail by throwing, with what would have worked: `Close(wanted, names)`.
- When the game does it later, hold the next command: `WaitFor(() => done, seconds, "what")` or `resumeAt = tick + n`.
- What a command leaves behind, `clear` must undo (`Clean.cs`).
- Helpers: `Find` (targets), `Items` (what a target holds), `Site` (places), `BlockDefinition`, `Item`, `Give`, `Number`, `Bool`, `Vector`, `Choice<T>`, `Some`, `NameOf`.
- Files: `Bridge.cs` queue and registration, `Commands.cs` basics, `Targets.cs`, `Values.cs`, `Saved.cs`, `Building.cs`, `Terminal.cs`, `Clean.cs`, `FromMods.cs`, then one per area.
