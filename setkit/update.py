"""setk update [--status | --notes [version]]    after a game update: does the engine (setk sim) work on the new game, and what is there to repair?

Tests only ever run on the installed game: what passes on an older one says nothing to players. The first command that
starts the engine after an update runs the kit's own scenarios (tests/features), once, and writes a change report even when
all scenarios pass. When the engine no longer builds, it goes without what is gone in the game. Each start then says what
fails; when nothing runs, commands fail and say so, and setk live is left.

  --status            one line: Keen's latest release, installed game and Steam state, kit's GAME_VERSION, engine state,
                      last scenario run, and whether a change report is unread
  --notes [version]   plain-text patch notes of the newest (or given) Keen release, saved under out/game/notes/

To repair it, read the report it names: build errors, what the game changed of what the engine uses (including REWRITTEN
methods), missing string-looked-up members, script whitelist differences, patch notes, and the failures. setk decompile
shows the new code, with SETK_BIN64=out/game/fitted/Bin64 the code it last worked with. A scenario can also fail because
the game itself changed: correct it then. Afterwards run setk update again.

Rebuilds can run while an older engine or search is running. Old builds are cleared when a command uses the build cache
after their processes have stopped.

SETK_NO_NEWS=1 disables the Steam news check for Keen releases (cached for 6 hours, 3 s timeout, skipped when offline).
"""
import hashlib
import html
import json
import os
import re
import shutil
import subprocess
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

from . import version
from .builds import Build
from .common import APP, KIT, WINDOWS, Context, Fail, alone, build_errors, dotnet_build, hidden_run, kit_out, read_text, remove, steamapps_of, write_text

PROGRAM = KIT / 'testing' / 'SETestKit.Sim'
FEATURES = KIT / 'tests' / 'features'
PLUGINS = KIT / 'tests' / 'plugins'     # client plugins, apart: tests/features runs with none
TORCH = KIT / 'tests' / 'torch'         # Torch server plugins, apart too: they need Torch's own DLLs (SIM_TORCH)
HOME = kit_out() / 'game'
FITTED = HOME / 'fitted'    # the code of the last game that all scenarios passed on: to build and compare with, never to run
NEWS_URL = 'https://api.steampowered.com/ISteamNews/GetNewsForApp/v2/?appid=%s&feeds=steam_community_announcements&count=20' % APP
NEWS_TTL = 6 * 3600
ANALYZER_VERSION = '2.1.16'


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


TORCH_FILES = ('Torch.dll', 'Torch.API.dll', 'NLog.dll')


def torch_files(torch):
    """The files of the SIM_TORCH folder the engine loads, those there."""
    return [Path(torch) / f for f in TORCH_FILES if (Path(torch) / f).is_file()]


def plugin(bin64, torch=None):
    """The kit's test plugin, which the engine loads for tests/plugins as SIM_PLUGINS loads a player's; with torch (the
    SIM_TORCH folder) its test Torch plugin, for tests/torch, built against that Torch."""
    name = 'SETestKit.TorchPlugin' if torch else 'SETestKit.FeaturePlugin'
    project = KIT / 'testing' / name
    more = {'SIM_TORCH': str(torch)} if torch else {}

    def make(to):
        code, out = dotnet_build(project / (name + '.csproj'), '-t:Rebuild', '-o', to, env=dict(more, SETK_BIN64=str(bin64)))
        if code:
            raise Fail('the test plugin did not build\n' + '\n'.join(build_errors(out, KIT)[:20] or [out[-2000:]]))
    files = [*project.glob('*.cs*'), KIT / 'testing' / 'SETestKit.props']
    if torch:   # and the library it ships beside itself
        files += [*(KIT / 'testing' / (name + '.Library')).glob('*.cs*'), *torch_files(torch)]
    return Build('torchplugin' if torch else 'plugin', name + '.dll', '-'.join((game(bin64), stamp(files))), make)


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


