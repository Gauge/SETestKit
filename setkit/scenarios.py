"""setk live test [options] [name ...]    run the mod's scenarios in one game session

A scenario is a text file of setk do commands, one per line, in tests/live/scenarios ([live] scenarios in
setk.ini), named *.txt (folders group them; a folder's name runs all in it). It passes when every expect and
until holds and nothing in the game log broke. One that checks nothing fails. Each starts clean: what the last
one built is removed, and after a save or reload, or when a mod's files in the world changed, the world is loaded fresh. A game that crashes or
freezes is started again for the rest.

A scenario with an upgrade line starts on the published version ([mod] workshop), and from that line on runs your
code on the world it saved.

A comment "# known defect: <text>" marks a scenario that shows a known bug and fails on purpose: it passes when
it fails as written (printing its note and the line it failed at, to check that it fails for the bug's reason)
and fails once the scenario passes, so the marker is removed.

  --repeat N       run each selected scenario N times and print pass counts (labelled FLAKY when runs disagree)
  --changed        run only scenario files added or changed since git merge-base with the default branch
                   (a fast loop while iterating, not a full run)

Prints failures and one line of totals; the whole record is in out/setk/scenarios.txt. A game that was already
up is left up. Exit 1 on any failure.
"""
import re
import subprocess
import time
from pathlib import Path

from . import sim, version as kit_version
from .common import Fail, read_text, write_text
from .control import Control, mode, report

_version_noted = False
KNOWN_DEFECT = re.compile(r'^\s*#\s*known\s+defect\s*:\s*(.+)$', re.I | re.M)


def known_defect(text):
    """The '# known defect: <text>' note in a scenario, or None."""
    m = KNOWN_DEFECT.search(text)
    return m.group(1).strip() if m else None


def parse_args(argv):
    """(names, repeat, changed) from test runner arguments."""
    names, repeat, changed = [], None, False
    i = 0
    while i < len(argv):
        arg = argv[i]
        if arg == '--changed':
            changed = True
        elif arg == '--repeat' or arg.startswith('--repeat='):
            if arg == '--repeat':
                if i + 1 >= len(argv):
                    raise Fail('--repeat needs a positive integer')
                i += 1
                raw = argv[i]
            else:
                raw = arg.split('=', 1)[1]
            try:
                repeat = int(raw)
            except ValueError:
                raise Fail('--repeat needs a positive integer, got %r' % raw)
            if repeat < 1:
                raise Fail('--repeat needs a positive integer, got %d' % repeat)
        elif arg.startswith('-'):
            raise Fail('unknown option %s (see setk live test --help)' % arg)
        else:
            names.append(arg)
        i += 1
    return names, repeat, changed


def _git(cwd, *args):
    """(returncode, stdout) of git in cwd, or (1, '') if git is unavailable."""
    try:
        r = subprocess.run(['git', *args], cwd=str(cwd), capture_output=True, text=True, check=False)
        return r.returncode, r.stdout.strip()
    except OSError:
        return 1, ''


def changed_files(ctx):
    """Resolved Paths added or modified since git merge-base with the default branch."""
    code, top = _git(ctx.root, 'rev-parse', '--show-toplevel')
    if code or not top:
        raise Fail('--changed needs a git repository')
    top = Path(top).resolve()
    base_ref = None
    c, sym = _git(top, 'symbolic-ref', '-q', 'refs/remotes/origin/HEAD')
    if c == 0 and sym:
        base_ref = sym
    else:
        for cand in ('origin/main', 'origin/master', 'main', 'master'):
            if _git(top, 'rev-parse', '--verify', '-q', cand)[0] == 0:
                base_ref = cand
                break
        if not base_ref:
            c, up = _git(top, 'rev-parse', '--abbrev-ref', '--symbolic-full-name', '@{upstream}')
            if c == 0 and up:
                base_ref = up
    base = 'HEAD'
    if base_ref:
        c, mb = _git(top, 'merge-base', 'HEAD', base_ref)
        if c == 0 and mb:
            base = mb
    paths = set()
    c, diff_out = _git(top, 'diff', '--name-only', '--diff-filter=ACMR', base)
    if c == 0:
        for line in diff_out.splitlines():
            if line.strip():
                paths.add((top / line.strip()).resolve())
    c, untracked = _git(top, 'ls-files', '--others', '--exclude-standard')
    if c == 0:
        for line in untracked.splitlines():
            if line.strip():
                paths.add((top / line.strip()).resolve())
    return paths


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
        err_lines = str(e).splitlines() or [str(e)]
        err_lines[0] = 'FAIL %s line %d: %s' % (file.stem, control.last_line or 1, err_lines[0])
        return 0, err_lines
    passed = sum(kind == 'pass' for kind, _, _ in results)
    for kind, _, text in results:
        if kind == 'note':
            print('%s: %s' % (file.stem, text), flush=True)
    problems = [line for line in report([r for r in results if r[0] in ('fail', 'err')], True, scenario=file.stem) if line != 'ok']
    broke = live.new_faults()
    if broke:
        problems += [b if b.startswith('FAIL ') else 'FAIL %s: %s' % (file.stem, b) for b in broke]
    if not passed and not problems:
        problems = ['FAIL %s: checked nothing: add an expect' % file.stem]
    if control.frozen:
        live.stop()
    return passed, problems


