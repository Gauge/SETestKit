# SETestKit: working on the kit itself

SETestKit tests any Space Engineers mod on Linux and Windows without starting the game, and in the real game when visuals matter. To use it on a mod, stop reading and run `./setk guide`.

Test changes with:

    ./setk selftest --quick                         seconds, no builds
    ./setk selftest                                 full: library, engine, game update, scaffold (~4 min)
    cd tests/features && ../../setk test [name]     engine scenarios (~2 min)
    cd tests/features && ../../setk live test [name]  real game scenarios (~4 min; must pass in both)
    cd tests/plugins && ../../setk test             client plugins (SIM_PLUGINS), with the kit's test plugin
    cd tests/torch && SIM_TORCH=<Torch DLLs> ../../setk test   Torch server plugins, with the kit's test Torch plugin
    cd bridge && ../setk check                      compile the bridge against the whitelist

## How it should work

- Mostly AI uses it: every token costs. One question, one answer, in one line where possible. Passing is quiet.
- Failures state what was expected, what was found, what would have worked, and what the mod threw meanwhile.
- Nothing passes by not running; no value the game has not computed yet. Wait in the game, not outside it.
- Leave no trace: test code never stays in `Mods/` (mods publish from there), and saves, settings and `LastSession.sbl` stay untouched (`Live.note` and `Live.put` track removals).
- Python standard library only; OS-specific code lives in `game_linux.py` and `game_windows.py` only. No mod, player or machine is special; plain mods and MDK2 projects work alike.
- Multiplayer is synthetic only (joined players in the engine, or `FakeNetwork`): no real server, no bypassing game checks (DLC, skins, Steam, developer keys). `setk publish` uploads only owner-approved releases; tests never upload.
- Builds run at low priority on one node (`heavy`), and the game at lowest settings.

## Never change without asking

- `setkit/version.py` (`VERSION`, `GAME_VERSION`) and git tags `v<version>`: only Gauge releases, with `GAME_VERSION` current.
- `setk.ini` keys, scenario syntax, and `SETestKit.Testing` public API.

## Traps

- Every command and value needs a scenario in `tests/features`, every feature a line in `docs/features.txt`, and every `setk.ini` key and env var a doc text (`setk selftest` enforces this).
- Each `setkit/<cmd>.py` module docstring is its help text and what `setk how` prints.

## Read when needed

- `docs/engine.md`: `SETestKit.Engine`, `SETestKit.Sim`, and game updates.
- `docs/releases.md`: choosing the version number and making a release.
- `docs/bridge.md`: `bridge/` commands, values, and `ModCommands.cs`.
- `docs/reference.md` and `docs/features.txt`: user/AI reference searched by `setk how`.