def update_state(bin64, **changes):
    """Updates fields in the recorded state for this game without losing the rest."""
    file = found(bin64)
    if not file.is_file():
        return
    known = json.loads(read_text(file))
    known.update(changes)
    write_text(file, json.dumps(known))


def program(bin64, use):
    return adapt(bin64) if use == 'adapted' else build(bin64)


def engine_state(bin64):
    """Short state label for notices and status lines."""
    known = state(bin64)
    if 'note' not in known:
        return 'not checked yet'
    if not known.get('runs', True):
        return "doesn't run"
    if known.get('use') == 'new' and not known.get('note'):
        return 'works'
    return 'runs without what broke'


def report_path(bin64):
    """Path to the change report for this game, or None if not written yet."""
    path = found(bin64, '.txt')
    return path if path.is_file() else None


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
    summary = ''
    if ctx.root != FEATURES and not known.get('note') and known.get('summary') and not known.get('summary_shown'):
        summary = known['summary']
        update_state(bin64, summary_shown=True)
    return made, '\n'.join(filter(None, (known.get('note'), summary, behind(bin64))))


def steam_state(bin64):
    """Steam's own appmanifest record for the installed game (Linux and Windows)."""
    manifest = steamapps_of(bin64) / ('appmanifest_%s.acf' % APP)
    info = {'buildid': '', 'target_buildid': '', 'state_flags': 0, 'update_result': '', 'status': ''}
    if not manifest.is_file():
        return info
    text = read_text(manifest)
    def field(name):
        m = re.search(r'"%s"\s+"([^"]*)"' % re.escape(name), text)
        return m.group(1) if m else ''
    buildid = field('buildid')
    target = field('TargetBuildID')
    flags_s = field('StateFlags')
    result = field('UpdateResult')
    flags = int(flags_s) if flags_s.isdigit() else 0
    if target in ('', '0', buildid):
        target = ''
    if result in ('', '0'):
        result = ''
    status = ''
    if flags & (1024 | 512 | 256):
        status = 'Steam is downloading it'
    elif (flags & 2) or target:
        status = 'Steam is waiting to install it'
    elif result:
        status = 'Steam update result %s' % result
    info.update(buildid=buildid, target_buildid=target, state_flags=flags, update_result=result, status=status)
    return info


def behind(bin64):
    """Steam's own record of whether the installed game is the newest."""
    st = steam_state(bin64)
    return 'Steam has a newer version of the game: install it, players have it' if (st['state_flags'] & 2) or st['target_buildid'] else ''


def keen_news(fetch=None, force=False, cache_file=None):
    """(newsitems, offline). Cached for 6 hours; quietly returns offline=True on network errors or SETK_NO_NEWS=1."""
    cache = Path(cache_file) if cache_file is not None else (HOME / 'keen_news.json')
    cached_items = []
    if cache.is_file():
        try:
            saved = json.loads(read_text(cache))
            cached_items = saved.get('items') or []
            if not force and fetch is None and time.time() - float(saved.get('fetched_at', 0)) < NEWS_TTL:
                return cached_items, False
        except (ValueError, OSError, TypeError):
            cached_items = []
    if fetch is None and os.environ.get('SETK_NO_NEWS') == '1':
        return cached_items, True
    try:
        if fetch is not None:
            raw = fetch()
        else:
            req = urllib.request.Request(NEWS_URL, headers={'User-Agent': 'SETestKit'})
            with urllib.request.urlopen(req, timeout=3) as resp:
                raw = resp.read().decode('utf-8', 'replace')
        data = json.loads(raw) if isinstance(raw, str) else raw
        items = data.get('appnews', {}).get('newsitems') or []
        if fetch is None:
            write_text(cache, json.dumps({'fetched_at': time.time(), 'items': items}))
        return items, False
    except (urllib.error.URLError, OSError, ValueError, KeyError, TypeError, TimeoutError):
        return cached_items, True


