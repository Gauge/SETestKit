"""setk live test [name ...]    run the mod's scenarios in one game session

A scenario is a text file of setk do commands, one per line, in tests/live/scenarios ([live] scenarios in
setk.ini), named *.txt (folders group them; a folder's name runs all in it). It passes when every expect and
until holds and nothing in the game log broke. One that checks nothing fails. Each starts clean: what the last
one built is removed, and after a save or reload the world is loaded fresh. A game that crashes or
freezes is started again for the rest.

A scenario with an upgrade line starts on the published version ([mod] workshop), and from that line on runs your
code on the world it saved.

Prints failures and one line of totals; the whole record is in out/setk/scenarios.txt. A game that was already
up is left up. Exit 1 on any failure.
"""
import re
import time

from . import sim
from .common import Fail, read_text, write_text
from .control import Control, report

MODE_ORDER = {'offline': 0, 'hosted': 1, 'dedicated': 2}


def scenario_mode(file):
    text = read_text(file)
    if re.search(r'#\s*dedicated server\b', text, re.I):
        return 'dedicated'
    if re.search(r'^\s*client\d*\s+\S', text, re.I | re.M):
        return 'hosted'
    return 'offline'


def find(live, names):
    folder = live.ctx.path(live.ctx.cfg('live', 'scenarios', 'tests/live/scenarios'))
    files = sorted(f for f in folder.rglob('*.txt') if live.ctx.state not in f.parents)

    def called(file, name):
        return name in (file.stem, *file.relative_to(folder).parts[:-1])
    if names:
        missing = [n for n in names if not any(called(f, n) for f in files)]
        if missing:
            raise Fail('no scenario %s; there are %s' % (', '.join(missing), ', '.join(f.stem for f in files) or 'none in %s' % folder))
        files = [f for f in files if any(called(f, n) for n in names)]
    if not files:
        raise Fail('no scenarios (*.txt) in %s' % folder)
    return files


def play(live, file):
    """(checks passed, problems) of one scenario."""
    lines = read_text(file).splitlines()
    control = Control(live)
    try:
        results = control.run(lines)
    except Fail as e:  # the game crashed; the message says why
        return 0, str(e).splitlines()
    passed = sum(kind == 'pass' for kind, _, _ in results)
    for kind, _, text in results:
        if kind == 'note':
            print('%s: %s' % (file.stem, text), flush=True)
    problems = [line for line in report([r for r in results if r[0] in ('fail', 'err')], True) if line != 'ok']
    broke = live.new_faults()
    if not passed and not problems and not broke:
        problems = ['checked nothing: add an expect']
    if control.frozen:
        live.stop()
    return passed, problems + broke


def main(live, names):
    is_sim = isinstance(live, sim.Sim)
    files = find(live, names)
    left = [f for f in files if is_sim and sim.needs_game(f)]
    files = [f for f in files if f not in left]
    if is_sim:
        files = sorted(files, key=lambda f: MODE_ORDER[scenario_mode(f)])
    live.need_own_world()
    was_up = live.game.running()
    total, failed, record, dirty, chosen = 0, [], [], False, live.which
    begun = time.time()
    if was_up and live.outdated():
        live.reload()
    try:
        for i, file in enumerate(files):
            steps = {line.strip().lower() for line in read_text(file).splitlines()}
            wanted = scenario_mode(file) if is_sim else None
            version = 'workshop' if 'upgrade' in steps else chosen
            if version != live.which:
                if not live.workshop_id:
                    raise Fail('%s: upgrade needs [mod] workshop= in setk.ini' % file.stem)
                live.use(version)
                dirty = True
            if not live.game.running():
                live.build_world()
                live.up(mode=wanted) if is_sim else live.up()
            elif is_sim and live.game.mode() != wanted:
                if dirty:
                    live.build_world()
                live.ensure_mode(wanted)
            elif dirty:
                if is_sim:
                    live.stop_clients()
                live.build_world()
                live.reload_session()
            elif i or was_up:
                try:
                    ctrl = Control(live)
                    ctrl.send(['clear'])
                    if is_sim:
                        live.clear_clients(ctrl)
                except Fail as e:  # it crashed: the last scenario's doing
                    last = files[i - 1].stem if i else 'what was there before'
                    record.append('FAIL clearing up after %s: %s' % (last, e))
                    print(record[-1], flush=True)
                    if last not in failed:
                        failed.append(last)
                    live.build_world()
                    live.up(mode=wanted) if is_sim else live.up()
            live.new_faults()
            dirty = bool(steps & {'save', 'reload', 'upgrade'})
            started = time.time()
            passed, problems = play(live, file)
            total += passed
            lines = ['%s %s (%d checks, %.0fs)' % ('FAIL' if problems else 'PASS', file.stem, passed, time.time() - started)] + ['  ' + p for p in problems]
            record += lines
            if problems:
                failed.append(file.stem)
                print('\n'.join(lines), flush=True)
    finally:
        if not was_up:
            live.stop()
        write_text(live.ctx.state / 'scenarios.txt', '\n'.join(record) + '\n')
    if left:
        print('%d need the game: setk live test %s' % (len(left), ' '.join(f.stem for f in left)))
    print('%d of %d scenarios passed, %d checks, %ds' % (len(files) - len(failed), len(files), total, time.time() - begun))
    return 1 if failed else 0
