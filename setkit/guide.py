"""setk tests Space Engineers mods in the real game, with nobody at the keyboard.

1. A MOD      cd into its repository (one with a setk.ini). None yet: setk init, or setk new "My Mod".
2. NO GAME    setk lint; setk check; setk test      definitions, scripts, unit tests: seconds
              also here (README.md): FakeNetwork, a server and players in one test; Cost, has code become slower?
3. THE GAME   setk live up                          about 30 s; stops itself after 30 idle minutes
              setk do "build a LargeBlockBatteryBlock; until a/Battery working=true; expect a/Battery charge>0"
              setk live reload                      loads changed code without a restart: about 9 s
              setk live errors                      each problem once, with the mod's own method
              setk live down
4. KEEP IT    write the same commands, one per line, in tests/live/scenarios/<name>.txt
              setk live test [name]                 runs them all in one game session, prints failures only

Every command prints only answers and problems, and exits 1 when something is wrong.

FIND OUT      setk do help                 targets, values and every command
              setk do help <word>          the commands that match
              setk do "props a/Battery"    everything readable on a block
              setk decompile <Type>        what the game really does
              for each game feature, how to set it up, trigger it and prove it, and its traps:
              docs/research/*.md

TRAPS         Creative mode hides resource use: set world GameMode=Survival first.
              Many blocks update every 100 ticks: use until, or expect ... within=3, not a bare expect.
              Scenarios start clean: what the last one built is gone, and world settings and the player are put back.
"""
from .common import KIT


def main(argv):
    print(__doc__.strip().replace('docs/research', (KIT / 'docs/research').as_posix()))
    return 0
