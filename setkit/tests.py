"""setk test [options] [name ...]     all that can be checked without the game, in this order:

  lint, check      the mod's definitions and scripts; skipped while nothing changed since they passed
  unit tests       [tests] command in setk.ini
  scenarios        tests/live/scenarios, in the game's own engine (setk sim); with names, only these are run

Options:
  --changed        run only scenario files added or changed since git merge-base with the default branch
                   (a fast loop while iterating, not a full run)
  --repeat N       run each selected scenario N times and print pass counts (labelled FLAKY when runs disagree)

Other arguments that start with - go to the unit tests, and only those run. Prints one line for each part that
passes, else what failed. Exit 1 when anything did.
"""
import contextlib
import io
import os
import re
import sys

from . import check, lint, scenarios, sim, version
from .common import KIT, Context, Fail, read_text, run_configured, write_text

# What build and test tools say whatever happens.
CHATTER = re.compile(r'.*: warning [A-Z]+\d+: |\s*($|Determining projects|All projects are|Restored |Test run for|VSTest version|Microsoft \(R\)|Copyright|Starting test'
                     r'|A total of|Results File|WARNING: Overwriting|\S+ -> \S+$|Build succeeded|Time Elapsed|\d+ Warning\(s\)|\d+ Error\(s\))')
SHOWN = 60


def run(cmd, cwd, env=None):
    code, output = run_configured(cmd, cwd, env)
    if code in (126, 127, 9009):  # the shell could not run it: not a verdict on the tests
        raise Fail('could not run: %s\n%s' % (cmd, output.strip()))
    return code, output


def has_scenarios(ctx):
    return any(ctx.path(ctx.cfg('live', 'scenarios', 'tests/live/scenarios')).rglob('*.txt'))


def command(ctx):
    """The unit tests and the scenarios, as one command."""
    parts = [ctx.cfg('tests', 'command')] + ['"%s" "%s" sim test' % (sys.executable, KIT / 'setk') if has_scenarios(ctx) else '']
    if not any(parts):
        raise Fail('nothing to run: no [tests] command in setk.ini, no scenarios in tests/live/scenarios')
    return ' && '.join(filter(None, parts))


def static(ctx):
    """Lint and check; 0 when they pass."""
    stamp, now = ctx.state / 'checked', sim.Sim().sources()
    if stamp.is_file() and read_text(stamp) == now:
        return 0
    failed = 0
    for part in (lint, check):
        said = io.StringIO()
        with contextlib.redirect_stdout(said):
            code = part.main([])
        if code:
            failed = 1
            print(said.getvalue().strip())
    if not failed:
        write_text(stamp, now)
        print('lint and check passed')
    return failed


def unit(ctx, arguments):
    env = {'SETK_HOME': str(KIT)}
    if ctx.bin64 and not os.environ.get('SETK_BIN64'):
        env['SETK_BIN64'] = ctx.bin64
    code, output = run(' '.join([ctx.cfg('tests', 'command')] + arguments), ctx.root, env)
    log = ctx.state / 'test.log'
    write_text(log, output)
    lines = list(dict.fromkeys(line.rstrip() for line in output.splitlines() if not CHATTER.match(line)))
    nothing = re.search(r'No test (matches|is available)', output) and not re.search(r'Passed: +[1-9]', output)
    if code or nothing:  # dotnet test calls it a success when no test ran
        print('\n'.join(lines[:SHOWN] + (['+%d more lines: %s' % (len(lines) - SHOWN, log)] if len(lines) > SHOWN else [])))
    else:
        print(lines[-1] if lines else 'passed')
    return 1 if code or nothing else 0


def _runner_argv(argv):
    """True when argv uses only scenario names and setk test's own options (--changed, --repeat)."""
    i = 0
    while i < len(argv):
        a = argv[i]
        if a == '--changed' or a.startswith('--repeat='):
            pass
        elif a == '--repeat':
            i += 1
        elif a.startswith('-'):
            return False
        i += 1
    return True


def main(argv):
    ctx = Context().need_mod()
    if argv and not _runner_argv(argv):
        if not ctx.cfg('tests', 'command'):
            raise Fail('setk.ini has no [tests] command')
        note = version.newer_game_once(ctx.bin64)
        if note:
            print(note, flush=True)
        return unit(ctx, argv)
    if argv:
        return sim.main(['test'] + argv)
    command(ctx)    # is there anything?
    note = version.newer_game_once(ctx.bin64)
    if note:
        print(note, flush=True)
    failed = static(ctx)
    if ctx.cfg('tests', 'command'):
        failed |= unit(ctx, [])
    if has_scenarios(ctx):
        scenarios._version_noted = True
        try:
            failed |= sim.main(['test'])
        finally:
            scenarios._version_noted = False
    return failed
