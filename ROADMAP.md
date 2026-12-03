# Roadmap

SETestKit lets an AI test any Space Engineers feature a mod can touch, and any behaviour a mod adds, without a
person at the keyboard. Debugging is one use of that. Every feature is judged on three things: can it reach the
behaviour, what does it cost in tokens, and how long is the wait.

## Scope

The game was surveyed feature by feature (`docs/research/`): what a mod changes, how a test sets it up, makes it
happen and proves the result.

| Area | Features | Known gaps |
|---|---|---|
| Grids and engineering (`grids.md`) | 55 | 8 |
| Resources, industry and economy (`resources.md`) | 47 | 9 |
| Characters, combat and the world (`world.md`) | 66 | 16 |
| Everything a mod can extend (`modding.md`) | 45 | 13 |

A gap is something scripts cannot fully drive or observe. Most need real input, a screenshot, or a second player.

## Rules every harness follows

1. **One question, one answer**, in one line where it can be.
2. **Passing is quiet.** Only failures are printed; the full record goes to a file.
3. **A failure carries its evidence**: what was expected, what was found, and what the mod threw meanwhile.
4. **An error says what would have worked.**
5. **Wait in the game, not outside it.** Nothing polls.
6. **Nothing passes by not running**, and no value is reported that the game did not compute.
7. **No trace left.** Test code never stays in the Mods folder, which is where mods are published from.
8. **Every command is proven against the plain game** (`tests/features`), so a failure in a mod's test is the mod's.

## Harnesses

| | Harness | State |
|---|---|---|
| 1 | **Control** (`setk do`): build, change, operate and check anything in the running game | works |
| 2 | **Scenarios** (`setk live test`): text files of those commands, in one game session, with save and reload | works |
| 3 | **Turnaround**: start in about 30 s, try a code change in 9 s without restarting | works |
| 4 | **Faults**: each error once, with the mod's own method; crashes reported in seconds | works |
| 5 | **Feature coverage** (`tests/features`): 97 scenarios for the surveyed features | works |
| 6 | **Screen and input**: terminal lists, HUD, LCDs and hand tools, through keys, clicks and compared screenshots | works |
| 7 | **Multiplayer** (`FakeNetwork`): a server and players in one offline test, by the game's message rules. Synthetic only: no real server | works |
| 8 | **Mod commands**: a mod's own test commands, compiled in only during live runs | works |
| 9 | **Performance** (`Cost`): the instructions a piece of mod code takes, against a saved baseline. Offline: timings in the running game vary too much to compare | works |
| 10 | **Upgrades** (`upgrade` in a scenario): a world saved with the published version, loaded with the new code | works |
| 11 | **An AI's way in** (`setk guide`): one short page that is enough to start | works |