_SKIP_NEWS = ('space engineers 2', 'sneak peek', 'previews', 'revealed', 'community spotlight', 'livestream', 'steam awards', 'celebrating', 'years of')


def parse_releases(items):
    """Space Engineers 1 update and hotfix announcements from Steam news items, newest first."""
    releases = []
    for item in items or ():
        title = (item.get('title') or '').strip()
        low = title.lower()
        if not title or any(skip in low for skip in _SKIP_NEWS):
            continue
        ver_match = re.search(r'\b(1\.\d{3}\.\d{3})\b', title)
        ver = ver_match.group(1) if ver_match else ''
        if not ver and not re.search(r'\bupdate\b.*\blive now\b', low):
            continue
        ts = int(item.get('date') or 0)
        date = time.strftime('%Y-%m-%d', time.gmtime(ts)) if ts else ''
        releases.append({
            'version': ver,
            'title': title,
            'date': date,
            'timestamp': ts,
            'contents': item.get('contents') or '',
        })
    releases.sort(key=lambda r: r['timestamp'], reverse=True)
    return releases


def strip_bbcode(text):
    """Plain-text patch notes from Steam BBCode/HTML."""
    text = re.sub(r'\[img\].*?\[/img\]', '', text, flags=re.I | re.S)
    text = re.sub(r'\[previewyoutube=[^\]]*\].*?\[/previewyoutube\]', '', text, flags=re.I | re.S)
    text = re.sub(r'\[\*\]\s*', '\n- ', text)
    text = re.sub(r'\[url=[^\]]*\](.*?)\[/url\]', r'\1', text, flags=re.I | re.S)
    text = re.sub(r'\[/?[a-zA-Z0-9]+(?:=[^\]]*)?\]', '', text)
    text = re.sub(r'<[^>]+>', '', text)
    text = html.unescape(text)
    lines = [re.sub(r'[ \t]+', ' ', line).strip() for line in text.replace('\r\n', '\n').splitlines()]
    out = '\n'.join(lines)
    out = re.sub(r'\n{3,}', '\n\n', out)
    return out.strip()


def save_notes(release, notes_dir=None):
    """Saves plain-text patch notes once under out/game/notes/ and returns the file path."""
    folder = Path(notes_dir) if notes_dir is not None else (HOME / 'notes')
    name = (release.get('version') or release.get('date') or 'latest').replace('/', '-')
    path = folder / (name + '.txt')
    if not path.is_file():
        head = '%s (%s)' % (release['title'], release['date']) if release.get('date') else release['title']
        body = strip_bbcode(release.get('contents') or '')
        write_text(path, head + '\n\n' + body + '\n')
    return path


def keen_status(bin64, fetch=None, force=False, cache_file=None):
    """(one-line release status, newer_release_dict_or_None, offline_bool)."""
    installed_ver = version.installed(bin64)
    steam = steam_state(bin64)
    items, offline = keen_news(fetch=fetch, force=force, cache_file=cache_file)
    releases = parse_releases(items)
    if not releases:
        if steam['status']:
            return steam['status'], None, offline
        return ('Keen news offline' if offline else 'no Keen releases found'), None, offline

    ver_rel = next((r for r in releases if r['version']), None)
    if ver_rel and installed_ver:
        try:
            if version.parse(ver_rel['version']) > version.parse(installed_ver):
                parts = ['Keen released %s on %s, installed %s' % (ver_rel['version'], ver_rel['date'], installed_ver)]
                if steam['status']:
                    parts.append(steam['status'])
                return ', '.join(parts), ver_rel, offline
        except ValueError:
            pass

    newest = releases[0]
    if not newest['version'] and newest['timestamp'] > (ver_rel['timestamp'] if ver_rel else 0):
        dll = Path(bin64) / 'SpaceEngineers.Game.dll'
        dll_mtime = dll.stat().st_mtime if dll.is_file() else 0
        if dll_mtime and newest['timestamp'] > dll_mtime + 3600:
            parts = ['Keen released "%s" on %s, installed %s' % (newest['title'], newest['date'], installed_ver or 'unknown')]
            if steam['status']:
                parts.append(steam['status'])
            return ', '.join(parts), newest, offline

    if steam['status']:
        return steam['status'], None, offline
    return 'up to date with Keen', None, offline


