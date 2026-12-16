"""The running game, the same on every system. live.py drives this; game_linux.py and game_windows.py
fill in how a process is started, found, shown input and photographed."""
import hashlib
import json
import os
import re
import shutil
import sys
import time
from pathlib import Path
from xml.sax.saxutils import escape

from . import lowcfg, png
from .common import (KIT, WINDOWS, Context, Fail, alone, is_link, lasting_state, read_text, remove, replace_file,
                     shared_state, steamapps_of, write_text)

BRIDGE = 'SETestKitBridge'
LEASE_FILE = 'lease'
CFG_SKIPPED = 'SpaceEngineers.cfg.skipped'  # a backup the player's later changes replaced; only --force restores it
LEFTOVER_FILES = (
    LEASE_FILE,
    'SpaceEngineers.cfg.user',
    'SpaceEngineers.cfg.left',
    'LastSession.user.sbl',
    'LastSession.target',
    'added',
    'film_mode',
    'recording_before',
    'recording_ours',
    'null-sink',
    'display',
    'game.pid',
)


def file_sha256(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def dir_sha256(folder):
    """Deterministic hash of a folder's relative file paths and contents."""
    folder = Path(folder)
    h = hashlib.sha256()
    for root, dirs, files in os.walk(str(folder)):
        dirs.sort()
        for name in sorted(files):
            p = Path(root) / name
            rel = p.relative_to(folder).as_posix()
            h.update((rel + '\0').encode('utf-8'))
            h.update(p.read_bytes())
            h.update(b'\0')
    return h.hexdigest()


def link_target(path):
    try:
        return str(Path(os.path.realpath(path)))
    except OSError:
        return ''


def env(name, default=''):
    return os.environ.get(name) or str(default)


def pid_started(pid):
    if not pid or pid <= 0:
        return 0
    if WINDOWS:
        from .game_windows import started
    else:
        from .game_linux import started
    return started(int(pid))


def pid_alive(pid, expected_started=0):
    got = pid_started(pid)
    if not got:
        return False
    return not expected_started or got == expected_started


def format_since(ts):
    return time.strftime('%Y-%m-%d %H:%M:%S', time.localtime(ts))


def read_lease(state):
    path = Path(state) / LEASE_FILE
    if not path.is_file():
        return None
    try:
        data = json.loads(read_text(path))
        if isinstance(data, dict) and 'folder' in data and 'pid' in data:
            return data
    except (OSError, ValueError):
        pass
    return None


def lease_alive(lease):
    return bool(lease and pid_alive(lease.get('pid', 0), lease.get('started', 0)))


def write_lease(state, folder, command, pid=None, started=None, kind='command', since=None):
    state = Path(state)
    state.mkdir(parents=True, exist_ok=True)
    pid = os.getpid() if pid is None else int(pid)
    data = {
        'folder': str(Path(folder).resolve()),
        'pid': pid,
        'started': pid_started(pid) if started is None else int(started),
        'command': command,
        'since': time.time() if since is None else float(since),
        'kind': kind,
    }
    tmp = state / (LEASE_FILE + '.tmp.%d' % os.getpid())
    write_text(tmp, json.dumps(data) + '\n')
    replace_file(tmp, state / LEASE_FILE)
    return data


def clear_lease(state):
    remove(Path(state) / LEASE_FILE)


def check_lease(state, folder):
    """Refuses in one line if another folder holds a live lease; returns the lease dict or None."""
    lease = read_lease(state)
    if lease and lease_alive(lease):
        if os.path.normcase(str(Path(lease['folder']).resolve())) != os.path.normcase(str(Path(folder).resolve())):
            raise Fail('game lease held by %s (pid %d, %s, since %s)' % (
                lease['folder'], lease['pid'], lease['command'], format_since(lease['since'])))
    return lease


def finish_lease(g, folder, command, since):
    """Keeps a session lease on the running setk-started game, or clears the lease if the game is closed."""
    if g.running():
        gpid, gstarted = g.game_pid()
        if gpid:
            write_lease(g.state, folder, command, pid=gpid, started=gstarted, kind='session', since=since)
            return
    clear_lease(g.state)


def take_out_mods(mods, added, force=False, keep_skipped=False, unrecorded=True):
    """Removes entries in added that are still as setk left them (or all with force=True).
    unrecorded=False keeps folders an older setk noted without a hash (automatic recovery cannot check them).
    Returns (removed_count, skipped_names)."""
    mods, added = Path(mods), Path(added)
    removed = 0
    skipped = []
    kept_lines = []
    seen_bridge = False
    raw_lines = [l for l in (read_text(added).splitlines() if added.is_file() else []) if l]
    # Process files and links before dir: entries so test files put inside a keep=no mod are removed before hashing it.
    ordered = [l for l in raw_lines if not l.partition('\t')[2].startswith('dir:')] + [l for l in raw_lines if l.partition('\t')[2].startswith('dir:')]
    for line in ordered:
        place, _, spec = line.partition('\t')
        if not place:
            continue
        p = Path(place)
        if mods not in p.parents:
            continue
        if p.name == BRIDGE:
            seen_bridge = True
        if spec.startswith('link:'):
            want = spec[5:]
            if is_link(p):
                if force or not want or link_target(p) == want:
                    remove(p)
                    removed += 1
                else:
                    skipped.append('Mods/%s' % p.name)
                    kept_lines.append(line)
            elif p.exists():
                skipped.append('Mods/%s' % p.name)
                kept_lines.append(line)
        elif spec.startswith('dir:'):
            want = spec[4:]
            if p.is_dir() and not is_link(p):
                if force or not want or dir_sha256(p) == want:
                    remove(p)
                    removed += 1
                else:
                    skipped.append('Mods/%s' % p.name)
                    kept_lines.append(line)
        elif not spec:  # noted by an older setk: a link, or a folder with nothing to check it against
            if is_link(p) or ((force or unrecorded) and p.is_dir()):
                remove(p)
                removed += 1
            elif p.is_dir():
                skipped.append('Mods/%s' % p.name)
                kept_lines.append(line)
        else:
            if p.is_file():
                if force or file_sha256(p) == spec:
                    p.unlink()
                    removed += 1
                    for parent in p.parents:
                        if parent == mods or any(parent.iterdir()):
                            break
                        parent.rmdir()
                else:
                    skipped.append('Mods/%s' % p.relative_to(mods).as_posix())
                    kept_lines.append(line)
    if keep_skipped and kept_lines:
        write_text(added, '\n'.join(kept_lines) + '\n')
    else:
        remove(added)
    bridge = mods / BRIDGE
    if not seen_bridge and is_link(bridge):
        if force or link_target(bridge) == str((KIT / 'bridge').resolve()):
            remove(bridge)
            removed += 1
        else:
            skipped.append('Mods/' + BRIDGE)
    return removed, list(dict.fromkeys(skipped))


def restore_last_session(state, force=False):
    """Restores LastSession.sbl from LastSession.user.sbl if still as setk left it (or force=True).
    Returns 'restored', 'clean', or 'changed'."""
    state = Path(state)
    kept = state / 'LastSession.user.sbl'
    target_file = state / 'LastSession.target'
    if not kept.is_file():
        remove(target_file)
        return 'clean'
    last_path, world_name, left_sha = None, '', ''
    if target_file.is_file():
        try:
            info = json.loads(read_text(target_file))
            last_path = Path(info['path']) if info.get('path') else None
            world_name = info.get('world', '')
            left_sha = info.get('sha256', '')
        except (OSError, ValueError, TypeError):
            pass
    loaded_file = state / 'world'
    loaded_name = ''
    if loaded_file.is_file():
        loaded_path = Path(read_text(loaded_file).strip())
        loaded_name = loaded_path.name
        if not last_path:
            last_path = loaded_path.parent / 'LastSession.sbl'
    if not last_path:
        if force:
            remove(kept)
            remove(target_file)
            return 'clean'
        return 'changed'
    if not last_path.is_file():
        last_path.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(kept, last_path)
        remove(kept)
        remove(target_file)
        return 'restored'
    if force:
        shutil.copy2(kept, last_path)
        remove(kept)
        remove(target_file)
        return 'restored'
    current_sha = file_sha256(last_path)
    if current_sha == file_sha256(kept):
        remove(kept)
        remove(target_file)
        return 'clean'
    text = read_text(last_path)
    corrupt = '</MyObjectBuilder_LastSession>' not in text
    if corrupt or (left_sha and current_sha == left_sha):
        shutil.copy2(kept, last_path)
        remove(kept)
        remove(target_file)
        return 'restored'
    if not left_sha:
        names = {n for n in (world_name, loaded_name) if n}
        if any('<GameName>%s</GameName>' % escape(name) in text for name in names):
            shutil.copy2(kept, last_path)
            remove(kept)
            remove(target_file)
            return 'restored'
    return 'changed'


FRAME = re.compile(r'^img_\d+\.png$')
RECORDED = 'recording_ours'  # name and sha256 of every frame setk's own game recorded


def note_recording(roaming, state):
    """Notes the frames in Recording/ that are new since snapshot_recording(), by name and hash. Called only while
    (or right after) a game setk started records: then nobody else can have written them."""
    snap, rec = Path(state) / 'recording_before', Path(roaming) / 'Recording'
    if not snap.is_file() or not rec.is_dir():
        return
    keep = set(read_text(snap).splitlines()[1:])
    noted_file = Path(state) / RECORDED
    noted = {}
    for line in (read_text(noted_file).splitlines() if noted_file.is_file() else []):
        name, _, digest = line.partition('\t')
        noted[name] = digest
    new = []
    for p in sorted(rec.iterdir()):
        if FRAME.match(p.name) and p.name not in keep and p.is_file():
            try:
                digest = file_sha256(p)
            except OSError:
                continue
            if noted.get(p.name) != digest:
                new.append('%s\t%s\n' % (p.name, digest))
    if new:
        with open(noted_file, 'a', encoding='utf-8') as f:
            f.writelines(new)


def clean_recording(roaming, state, finish=False):
    """Deletes only the frames note_recording() noted, while each still has the content noted: whatever else is in
    Recording/ (the player's frames, from before or since) stays. Removes Recording/ on finish if setk made it and it
    is empty."""
    snap, noted_file = Path(state) / 'recording_before', Path(state) / RECORDED
    if not snap.is_file() and not noted_file.is_file():
        return False
    lines = read_text(snap).splitlines() if snap.is_file() else ['1']
    existed = bool(lines and lines[0] == '1')
    noted = {}
    for line in (read_text(noted_file).splitlines() if noted_file.is_file() else []):
        name, _, digest = line.partition('\t')
        noted.setdefault(name, set()).add(digest)
    rec = Path(roaming) / 'Recording'
    cleaned = False
    if rec.is_dir():
        for name, digests in noted.items():
            p = rec / name
            try:
                if FRAME.match(name) and p.is_file() and file_sha256(p) in digests:
                    p.unlink()
                    cleaned = True
            except OSError:
                pass
        if finish and not existed:
            try:
                if not any(rec.iterdir()):
                    rec.rmdir()
                    cleaned = True
            except OSError:
                pass
    if finish:
        remove(snap)
    remove(noted_file)
    return cleaned


def leftovers(g):
    """Human-readable list of leftovers waiting to be restored (read-only)."""
    items = []
    if g.cfg_backup.is_file():
        items.append('SpaceEngineers.cfg')
    elif (g.state / CFG_SKIPPED).is_file():
        items.append('SpaceEngineers.cfg backup (the player changed it since; setk live down --force restores it)')
    if (g.state / 'LastSession.user.sbl').is_file():
        items.append('LastSession.sbl')
    added_file = g.state / 'added'
    seen_places = set()
    mod_count = 0
    seen_bridge = False
    if added_file.is_file():
        for line in read_text(added_file).splitlines():
            place, _, content = line.partition('\t')
            if not place or place in seen_places:
                continue
            seen_places.add(place)
            p = Path(place)
            if g.mods not in p.parents:
                continue
            if p.name == BRIDGE:
                seen_bridge = True
            if is_link(p) or (not content and p.is_dir()) or (content and p.is_file()):
                mod_count += 1
    if not seen_bridge and is_link(g.mods / BRIDGE):
        mod_count += 1
    if mod_count:
        items.append('Mods/ (%d)' % mod_count)
    elif added_file.is_file():
        items.append('Mods/ notes')
    if (g.roaming / 'Storage' / ('%s_%s' % (BRIDGE, BRIDGE))).exists():
        items.append('bridge storage')
    if any((g.state / name).is_file() for name in ('recording_before', RECORDED, 'film_mode')):
        items.append('recording state')
    if (g.state / 'null-sink').is_file() or (g.state / 'display').is_file() or (g.state / 'game.pid').is_file():
        items.append('game state')
    return items


def status_line(g):
    """One-line summary of the game lease, running state, and any leftovers waiting to be restored."""
    lease = read_lease(g.state)
    alive = lease_alive(lease)
    if alive:
        lease_part = 'held by %s (pid %d, %s, since %s)' % (
            lease['folder'], lease['pid'], lease['command'], format_since(lease['since']))
    elif lease:
        lease_part = 'free (stale lease: %s, pid %d, %s, since %s)' % (
            lease['folder'], lease['pid'], lease['command'], format_since(lease['since']))
    else:
        lease_part = 'free'

    if g.running():
        game_part = 'game: running (started by setk)'
    elif g.played():
        game_part = 'game: running (not started by setk)'
    else:
        game_part = 'game: not running'

    parts = [lease_part, game_part]
    if not alive:
        found = leftovers(g)
        if found:
            parts.append('leftovers: ' + ', '.join(found))
    return '; '.join(parts)


def _leave_running(found):
    """A game setk started runs, and no live lease says whose: perhaps another kit copy's, or an older setk's."""
    print('setk: a game setk started is running without a live lease (another setk copy, or an interrupted run); '
          'not touching it%s: setk live down stops it' % (' or restoring ' + ', '.join(found) if found else ''),
          file=sys.stderr, flush=True)
    return 'running'


def recover(g, force=False):
    """Restores backups, notes and links that are still as setk left them (or all with force=True)
    when the lease is stale or absent and no game runs. It never stops a game without force: one setk started may
    belong to another kit copy, which leaves no lease here."""
    lease = read_lease(g.state)
    if not force and lease_alive(lease):
        return None
    stale = lease is not None
    found = leftovers(g)
    running = g.running()
    if not stale and not running and not found:
        return None
    if g.played():
        what = ', '.join(found) if found else 'stale lease'
        print('setk: Space Engineers is running outside setk (player is playing); not restoring %s' % what,
              file=sys.stderr, flush=True)
        return 'played'
    if not force and g.alive():
        return _leave_running(found)
    with alone(g.state / 'busy', 'recover', 0) as free:
        if not free:
            return None
        lease = read_lease(g.state)
        if not force and lease_alive(lease):
            return None
        if not force and g.alive():
            return _leave_running(found)
        stale = lease is not None
        restored = []
        skipped = []
        was_running = g.running()
        cfg_left_file = g.state / 'SpaceEngineers.cfg.left'
        cfg_matches = force or was_running
        if not cfg_matches and g.cfg_backup.is_file():
            if not g.cfg.is_file():
                cfg_matches = True
            elif cfg_left_file.is_file():
                cfg_matches = file_sha256(g.cfg) == read_text(cfg_left_file).strip()
        if was_running:  # only with force: setk live down --force
            note_recording(g.roaming, g.state)
            g.kill()
            note_recording(g.roaming, g.state)
            restored.append('stopped game')
        elif any((g.state / name).is_file() for name in ('null-sink', 'display', 'game.pid')):
            g.kill()  # no game runs (checked above, under the lock): clears what the last one left
        cfg_skipped = g.state / CFG_SKIPPED
        if g.cfg_backup.is_file():
            if cfg_matches:
                lowcfg.restore(str(g.cfg), str(g.cfg_backup))
                restored.append('SpaceEngineers.cfg')
            else:
                # The player changed it since: their settings win. The backup moves aside, where neither a later
                # setk live down nor the next session's stop restores it; only --force does.
                replace_file(g.cfg_backup, cfg_skipped)
                skipped.append('SpaceEngineers.cfg')
            remove(cfg_left_file)
        else:
            remove(cfg_left_file)
            if force and cfg_skipped.is_file():
                lowcfg.restore(str(g.cfg), str(cfg_skipped))
                restored.append('SpaceEngineers.cfg')
        if (g.state / 'LastSession.user.sbl').is_file() or (g.state / 'LastSession.target').is_file():
            last_res = restore_last_session(g.state, force=force)
            if last_res == 'restored':
                restored.append('LastSession.sbl')
            elif last_res == 'changed':
                skipped.append('LastSession.sbl')
        n_mods, mod_skipped = take_out_mods(g.mods, g.state / 'added', force=force, keep_skipped=not force, unrecorded=False)
        if n_mods:
            restored.append('Mods/ (%d removed)' % n_mods)
        skipped.extend(mod_skipped)
        bridge_storage = g.roaming / 'Storage' / ('%s_%s' % (BRIDGE, BRIDGE))
        if bridge_storage.exists():
            remove(bridge_storage)
        remove(g.state / 'film_mode')
        if (g.state / 'recording_before').is_file() or (g.state / RECORDED).is_file():
            clean_recording(g.roaming, g.state, finish=True)
            restored.append('Recording/')
        if stale:
            clear_lease(g.state)
        if not restored and not skipped and stale:
            restored.append('stale lease from %s (pid %d)' % (lease['folder'], lease['pid']))
        if restored:
            print('setk: restored from interrupted run: ' + ', '.join(restored), file=sys.stderr, flush=True)
        if skipped:
            print("setk: skipped changed leftovers (%s); kept backup — run 'setk live down --force' to restore anyway"
                  % ', '.join(skipped), file=sys.stderr, flush=True)
        return restored


def recover_if_needed(check_mods=False):
    """Cheap startup check: does nothing when no live state or leftovers exist."""
    state = shared_state()[0] / 'live'
    has_state = state.is_dir() and any((state / name).exists() for name in LEFTOVER_FILES)
    if not has_state and not check_mods:
        return None
    if has_state:
        lease = read_lease(state)
        if lease_alive(lease):
            return None
    try:
        ctx = Context()
    except Fail:
        return None
    if not (ctx.bin64 and ctx.mods and os.path.isdir(ctx.mods)):
        return None
    if not has_state and check_mods:
        mods = Path(ctx.mods)
        if not is_link(mods / BRIDGE) and not (mods.parent / 'Storage' / ('%s_%s' % (BRIDGE, BRIDGE))).exists():
            return None
    return recover(game(ctx))


def mouse_button(name):
    """1, 2 or 3 for mouse1, mouse2, mouse3 (left, middle, right); 0 for a key."""
    found = re.fullmatch(r'mouse([123])', name, re.I)
    return int(found.group(1)) if found else 0


def game(ctx):
    if WINDOWS:
        from .game_windows import WindowsGame
        return WindowsGame(ctx)
    from .game_linux import LinuxGame
    return LinuxGame(ctx)


class Game:
    defaults = {}

    def __init__(self, ctx):
        self.bin64 = Path(ctx.bin64)
        self.library = steamapps_of(ctx.bin64)  # steamapps
        self.mods = Path(ctx.mods)
        self.roaming = self.mods.parent
        # Machine-wide, not per mod: there is one game, one set of player settings.
        base, self.lasting = shared_state()
        self.state = base / 'live'
        self.state.mkdir(parents=True, exist_ok=True)
        self._adopt_legacy()
        self.low = env('LIVE_LOW', '1') == '1'
        full = {'LIVE_WIDTH': 2560, 'LIVE_HEIGHT': 1440, 'LIVE_FPS': 60}
        sizes = self.defaults if self.low else full
        self.width, self.height, self.fps = (int(env(k, sizes[k])) for k in ('LIVE_WIDTH', 'LIVE_HEIGHT', 'LIVE_FPS'))
        self.cfg = self.roaming / 'SpaceEngineers.cfg'
        self.cfg_backup = self.state / 'SpaceEngineers.cfg.user'

    def command(self):
        """The game's command line. LIVE_PULSAR=1 goes through Pulsar and its plugins, as Steam's own
        launch does when Pulsar is installed; the default starts the game bare, for a quicker boot."""
        exe = str(self.bin64 / 'SpaceEngineers.exe')
        full = ['-skipintro'] + ([] if self.low else ['-useallavailablecores'])
        if env('LIVE_VIDEO_RECORD', '0') == '1':
            full.append('-video_record')
        if env('LIVE_PULSAR', '0') != '0':
            pulsar = self.pulsar()
            return [os.path.join('..', 'Pulsar', 'Legacy.exe') if pulsar.parent == self.bin64.parent / 'Pulsar' else str(pulsar), exe] + full
        return [exe] + full

    def pulsar(self):
        """Pulsar's Legacy.exe: beside the game, or where its installer puts it (AppData/Roaming/Pulsar)."""
        places = [self.bin64.parent / 'Pulsar', self.roaming.parent / 'Pulsar']
        for place in places:
            if (place / 'Legacy.exe').is_file():
                return place / 'Legacy.exe'
        raise Fail('LIVE_PULSAR=1, but no Pulsar (Legacy.exe) in %s: install it, or leave LIVE_PULSAR unset' % ' or '.join(map(str, places)))

    def _adopt_legacy(self):
        """Carry over backups from the kit's old out/live folder so an interrupted run is still restored."""
        legacy = KIT / 'out' / 'live'
        if not legacy.is_dir() or legacy == self.state:
            return
        for name in ('SpaceEngineers.cfg.user', 'LastSession.user.sbl', 'LastSession.target', 'added', 'world'):
            src, dst = legacy / name, self.state / name
            if src.is_file() and not dst.is_file():
                shutil.copy2(src, dst)
                try:
                    src.unlink()
                except OSError:
                    pass

    def game_pid(self):
        return None, 0

    def alive(self):
        """Whether a game setk started runs or is still starting."""
        return self.running()

    def require_lasting_state(self):
        if not self.lasting:
            var = 'LOCALAPPDATA' if WINDOWS else 'XDG_STATE_HOME'
            raise Fail('cannot write lasting state folder %s: setk live refuses to start without a safe place '
                       'for SpaceEngineers.cfg and LastSession.sbl backups (make it writable or set %s)' % (lasting_state(), var))

    def start(self):
        self.require_lasting_state()
        if self.played():
            raise Fail('the game is running outside this harness; close it first')
        sync = env('LIVE_SYNC_RENDERING', '0') == '1'
        hide_hud = env('LIVE_HIDE_HUD', '0') == '1'
        gfx = env('LIVE_GFX', '')
        if self.low or sync or hide_hud or gfx:
            if not self.cfg.is_file():
                raise Fail('no %s; run the game once first' % self.cfg)
            # The game's default view (MyConstants.FIELD_OF_VIEW_CONFIG_DEFAULT): looks and shots compare
            # the same picture whatever field of view the player chose.
            extra = dict(self.low_settings(), FieldOfView='70')
            if sync:
                extra['SyncRendering'] = 'True'
            if hide_hud:
                extra['HudState'] = '0'
                extra['ShowCrosshair2'] = '2'
                extra['HudWarnings'] = 'False'
            base = lowcfg.NORMAL if gfx == 'normal' else (lowcfg.LOW if (gfx == 'low' or self.low) else {})
            missing = lowcfg.apply(str(self.cfg), str(self.cfg_backup), extra, base=base, insert=sync or hide_hud)
            self._warn_missing_cfg(missing)
            self.record_cfg_left()
        self.launch()

    def _warn_missing_cfg(self, missing):
        if not missing:
            return
        names = sorted(missing)
        key = ','.join(names)
        marker = self.state / 'missing_cfg_keys.txt'
        if marker.is_file() and marker.read_text(encoding='utf-8').strip() == key:
            return
        marker.parent.mkdir(parents=True, exist_ok=True)
        marker.write_text(key + '\n', encoding='utf-8')
        print('setk: SpaceEngineers.cfg has no key%s: %s (low settings may not apply)' % ('s' if len(names) != 1 else '', ', '.join(names)), flush=True)

    def record_cfg_left(self):
        """Records the hash of SpaceEngineers.cfg as setk left it, so auto-restore never overwrites later player edits."""
        if self.cfg.is_file() and self.cfg_backup.is_file():
            write_text(self.state / 'SpaceEngineers.cfg.left', file_sha256(self.cfg) + '\n')

    def stop(self):
        """Stops the game this harness started (never one the player did) and restores their settings."""
        self.kill()
        if not self.played():  # a running game would write its config over the restored one
            lowcfg.restore(str(self.cfg), str(self.cfg_backup))
            remove(self.state / 'SpaceEngineers.cfg.left')

    def newest_log(self):
        logs = list(self.roaming.glob('SpaceEngineers_*.log'))
        return max(logs, key=lambda p: p.stat().st_mtime) if logs else None

    def say(self, text):
        self.key('Return')
        time.sleep(.6)
        self.type(text)
        time.sleep(.3)
        self.key('Return')
        time.sleep(1)

    def shot(self, path, scale):
        png.save(path, *png.shrink(*self.frame(), scale))

    # Keys and mouse buttons held down by setk do hold until release: hold_one(name, down, x, y) does one. A hold_one that
    # raises has left its key up.
    held = ()

    def is_held(self, name):
        return name.lower() in (h.lower() for h in self.held)

    def hold(self, chord, x=None, y=None):
        """Keys and mouse buttons (mouse1-3, numbered as click numbers them) go down and stay down."""
        try:
            for name in chord.split('+'):
                if not self.is_held(name):
                    self.hold_one(name, True, x, y)
                    self.held += (name,)
        finally:
            if not self.held:
                self.let_go()

    def release(self, chord=''):
        """Lets go of these, or of all that are held. Every one is tried, whatever the others do."""
        names = list(dict.fromkeys(n.lower() for n in chord.split('+'))) if chord else [h.lower() for h in reversed(self.held)]
        missing = [n for n in names if not self.is_held(n)]
        if missing:
            raise Fail('%s %s not held (held: %s)' % ('+'.join(missing), 'is' if len(missing) == 1 else 'are', '+'.join(self.held) or 'nothing'))
        failed = []
        try:
            for name in names:
                mine = next(h for h in self.held if h.lower() == name)
                try:
                    self.hold_one(mine, False)
                except Fail as e:
                    failed.append(str(e))
                finally:
                    self.held = tuple(h for h in self.held if h != mine)
        finally:
            if not self.held:
                self.let_go()
        if failed:
            raise Fail('; '.join(failed))

    def let_go(self):
        """What follows the last release: the player's window back, on Windows."""

    @staticmethod
    def wait(done, seconds):
        for _ in range(int(seconds * 2)):
            if done():
                return True
            time.sleep(.5)
        return bool(done())
