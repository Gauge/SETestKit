"""setk update    after a game update: does the engine (setk sim) work on the new game, and what is there to repair?

Tests only ever run on the installed game: what passes on an older one says nothing to players. The first command that
starts the engine after an update runs the kit's own scenarios (tests/features), once. When the engine no longer builds, it goes
without what is gone in the game. Each start then says what fails; when nothing runs, commands fail and say so, and setk live is left.

To repair it, read the report it names: build errors, what the game changed of what the engine uses, and the failures. setk
decompile shows the new code, with SETK_BIN64=out/game/fitted/Bin64 the code it last worked with. A scenario can also fail
because the game itself changed: correct it then. Afterwards run setk update again.

Rebuilds can run while an older engine or search is running. Old builds are cleared when a command uses the build cache
after their processes have stopped.
"""
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import time
from pathlib import Path

from .builds import Build
from .common import APP, KIT, WINDOWS, Context, Fail, alone, build_errors, dotnet_build, kit_out, read_text, remove, steamapps_of, write_text

PROGRAM = KIT / 'testing' / 'SETestKit.Sim'
FEATURES = KIT / 'tests' / 'features'
HOME = kit_out() / 'game'
FITTED = HOME / 'fitted'    # the code of the last game that all scenarios passed on: to build and compare with, never to run


def stamp(files):
    """Changes when a file does, or comes or goes."""
    return hashlib.sha256('\n'.join('%s %d %d' % (f.name, f.stat().st_size, f.stat().st_mtime) for f in sorted(files)).encode()).hexdigest()[:16]


def game(bin64):
    return stamp(Path(bin64).glob('*.dll'))


def sources():
    return stamp([f for d in ('SETestKit.Engine', 'SETestKit.Sim') for f in (KIT / 'testing' / d).glob('*.cs*')] + [KIT / 'testing' / 'SETestKit.props'])


def build(bin64):
    """The engine's build for these sources and game assemblies."""
    def make(to):
        code, out = dotnet_build(PROGRAM, '-t:Rebuild', '-o', to, env={'SETK_BIN64': str(bin64)})
        if code:
            raise Fail('the engine did not build\n' + '\n'.join(build_errors(out, KIT)[:20] or [out[-2000:]]))
    return Build('engine', 'SETestKit.Sim.dll', '-'.join((game(bin64), sources())), make)


def adapt(bin64):
    """The engine built for the last game it fitted, without what is gone in this one."""
    fitted = FITTED / 'Bin64'

    def make(to):
        code, out = build(fitted).run('--changes', fitted, bin64, to)
        if code:
            raise Fail('the engine could not be adapted\n' + out[-2000:])
    return Build('adapted-engine', 'SETestKit.Sim.dll', '-'.join((game(bin64), game(fitted), sources())), make)


def found(bin64, kind='.json'):
    """Where what was found out about a game is written: what to use, and a report."""
    return HOME / (game(bin64) + kind)


def state(bin64):
    """What was found out about the installed game, or {}. An engine with problems is looked at again once it changed."""
    file = found(bin64)
    known = json.loads(read_text(file)) if file.is_file() else {}
    return known if known.get('note') == '' or known.get('engine') == sources() else {}


def keep(bin64, use, **more):
    write_text(found(bin64), json.dumps(dict(more, engine=sources(), use=use)))


def program(bin64, use):
    return adapt(bin64) if use == 'adapted' else build(bin64)


def stage(bin64, text):
    """Records the current check phase so a waiting caller can show progress."""
    if text:
        write_text(found(bin64, '.stage'), text + '\n')
    else:
        remove(found(bin64, '.stage'))


def first(bin64):
    """Builds the engine for a game not seen before, or adapts it. Writes why it did not build."""
    report, use = found(bin64, '.txt'), 'new'
    write_text(report, '')
    stage(bin64, 'building engine...')
    try:
        build(bin64).ensure()
    except Fail as e:
        if not FITTED.is_dir():
            raise
        write_text(report, str(e) + '\n')
        use = 'adapted'
        stage(bin64, 'adapting engine to the new game...')
        adapt(bin64).ensure()
    keep(bin64, use)


