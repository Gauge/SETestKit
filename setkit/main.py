"""setk: the Space Engineers mod test kit, the same on Linux and Windows. Run it from inside a mod
repository (one with a setk.ini), or anywhere for the commands that need no mod.

usage: setk <command> [args]        new here? setk guide

  a mod (run inside its repository; setk.ini says what it is)
    init [dir]                 write a setk.ini for an existing mod, guessing what it can
    check                      compile the mod's scripts against the game and its script whitelist
    lint                       check the mod's definitions and models: XML, ids, assets, LODs, script descriptors
    test [name ...]            all that can be checked without the game: lint, check, unit tests, scenarios
    publish                    compare the last commit with the live Steam Workshop version
    sim <cmd>                  the game's engine without the game: up down reload test errors log
    live <cmd>                 the real game: up down reload test errors log shot say
    effect film <effect>       film a particle effect in the real game (labelled sheet + animation)
    do "<commands>"            build, change and check things in a running world (sim, or live when it is up)
    mdk [--yes]                make a plain mod an MDK2 project (recommended, not needed)
    mutate <file> <find> <replace> [-- cmd]
                               change the code, run the tests, put it back: do the tests notice?

  anything
    guide                      one page: how to test a mod with this
    how <words> [--all]        how to test a game feature, or use a part of this kit
    new <Name> [--folder f]    a new MDK2 mod with tests and a setk.ini, in the current folder
    doctor                     what the kit needs on this machine, and what is missing
    version                    print the kit's version
    decompile <Type[::Member]> [dll]  decompile a game type (path), :: lists members, ::Member prints one
    search <words>             find game types, members, references and descendants (with whitelist status)
    update [--status|--notes]  after a game update: engine check, Keen release status, or patch notes
    workshop <id>              a Steam Workshop item's title, tags and description
    workshop comments [<id> ...]  public comments, discussion topics and replies
    selftest                   the kit's own tests
"""
import importlib
import sys
import traceback

from .common import Fail

COMMANDS = {c: (c, 'main') for c in ('init', 'check', 'lint', 'live', 'sim', 'effect', 'mutate', 'new', 'doctor', 'update', 'decompile', 'workshop', 'publish', 'selftest',
                                     'guide', 'how', 'mdk', 'version', 'search')}
COMMANDS['test'] = ('tests', 'main')
COMMANDS['do'] = ('control', 'main')


def main(argv):
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, 'reconfigure'):
            stream.reconfigure(encoding='utf-8', errors='replace')  # a Windows console code page cannot print everything
    if not argv or argv[0] in ('-h', '--help', 'help'):
        print(__doc__)
        return 0
    if argv[0] not in COMMANDS:
        print(__doc__, file=sys.stderr)
        return 2
    name, function = COMMANDS[argv[0]]
    try:
        module = importlib.import_module('setkit.' + name)
        if argv[1:2] in (['-h'], ['--help'], ['help']) and argv[0] != 'do':
            print(module.__doc__.strip())
            return 0
        if (argv[0] in ('live', 'publish', 'doctor')
                and argv[:2] not in (['live', 'status'], ['live', 'watch'])
                and not (argv[:2] == ['live', 'down'] and '--force' in argv[2:])):
            from .game import recover_if_needed
            recover_if_needed(check_mods=True)
        return getattr(module, function)(argv[1:])
    except Fail as e:
        print('setk: %s' % e, file=sys.stderr)
        return 2
    except KeyboardInterrupt:
        return 130
    except Exception:
        traceback.print_exc()
        print('setk crashed. To report it: setk how report', file=sys.stderr)
        return 1
