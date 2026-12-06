"""setk tests Space Engineers mods with the game's own code, without starting the game. Seconds, not minutes.

1. A MOD      cd into its repository (one with a setk.ini). None yet: setk init, or setk new "My Mod".
2. TRY        setk do "build a LargeBlockBatteryBlock; until a/Battery working=true; expect a/Battery charge>0"
              Loads the mod by itself the first time (10 s, more on a busy machine). After a code change: setk sim reload (3 s).
              setk sim errors                       each problem once, with the mod's own method
              setk sim down                         stop the engine (stays up 10 min, ~1 GB RAM per process)
3. KEEP IT    write the same commands, one per line, in tests/live/scenarios/<name>.txt. For each bug: first a scenario that
              fails because of it.
4. TEST       setk test                             lint, whitelist, unit tests, all scenarios: run it after every change
              setk test <name>                      one scenario
5. THE GAME   only for how things look: setk how live
6. RELEASE    setk publish previews the committed mod. Players get the update at once with --owner-approved-release.
              An AI passes that flag only after the mod's owner approved this very release. See setk publish help.

FIND OUT      setk how <feature>           how to test it: battery, turret, lcd, storage, multiplayer, performance, ...
              setk do help <word>          the commands and values that match; without a word, how commands are written
              setk do "props a/Battery"    everything readable on a block, the mod's own controls included
              setk search <words>          find game types and members, where they are used, and what inherits them
              setk decompile <Type>        what the game really does

WHICH TEST    a scenario for anything that touches blocks, players, saving, terminals, drawing or multiplayer; a unit test
              for calculations and many cases at once. Never fake by hand what the engine can run.
              Multiplayer: client before a command runs it on a joined player's machine (setk how multiplayer).

TRAPS         Creative mode hides resource use: set world GameMode=Survival first.
              Many blocks update every 100 ticks: use until, or expect ... within=3, not a bare expect.
              Check the state before an action as well as after it, or the test cannot fail.

KIT FAULT     setk how report            update, reproduce and report a problem in SETestKit

Every command prints only answers and problems, and exits 1 when something is wrong.
"""


from . import update, version
from .common import Context, Fail


def main(argv):
    try:
        bin64 = Context().bin64
    except Fail:
        bin64 = ''
    note = version.newer_game(bin64)
    if note:
        print(note)
    keen = update.keen_notice(bin64)
    if keen:
        print(keen)
    print(__doc__.strip())
    return 0