def keen_notice(bin64, fetch=None, cache_file=None):
    """One-line notice when Keen released a newer version (or Steam is updating), else ''. Quiet when offline."""
    if not bin64:
        return ''
    text, newer, offline = keen_status(bin64, fetch=fetch, cache_file=cache_file)
    if newer or text.startswith('Steam is '):
        return text
    return ''


def analyzer_dll():
    """Path to MDK2's Mal.Mdk2.ModAnalyzers.dll in the NuGet package cache, or None."""
    root = Path(os.environ.get('NUGET_PACKAGES') or (Path.home() / '.nuget' / 'packages')) / 'mal.mdk2.modanalyzers'
    preferred = root / ANALYZER_VERSION / 'analyzers' / 'dotnet' / 'cs' / 'Mal.Mdk2.ModAnalyzers.dll'
    if preferred.is_file():
        return preferred
    if root.is_dir():
        found_dlls = sorted(root.glob('*/analyzers/dotnet/cs/Mal.Mdk2.ModAnalyzers.dll'))
        if found_dlls:
            return found_dlls[-1]
    return None


def whitelist_diff(bin64, use='new', dll=None):
    """(removed, added, lines) comparing the installed game's ModAPI whitelist to MDK2's analyzers."""
    dll_path = Path(dll) if dll else analyzer_dll()
    if not dll_path or not dll_path.is_file():
        return [], [], []
    code, out = program(bin64, use).run('--whitelist', dll_path, env={'SETK_BIN64': str(bin64)})
    if code:
        return [], [], []
    lines = [line.strip() for line in out.splitlines() if line.startswith(('REMOVED ', 'ADDED '))]
    removed = [line[8:] for line in lines if line.startswith('REMOVED ')]
    added = [line[6:] for line in lines if line.startswith('ADDED ')]
    return removed, added, lines


def whitelist_notice(bin64):
    """One-line warning for setk check when the installed game's whitelist differs from MDK2 analyzers."""
    if not bin64:
        return ''
    known = state(bin64)
    rem = int(known.get('whitelist_removed') or 0)
    add = int(known.get('whitelist_added') or 0)
    if not rem and not add:
        return ''
    rep = known.get('report') or str(found(bin64, '.txt'))
    return 'setk check: script whitelist differs from the installed game (%d removed, %d added) — see %s' % (rem, add, rep)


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
    env = {k: v for k, v in os.environ.items() if k not in ('SETK_CONFIG', 'LT_MOD', 'LT_SOURCE', 'SIM_PLUGINS')}
    out, _ = [hidden_run([sys.executable, str(KIT / 'setk'), 'sim', *command], cwd=str(FEATURES), env=dict(env, SETK_BIN64=str(bin64), SETK_NO_NEWS='1'), stdin=subprocess.DEVNULL,
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT).stdout.decode('utf-8', 'replace').replace('\r\n', '\n') for command in (['test', *names], ['down'])]
    total = re.search(r'^\d+ of (\d+) scenarios passed', out, re.M)
    return int(total.group(1)) if total else 0, re.findall(r'^FAIL (\S+) \(', out, re.M), out


def _previous_report(current_stamp):
    latest = HOME / 'latest.json'
    if not latest.is_file():
        return ''
    try:
        info = json.loads(read_text(latest))
    except (ValueError, OSError):
        return ''
    if info.get('stamp') != current_stamp:
        prev = info.get('report') or ''
        return prev if prev and Path(prev).is_file() else ''
    prev = info.get('previous') or ''
    return prev if prev and Path(prev).is_file() else ''