def _prepare(live, file, text, steps, chosen, need_clear, last_name, failed, record):
    """Ensure the world/engine is in a clean state for running `file`."""
    dirty, live.mode = live.mode != mode(text), mode(text)
    version = 'workshop' if 'upgrade' in steps else chosen
    if version != live.which:
        if not live.workshop_id:
            raise Fail('%s: upgrade needs [mod] workshop= in setk.ini' % file.stem)
        live.use(version)
        dirty = True
    if not live.game.running():
        live.build_world()
        live.up()
    elif dirty or live.changed.is_file() or steps & {'reload', 'upgrade'} and live.wrote():
        live.build_world()
        live.reload_session()
    elif need_clear:
        try:
            for player in live.players():   # before: their bodies are cleared too
                player.leave()
            Control(live).send(['clear'])
        except Fail as e:  # it crashed: the last scenario's doing
            last = last_name or 'what was there before'
            record.append('FAIL clearing up after %s: %s' % (last, e))
            print(record[-1], flush=True)
            if last not in failed:
                failed.append(last)
            live.build_world()
            live.up()
    live.new_faults()


def main(live, argv):
    names, repeat, changed = parse_args(argv)
    if not _version_noted:
        note = kit_version.newer_game_once(live.ctx.bin64)
        if note:
            print(note, flush=True)
    files, offline = find(live, names), isinstance(live, sim.Sim)
    skipped = 0
    if changed:
        mod_changed = changed_files(live.ctx)
        kept = [f for f in files if f.resolve() in mod_changed]
        skipped = len(files) - len(kept)
        files = kept
        if not files:
            print('0 changed scenarios (%d skipped; --changed is not a full run)' % skipped)
            return 0
    left = [f for f in files if (sim.needs_game(f) if offline else sim.needs_engine(f))]
    files = sorted((f for f in files if f not in left), key=lambda f: ('offline', 'hosted', 'dedicated').index(mode(read_text(f))))
    live.need_own_world()
    live.expect_players('\n'.join(map(read_text, files)))
    was_up = live.game.running()
    total, failed, record, chosen = 0, [], [], live.which
    begun = time.time()
    if was_up and live.outdated():
        live.reload()
    try:
        for i, file in enumerate(files):
            text = read_text(file)
            steps = {line.split()[0].lower() for line in text.splitlines() if line.strip()}
            defect = known_defect(text)
            last_name = files[i - 1].stem if i else None

            if repeat is not None:
                ok_runs, first_problems = 0, []
                for attempt in range(repeat):
                    _prepare(live, file, text, steps, chosen, need_clear=(i > 0 or attempt > 0 or was_up),
                             last_name=file.stem if attempt else last_name, failed=failed, record=record)
                    passed, problems = play(live, file)
                    total += passed
                    if defect:
                        if problems:
                            ok_runs += 1
                        elif not first_problems:
                            first_problems = ['FAIL %s passes now: the defect is fixed, remove the known defect line' % file.stem]
                    else:
                        if not problems:
                            ok_runs += 1
                        elif not first_problems:
                            first_problems = problems
                if ok_runs == repeat:
                    label = 'known defect %s: %d/%d failed as expected (%s)' % (file.stem, ok_runs, repeat, defect) if defect else 'PASS %s: %d/%d passed' % (file.stem, ok_runs, repeat)
                    record.append(label)
                    print(label, flush=True)
                else:
                    failed.append(file.stem)
                    tag = 'FLAKY' if ok_runs > 0 else 'FAIL'
                    lines = ['%s %s: %d/%d passed' % (tag, file.stem, ok_runs, repeat)] + ['  ' + p for p in first_problems]
                    record += lines
                    print('\n'.join(lines), flush=True)
                continue

            _prepare(live, file, text, steps, chosen, need_clear=(i > 0 or was_up),
                     last_name=last_name, failed=failed, record=record)
            started = time.time()
            passed, problems = play(live, file)
            total += passed

            if defect:
                if problems:
                    line = 'known defect %s: %s' % (file.stem, defect)
                    record += [line] + ['  ' + p for p in problems]
                    print(line + '\n  failed at: ' + problems[0], flush=True)
                else:
                    line = 'FAIL %s passes now: the defect is fixed, remove the known defect line' % file.stem
                    failed.append(file.stem)
                    record.append(line)
                    print(line, flush=True)
                continue

            lines = ['%s %s (%d checks, %.0fs)' % ('FAIL' if problems else 'PASS', file.stem, passed, time.time() - started)] + ['  ' + p for p in problems]
            record += lines
            if problems:
                failed.append(file.stem)
                print('\n'.join(lines), flush=True)
    finally:
        if not was_up and not offline:
            live.stop()
        write_text(live.ctx.state / 'scenarios.txt', '\n'.join(record) + '\n')
    if skipped:
        print('%d unchanged scenarios skipped (--changed is not a full run)' % skipped)
    if left:
        print('%d need the %s test %s' % (len(left), 'game: setk live' if offline else 'engine: setk sim', ' '.join(f.stem for f in left)))
    print('%d of %d scenarios passed, %d checks, %ds' % (len(files) - len(failed), len(files), total, time.time() - begun))
    return 1 if failed else 0