def settle(ctx):
    """(program, what to say about it), after finding out, which takes minutes, when the game is new."""
    bin64 = Path(ctx.bin64)
    if not state(bin64):
        with alone(HOME / 'first', 'trying the engine on a new game'):
            if not state(bin64):
                print('building engine...', flush=True)
                first(bin64)
                stage(bin64, '')
    if 'note' not in state(bin64) and ctx.root != FEATURES:     # those are the check
        print('the game is new here: checking the engine on it, once. This takes minutes and goes on if you stop waiting.', flush=True)
        detached = {'creationflags': 0x00000208} if WINDOWS else {'start_new_session': True}
        proc = subprocess.Popen([sys.executable, str(KIT / 'setk'), 'update', '--once'], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, **detached)
        stage_file, last = found(bin64, '.stage'), ''
        while proc.poll() is None:
            if stage_file.is_file():
                now = read_text(stage_file).strip()
                if now and now != last:
                    print('  ' + now, flush=True)
                    last = now
            time.sleep(1)
    known = state(bin64)
    if not known.get('runs', True) and ctx.root != FEATURES:
        raise Fail(known['note'])
    made = program(bin64, known['use'])
    made.ensure()
    return made, '\n'.join(filter(None, (known.get('note'), behind(bin64))))


def behind(bin64):
    """Steam's own record of whether the installed game is the newest."""
    manifest = steamapps_of(bin64) / ('appmanifest_%s.acf' % APP)
    flags = re.search(r'"StateFlags"\s+"(\d+)"', read_text(manifest)) if manifest.is_file() else None
    return 'Steam has a newer version of the game: install it, players have it' if flags and int(flags.group(1)) & 2 else ''


def fit(bin64):
    """Keeps the game's code."""
    if FITTED.is_dir() and game(FITTED / 'Bin64') == game(bin64):
        return
    making, before = HOME / 'fitting', HOME / 'before'
    remove(making)
    remove(before)
    (making / 'Bin64').mkdir(parents=True)
    for file in bin64.glob('*.dll'):
        shutil.copy2(file, making / 'Bin64')
    if FITTED.is_dir():
        FITTED.rename(before)
    making.rename(FITTED)
    remove(before)


def scenarios(bin64, *names):
    """(how many there are, those that fail, all it printed)"""
    env = {k: v for k, v in os.environ.items() if k not in ('SETK_CONFIG', 'LT_MOD', 'LT_SOURCE')}
    out, _ = [subprocess.run([sys.executable, str(KIT / 'setk'), 'sim', *command], cwd=str(FEATURES), env=dict(env, SETK_BIN64=str(bin64)), stdin=subprocess.DEVNULL,
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT).stdout.decode('utf-8', 'replace').replace('\r\n', '\n') for command in (['test', *names], ['down'])]
    total = re.search(r'^\d+ of (\d+) scenarios passed', out, re.M)
    return int(total.group(1)) if total else 0, re.findall(r'^FAIL (\S+) \(', out, re.M), out


def check(bin64):
    """Runs the scenarios and writes the report."""
    try:
        first(bin64)
        report, use = found(bin64, '.txt'), state(bin64)['use']
        stage(bin64, 'verifying engine scenarios...')
        total, failed, out = scenarios(bin64)
        if not total:       # again, in case it was the machine
            stage(bin64, 'retrying engine scenarios...')
            total, failed, out = scenarios(bin64)
        elif len(failed) < total / 10 and failed:
            stage(bin64, 'retrying %d scenario%s...' % (len(failed), '' if len(failed) == 1 else 's'))
            failed = scenarios(bin64, *failed)[1]
        if use == 'new' and total and not failed:
            stage(bin64, 'saving fitted game assemblies...')
            fit(bin64)
            keep(bin64, use, note='')
            write_text(report, 'the engine works on the installed game: all %d scenarios pass\n' % total)
            return
        said = ('the engine does not run on the installed game: only setk live can test there until it is repaired' if not total
                else 'on the installed game the engine fails %d of its own %d scenarios: %s' % (len(failed), total, ', '.join(failed[:12])) if failed
                else 'the engine does without what is gone in the installed game')
        keep(bin64, use, runs=bool(total), note='%s. To repair it: setk update help, %s' % (said, report))
        for file in (kit_out() / 'sim').glob('features-*/output.txt'):
            out = '\n'.join(re.findall('^SETestKit: .*', read_text(file), re.M)) + '\n\n' + out
        changed = build(bin64 if use == 'new' else FITTED / 'Bin64').run('--changes', FITTED / 'Bin64', bin64)[1] if FITTED.is_dir() else ''
        write_text(report, '\n\n'.join(part.strip() for part in (said, read_text(report), changed and 'what the game changed of what the engine uses:\n' + changed, out) if part.strip()) + '\n')
    finally:
        stage(bin64, '')


def main(argv):
    if argv not in ([], ['--once']):
        print(__doc__)
        return 0
    bin64 = Path(Context().need_game().bin64)
    with alone(HOME / 'check', 'checking the engine on the installed game', 3600):
        if not argv or 'note' not in state(bin64):      # --once: another setk may just have done it
            check(bin64)
    print(read_text(found(bin64, '.txt')).strip())
    return 1 if state(bin64)['note'] else 0