def _save_latest(current_stamp, report, previous):
    write_text(HOME / 'latest.json', json.dumps({'stamp': current_stamp, 'report': str(report), 'previous': previous}))


def _collect_engine_notes():
    lines, seen = [], set()
    for file in sorted((kit_out() / 'sim').glob('features-*/output.txt')):
        for line in re.findall('^SETestKit: .*', read_text(file), re.M):
            if line not in seen:
                seen.add(line)
                lines.append(line)
    return lines


def check(bin64):
    """Runs the scenarios and writes the change report every time the game changes."""
    try:
        first(bin64)
        report, use = found(bin64, '.txt'), state(bin64)['use']
        build_note = read_text(report).strip()
        stage(bin64, 'verifying engine scenarios...')
        total, failed, out = scenarios(bin64)
        if not total:       # again, in case it was the machine
            stage(bin64, 'retrying engine scenarios...')
            total, failed, out = scenarios(bin64)
        elif len(failed) < total / 10 and failed:
            stage(bin64, 'retrying %d scenario%s...' % (len(failed), '' if len(failed) == 1 else 's'))
            failed = scenarios(bin64, *failed)[1]

        # Compare against the previous fitted baseline BEFORE fit() overwrites it.
        game_changed = FITTED.is_dir() and game(FITTED / 'Bin64') != game(bin64)
        changed = ''
        if game_changed:
            stage(bin64, 'comparing game assemblies...')
            changed = build(bin64 if use == 'new' else FITTED / 'Bin64').run('--changes', FITTED / 'Bin64', bin64)[1].strip()

        stage(bin64, 'checking script whitelist...')
        wl_removed, wl_added, wl_lines = whitelist_diff(bin64, use)
        engine_notes = _collect_engine_notes()
        current_stamp = game(bin64)
        previous = _previous_report(current_stamp)
        installed_ver = version.installed(bin64)
        notes_file = ''
        if installed_ver:
            cached = HOME / 'notes' / (installed_ver + '.txt')
            if cached.is_file():
                notes_file = str(cached)

        passed_count = max(0, total - len(failed))
        checked_at = time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime())

        if use == 'new' and total and not failed:
            said = 'the engine works on the installed game: all %d scenarios pass' % total
            note = ''
        else:
            said = ('the engine does not run on the installed game: only setk live can test there until it is repaired' if not total
                    else 'on the installed game the engine fails %d of its own %d scenarios: %s' % (len(failed), total, ', '.join(failed[:12])) if failed
                    else 'the engine does without what is gone in the installed game')
            note = '%s. To repair it: setk update help, %s' % (said, report)

        parts = [said]
        if build_note:
            parts.append(build_note)
        if engine_notes:
            parts.append('\n'.join(engine_notes))
        if changed:
            parts.append('what the game changed of what the engine uses:\n' + changed)
        if wl_lines:
            parts.append('script whitelist differences vs MDK2 analyzers (%d removed, %d added):\n' % (len(wl_removed), len(wl_added)) + '\n'.join(wl_lines))
        if notes_file:
            parts.append('patch notes: ' + notes_file)
        if previous:
            parts.append('previous report: ' + previous)
        if note:
            parts.append(out.strip())
        write_text(report, '\n\n'.join(p for p in parts if p) + '\n')
        _save_latest(current_stamp, report, previous)

        rewritten = sum(1 for line in changed.splitlines() if line.startswith('REWRITTEN '))
        gone_count = sum(1 for line in changed.splitlines() if line.startswith('GONE '))
        summary_bits = ['%d/%d scenarios passed' % (passed_count, total)]
        if rewritten:
            summary_bits.append('%d rewritten' % rewritten)
        if gone_count:
            summary_bits.append('%d gone' % gone_count)
        if wl_lines:
            summary_bits.append('%d whitelist diff%s' % (len(wl_lines), '' if len(wl_lines) == 1 else 's'))
        if engine_notes:
            summary_bits.append('%d engine notice%s' % (len(engine_notes), '' if len(engine_notes) == 1 else 's'))
        summary = 'game update report (%s): %s' % (', '.join(summary_bits), report)
        unread = bool(game_changed or changed or wl_lines or engine_notes or note)

        if use == 'new' and total and not failed:
            stage(bin64, 'saving fitted game assemblies...')
            fit(bin64)

        keep(bin64, use,
             runs=bool(total),
             note=note,
             passed=passed_count,
             total=total,
             checked_at=checked_at,
             game_version=installed_ver,
             report=str(report),
             previous=previous,
             unread=unread,
             summary=summary,
             summary_shown=False,
             whitelist_removed=len(wl_removed),
             whitelist_added=len(wl_added))
    finally:
        stage(bin64, '')


