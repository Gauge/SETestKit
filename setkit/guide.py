"""setk tests Space Engineers mods in the real game, with nobody at the keyboard.

1. A MOD      cd into its repository (one with a setk.ini). None yet: setk init, or setk new "My Mod".
2. NO GAME    setk lint; setk check; setk test      definitions, scripts, unit tests: seconds
3. THE GAME   setk live up                          about a minute; stops itself after 30 idle minutes
              setk do "build a LargeBlockBatteryBlock; until a/Battery working=true; expect a/Battery charge>0"
              setk live reload                      loads changed code without a restart: seconds
              setk live errors                      each problem once, with the mod's own method
              setk live down
4. KEEP IT    write the same commands, one per line, in tests/live/scenarios/<name>.txt
              setk live test [name]                 runs them all in one game session, prints failures only

FIND OUT      setk how <feature>           how to test it: battery, turret, lcd, storage, multiplayer, performance, ...
              setk do help <word>          the commands and values that match; without a word, how commands are written
              setk do "props a/Battery"    everything readable on a block, the mod's own controls included
              setk decompile <Type>        what the game really does

TRAPS         Creative mode hides resource use: set world GameMode=Survival first.
              Many blocks update every 100 ticks: use until, or expect ... within=3, not a bare expect.
              Check the state before an action as well as after it, or the test cannot fail.

Every command prints only answers and problems, and exits 1 when something is wrong.
"""


def main(argv):
    print(__doc__.strip())
    return 0
