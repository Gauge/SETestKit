"""setk: the Space Engineers mod test kit, the same on Linux and Windows. Run it from inside a mod
repository (one with a setk.ini), or anywhere for the commands that need no mod. See README.md.

usage: setk <command> [args]

  a mod (run inside its repository; setk.ini says what it is)
    init [dir]                 write a setk.ini for an existing mod, guessing what it can
    check                      compile the mod's scripts against the game and its script whitelist
    lint                       check the mod's definitions: XML, ids, assets, script descriptors
    test                       run the mod's offline tests
    live <cmd>                 the real game: up down reload world e2e errors log probe shot say
    mutate <file> <find> <replace> [-- cmd]
                               change the code, run the tests, put it back: do the tests notice?

  anything
    new <Name> [--folder f]    a new MDK2 mod with tests, a probe and a setk.ini, beside this kit
    doctor                     what the kit needs on this machine, and what is missing
    decompile <Type> [dll]     a game type's decompiled source (installs ilspycmd on first use)
    workshop <id>              a Steam Workshop item's title, tags and description
    selftest                   the kit's own tests
"""
import importlib
import sys

from .common import Fail

COMMANDS = {c: (c, 'main') for c in ('init', 'check', 'lint', 'live', 'mutate', 'new', 'doctor', 'decompile', 'workshop', 'selftest')}
COMMANDS['test'] = ('mutate', 'test')


def main(argv):
    for stream in (sys.stdout, sys.stderr):
        stream.reconfigure(encoding='utf-8', errors='replace')  # a Windows console code page cannot print everything
    if not argv or argv[0] in ('-h', '--help', 'help'):
        print(__doc__)
        return 0
    if argv[0] not in COMMANDS:
        print(__doc__, file=sys.stderr)
        return 2
    module, function = COMMANDS[argv[0]]
    try:
        return getattr(importlib.import_module('setkit.' + module), function)(argv[1:])
    except Fail as e:
        print('setk: %s' % e, file=sys.stderr)
        return 2
    except KeyboardInterrupt:
        return 130