def status_line(bin64, fetch=None, cache_file=None):
    """One-line status for scripts and coordinators."""
    bin64 = Path(bin64)
    installed_ver = version.installed(bin64) or 'unknown'
    st = steam_state(bin64)
    build_part = ' (build %s)' % st['buildid'] if st['buildid'] else ''
    keen_text, _, _ = keen_status(bin64, fetch=fetch, cache_file=cache_file)
    known = state(bin64)
    eng = engine_state(bin64)
    if 'total' in known:
        scen = '%d/%d (%s)' % (known.get('passed', 0), known.get('total', 0), known.get('checked_at', ''))
    else:
        scen = 'never'
    rep = report_path(bin64)
    if rep:
        rep_part = '%s (%s)' % ('unread' if known.get('unread') else 'read', rep)
    else:
        rep_part = 'none'
    return 'game=%s%s | %s | kit=%s | engine=%s | scenarios=%s | report=%s' % (
        installed_ver, build_part, keen_text, version.GAME_VERSION, eng, scen, rep_part)


def show_notes(wanted='', fetch=None, cache_file=None, notes_dir=None):
    """Prints plain-text patch notes for the newest (or given) Keen release, saving them once."""
    if wanted:
        folder = Path(notes_dir) if notes_dir is not None else (HOME / 'notes')
        existing = folder / (wanted + '.txt')
        if existing.is_file():
            print(read_text(existing).strip())
            print('\nsaved: %s' % existing)
            return 0
    items, offline = keen_news(fetch=fetch, force=bool(wanted), cache_file=cache_file)
    releases = parse_releases(items)
    if not releases:
        print('Keen news offline (network unavailable)' if offline else 'no Keen patch notes found')
        return 0
    chosen = next((r for r in releases if r['version'] == wanted), None) if wanted else releases[0]
    if not chosen:
        avail = ', '.join(r['version'] for r in releases if r['version'])[:80]
        print('no patch notes for %s (recent: %s)' % (wanted, avail or 'none'))
        return 1
    path = save_notes(chosen, notes_dir=notes_dir)
    print(read_text(path).strip())
    print('\nsaved: %s' % path)
    return 0


def main(argv):
    if argv == ['--status']:
        bin64 = Path(Context().need_game().bin64)
        print(status_line(bin64))
        return 0
    if argv and argv[0] == '--notes' and len(argv) <= 2:
        return show_notes(argv[1] if len(argv) == 2 else '')
    if argv not in ([], ['--once']):
        print(__doc__)
        return 0
    bin64 = Path(Context().need_game().bin64)
    with alone(HOME / 'check', 'checking the engine on the installed game', 3600):
        if not argv or 'note' not in state(bin64):      # --once: another setk may just have done it
            check(bin64)
    if not argv:
        update_state(bin64, unread=False, summary_shown=True)
    print(read_text(found(bin64, '.txt')).strip())
    return 1 if state(bin64).get('note') else 0
