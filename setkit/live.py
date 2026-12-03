"""setk live <command>: boot Space Engineers into the mod's test world and report what the game made of
the mod. The mod is described by its setk.ini (setk how setk.ini). Commands:

  up            deploy, build the world if missing, boot, load it (waits for the load gate)
  down          stop the game, give the player back their graphics settings and LastSession,
                and take the probe back out of the Mods folder
  reload        load the changed mod into the running game: deploy, fresh world, no restart
                (starts the game when it is not up; LT_COLD=1 restarts it)
  world         rebuild the test world from the source save
  deploy        pack or copy the mod (and the probe, with LT_PROBE=1) into the Mods folder
  e2e           fresh world + probe, boot, wait for the probe's DONE, report, stop; exit 1 on any FAIL
  test [name]   the mod's scenarios: text files of setk do commands (top of scenarios.py)
  errors [n]    compile errors, exceptions and the mod's own errors in this session's log
  log [n]       the mod's own log lines
  probe         the probe's lines
  shot [name] [scale]   a screenshot (PNG in out/setk)
  say <text>    type into chat
  key <chord> [ms]      press keys, e.g. ctrl+shift+t
  click <x> <y> [button]   click in the game window
  status        what is running, which log, which world

LT_MOD=local (default: this repository) | workshop (the published copy, via Mods/LT.<id>) |
none (no mod: the control run). LT_PROBE=1 adds the probe to up. LT_BRIDGE=0 leaves out the bridge mod
that setk do talks to; LT_BRIDGE_DIR uses another copy of it. LT_IDLE (30): minutes without a command after
which a game left up is stopped. LT_SETTLE (10): seconds
a world without the bridge gets to settle. LIVE_CONTINUE_Y (5139): the height of the menu's Continue button, in
ten-thousandths of the screen. LT_PROFILE, LT_SOURCE, LT_SAVES and LT_OFFLINE_ID choose the save profile
and source world. LIVE_* variables: the top of game_linux.py and game_windows.py.
"""
import hashlib
import os
import re
import shutil
import subprocess
import sys
import time
from pathlib import Path
from xml.sax.saxutils import escape

from . import faults, world
from .common import (APP, KIT, WINDOWS, Context, Fail, alone, build_errors, dotnet_build, is_link, link_folder, read_text, remove,
                     wait_for_load)
from .game import env, game

BRIDGE = 'SETestKitBridge'
RENDER_CRASH = 'Exception in render!'
CRASH = re.compile('MyInitializer\\.OnCrash|' + RENDER_CRASH)
PREFIX = re.compile(r'^[0-9-]+ [0-9:.]+ - Thread: +[0-9]+ -> +')


class RendererCrashed(Fail):
    """The game's renderer sometimes loses the graphics device while it starts. The next start works."""


def distinct(lines, limit):
    return list(dict.fromkeys(PREFIX.sub('', line)[:240] for line in lines))[:limit]


class Live:
    def __init__(self):
        self.ctx = ctx = Context().need_mod().need_game(mods=True)
        self.game = game(ctx)
        self.mods = Path(ctx.mods)
        self.name = ctx.cfg('mod', 'name', ctx.root.name)
        self.project = ctx.cfg('mod', 'project')
        self.folder = ctx.cfg('mod', 'folder', Path(self.project).stem)
        if not self.folder:
            raise Fail('setk.ini: [mod] needs project= (an MDK2 project) or folder= (with copy=)')
        self.workshop_id = ctx.cfg('mod', 'workshop')
        self.probe_dir = ctx.cfg_path('probe', 'dir')
        self.inject = ctx.cfg('probe', 'mode', 'inject') != 'mod'
        self.tag = ctx.cfg('probe', 'tag', self.folder + 'Probe')
        self.with_probe = env('LT_PROBE', '0') == '1'
        self.which = env('LT_MOD', ctx.cfg('mod', 'load', 'local'))
        if self.which not in ('local', 'workshop', 'none'):
            raise Fail('LT_MOD is local, workshop or none')
        if self.which == 'workshop' and not self.workshop_id:
            raise Fail('setk.ini: [mod] workshop= is needed for LT_MOD=workshop')

        # With Steam closed a bare launch plays as the offline user, whose saves are a folder of their
        # own. With Steam running it signs in as the Steam user and Continue Game reads that user's
        # LastSession.sbl, so the test world sits beside the player's, and LastSession.sbl is swapped
        # for the load and put back straight after.
        all_saves = self.game.roaming / 'Saves'
        source = ctx.cfg('world', 'source', 'ToastyBugs')
        found = sorted(all_saves.glob('*/' + source))
        saves = Path(env('LT_SAVES')) if env('LT_SAVES') else (found[0].parent if found else None)
        self.source = Path(env('LT_SOURCE')) if env('LT_SOURCE') else (saves / source if saves else all_saves / '*' / source)
        if env('LT_PROFILE'):
            self.profile = Path(env('LT_PROFILE'))
        elif saves and self.game.steam_running():
            self.profile = saves
        else:
            self.profile = all_saves / env('LT_OFFLINE_ID', '1234567891011')
        self.world = self.profile / ctx.cfg('world', 'name', re.sub('[^A-Za-z0-9]', '', self.name) + 'Live')
        self.last = self.profile / 'LastSession.sbl'
        self.kept = self.game.state / 'LastSession.user.sbl'
        self.with_bridge = env('LT_BRIDGE', '1') == '1'
        self.busy = self.game.state / 'busy'    # held by the setk that is using the game
        self.used = self.game.state / 'used'    # touched by every command: how long a game has sat idle
        self.loaded = self.game.state / 'world'  # the world the game was started with
        self.seen = self.game.state / 'seen'    # how much of the log has been reported
        self.added = self.game.state / 'added'  # what runs put in the Mods folder that does not belong there

    # --- mods ----------------------------------------------------------------------------------------

    def extras(self):
        for entry in self.ctx.cfg_list('mods', 'extra'):
            name, _, path = entry.partition('=')
            yield name.strip(), self.ctx.path(path.strip() or name.strip())

    def world_mods(self):
        """Every mod the world loads, in load order: the mod, its probe (mode=mod), extras, dependencies."""
        mods = {'local': [self.folder], 'workshop': ['LT.' + self.workshop_id], 'none': []}[self.which]
        if self.with_probe and self.probe_dir and not self.inject:
            mods.append(self.tag)
        mods += [name for name, _ in self.extras()] + ['LT.' + i for i in self.ctx.cfg('mods', 'workshop').split()]
        return mods + ([BRIDGE] if self.with_bridge else [])

    def link_dependencies(self):
        links = list(self.extras()) + ([(BRIDGE, Path(env('LT_BRIDGE_DIR', KIT / 'bridge')))] if self.with_bridge else [])
        ids = self.ctx.cfg('mods', 'workshop').split() + ([self.workshop_id] if self.which == 'workshop' else [])
        for item in ids:
            links.append(('LT.' + item, self.game.library / 'workshop' / 'content' / APP / item))
        for name, path in links:
            if not path.is_dir():
                raise Fail('%s is not at %s (a Workshop item: subscribe once)' % (name, path))
            if name == BRIDGE or not os.path.lexists(self.mods / name):
                self.note(self.mods / name)
            link_folder(self.mods / name, path)

    def note(self, place, text=b''):
        """Remembers a link, a file (by its content) or the mod's folder, for take_out."""
        with open(self.added, 'a', encoding='utf-8') as f:
            f.write('%s\t%s\n' % (place, hashlib.sha256(text).hexdigest() if text else ''))

    def put(self, source, place):
        """Adds test code to a mod."""
        place.parent.mkdir(parents=True, exist_ok=True)
        place.write_bytes(source.read_bytes())
        self.note(place, source.read_bytes())

    def take_out(self):
        """Takes everything noted out of the Mods folder again, whichever mod it was for: mods are published from there."""
        for line in read_text(self.added).splitlines() if self.added.is_file() else []:
            place, _, content = line.partition('\t')
            place = Path(place)
            if self.mods not in place.parents:
                continue
            if is_link(place) or (not content and place.is_dir()):
                remove(place)
            elif content and place.is_file() and hashlib.sha256(place.read_bytes()).hexdigest() == content:
                place.unlink()
                for parent in place.parents:
                    if parent == self.mods or any(parent.iterdir()):
                        break
                    parent.rmdir()
        remove(self.added)

    @staticmethod
    def script_folder(mod):
        """The top script folder: the game compiles each Data/Scripts/<folder> separately."""
        scripts = Path(mod) / 'Data' / 'Scripts'
        folders = sorted(p.name for p in scripts.iterdir() if p.is_dir()) if scripts.is_dir() else []
        return folders[0] if folders else None

    def probe_files(self):
        """(source, path inside the mod) of every file the probe adds."""
        folder = self.script_folder(self.probe_dir)
        for f in sorted((self.probe_dir / 'Data').rglob('*')):
            if f.is_file():
                yield f, f.relative_to(self.probe_dir)
        yield KIT / 'probe' / 'ProbeBase.cs', Path('Data', 'Scripts', folder, 'SETestKit', 'ProbeBase.cs')

    def deploy_probe(self):
        if not self.probe_dir or not self.script_folder(self.probe_dir):
            raise Fail('setk.ini [probe] dir (%s) has no Data/Scripts/<folder>' % self.probe_dir)
        dest = self.mods / (self.folder if self.inject else self.tag)
        if self.inject:
            mine, theirs = self.script_folder(dest), self.script_folder(self.probe_dir)
            if mine != theirs:
                raise Fail("probe scripts are in Data/Scripts/%s but the mod's are in Data/Scripts/%s: the game would "
                           'compile them apart (mode=inject needs the same folder)' % (theirs, mine))
        else:
            remove(dest)
        for source, relative in self.probe_files():
            self.put(source, dest / relative)

    def command_files(self):
        """(source, place) of the mod's own setk do commands, compiled into it for the run (probe/ModCommands.cs)."""
        mine = sorted(self.ctx.path(self.ctx.cfg('live', 'commands', 'tests/live/commands')).glob('*.cs'))
        dest = self.mods / self.folder
        scripts = self.script_folder(dest) if mine and dest.is_dir() and not is_link(dest) else None
        for f in [KIT / 'probe' / 'ModCommands.cs'] + mine if scripts else []:
            yield f, dest / 'Data' / 'Scripts' / scripts / 'SETestKitCommands' / f.name

    def deploy(self):
        if self.which == 'local':
            dest = self.mods / self.folder
            if self.ctx.cfg('mod', 'keep') == 'no':
                self.note(dest)
            remove(dest)
            if self.project:
                # As an environment variable MSBuild reads as a property: a Mods path with spaces survives.
                code, out = dotnet_build(self.ctx.path(self.project), env={'MdkArguments': '-output "%s"' % self.mods})
                if code or not (dest / 'Data').is_dir():
                    raise Fail("the MDK2 build did not pack %s (is the project named '%s'?)\n%s" % (
                        dest, self.folder, '\n'.join(build_errors(out, self.ctx.root)[:20]) or out[-2000:]))
            else:
                names = self.ctx.cfg('mod', 'copy', 'Data Models Textures Audio metadata.mod modinfo.sbmi thumb.jpg thumb.png')
                dest.mkdir(parents=True)
                for name in names.split():
                    source = self.ctx.root / name
                    if source.is_dir():
                        shutil.copytree(source, dest / source.name)
                    elif source.is_file():
                        shutil.copy2(source, dest)
                if not (dest / 'Data').is_dir():
                    raise Fail('nothing deployed: [mod] copy= found no Data in %s' % self.ctx.root)
        if self.with_probe and (self.which == 'local' or not self.inject):
            self.deploy_probe()
        if self.with_bridge and self.which == 'local':
            for source, place in self.command_files():
                self.put(source, place)
        return 'deployed %s' % ', '.join(self.world_mods())

    # --- world and session -----------------------------------------------------------------------------

    def build_world(self):
        if not self.source.is_dir():
            raise Fail('no source world %s ([world] source, LT_SOURCE)' % self.source)
        copy = []
        for entry in self.ctx.cfg_list('world', 'copy'):
            relative, _, source = entry.partition('=')
            copy.append('%s=%s' % (relative.strip(), self.ctx.path(source.strip())))
        built = world.build(self.source, self.world, self.world_mods(), self.ctx.cfg_path('world', 'grids'),
                            self.ctx.cfg_list('world', 'set'), copy)
        cached = self.binary_sector()
        if cached.is_file():
            shutil.copyfile(cached, self.sector(binary=True))
        return built

    def sector(self, binary=False):
        return self.world / ('SANDBOX_0_0_0_.sbs' + ('B5' if binary else ''))

    def binary_sector(self):
        """Where the binary copy of this exact sector is kept. The game writes it when it first loads a world,
        and without one asks about an "outdated file format" and loads the world twice."""
        exe = (self.game.bin64 / 'SpaceEngineers.exe').stat()
        key = hashlib.sha256(self.sector().read_bytes() + ('%d %d' % (exe.st_size, exe.st_mtime)).encode()).hexdigest()[:24]
        return self.game.state / 'sectors' / (key + '.sbsB5')

    def keep_binary_sector(self):
        cached, made = self.binary_sector(), self.sector(binary=True)
        if made.is_file() and not cached.is_file():
            cached.parent.mkdir(exist_ok=True)
            for old in sorted(cached.parent.iterdir(), key=lambda f: f.stat().st_mtime)[:-9]:
                old.unlink()
            shutil.copyfile(made, cached)

    def keep_last(self):
        if not self.last.is_file():
            raise Fail('no %s to point at the test world; run the game once in this profile' % self.last)
        if not self.kept.is_file() or not self.last_is_test():
            shutil.copy2(self.last, self.kept)

    def last_is_test(self):
        """Whether the game's Continue leads to a test world."""
        ours = {self.world.name, Path(read_text(self.loaded)).name if self.loaded.is_file() else ''}
        return any('<GameName>%s</GameName>' % escape(name) in read_text(self.last) for name in ours)

    def point_last(self):
        self.keep_last()
        with open(self.last, encoding='utf-8-sig', newline='') as f:
            text = f.read()
        for tag, value in (('Path', self.game.game_path(self.world)), ('GameName', self.world.name), ('RelativePath', self.world.name)):
            text = re.sub('<%s>[^<]*</%s>' % (tag, tag), lambda m: '<%s>%s</%s>' % (tag, escape(value), tag), text)
        with open(self.last, 'w', encoding='utf-8', newline='') as f:
            f.write(text)

    def restore_last(self):
        """Once the world has loaded, and again when the game stops: it records the test world at every save."""
        if self.kept.is_file() and self.last_is_test():
            shutil.copy2(self.kept, self.last)

    def stop(self):
        self.game.stop()
        self.restore_last()
        remove(self.kept)
        self.take_out()
        remove(self.bridge_storage())

    # --- the bridge (setk do) ------------------------------------------------------------------------

    def bridge_storage(self):
        """The game keeps a local mod's files in Storage/<mod folder>_<script folder>."""
        return self.game.roaming / 'Storage' / ('%s_%s' % (BRIDGE, BRIDGE))

    def need_own_world(self):
        """One game serves every mod: a command must not land in another mod's world."""
        loaded = read_text(self.loaded) if self.loaded.is_file() else ''
        if self.game.running() and loaded not in ('', str(self.world)):
            raise Fail('the game is up with another world, %s: setk live down first' % Path(loaded).name)

    def need_bridge(self):
        if not self.game.running():
            raise Fail('the game is not up: setk live up')
        self.need_own_world()
        if not (self.bridge_storage() / 'ready.txt').is_file():
            raise Fail('the bridge is not answering (LT_BRIDGE=0, or the world is still loading): setk live errors')
        self.used.touch()

    def need_alive(self, doing):
        """A crashed game stays behind with a dialog, answering nothing: it is stopped and reported here."""
        crashed = CRASH.search(self.unseen()[0])
        if crashed and self.game.running():
            self.stop()
        if crashed or not self.game.running():
            raise Fail('\n'.join(['the game crashed %s%s' % (doing, ' and was stopped' if crashed else '')] + self.new_faults()))

    def wait_ready(self, seconds=120):
        """Waits until the bridge says the session is playable."""
        ready = self.bridge_storage() / 'ready.txt'
        for _ in range(int(seconds * 5)):
            if ready.is_file():
                return
            self.need_alive('while loading the world')
            time.sleep(.2)
        raise Fail('the world did not become playable: setk live errors, setk live shot')

    def use(self, version):
        """Chooses which version of the mod (as LT_MOD does) the next world loads."""
        self.which = version
        if self.game.running():
            self.link_dependencies()
            self.deploy()

    def upgrade(self):
        """Loads the saved world again with this repository's code in place of the published version."""
        if self.which != 'workshop':
            raise Fail('upgrade needs the published version loaded first: LT_MOD=workshop setk live up, or a scenario')
        published, self.which = 'LT.' + self.workshop_id, 'local'
        self.deploy()
        world.set_mods(self.world, self.world_mods())
        # The game names a mod's world storage <mod>_<script folder>. Published and local copies have different names.
        for folder in (self.world / 'Storage').glob(published + '_*'):
            folder.rename(folder.with_name(self.folder + folder.name[len(published):]))
        self.reload_session()

    def reload_session(self):
        """Loads the world again from disk inside the running game, with the mods' scripts compiled anew."""
        self.need_bridge()
        storage = self.bridge_storage()
        (storage / 'ready.txt').unlink()
        self.keep_last()  # the game records the test world as the last session
        try:
            (storage / 'cmd.tmp').write_text('@reload\nreload\n')
            (storage / 'cmd.tmp').replace(storage / 'cmd.txt')
            self.wait_ready()
        finally:
            self.restore_last()
        remove(storage / 'res-reload.txt')

    def watch(self):
        """Stops a game nobody has asked anything of for a while (started by up, in the background)."""
        idle = 60 * float(env('LT_IDLE', '30'))
        mine = self.loaded.stat().st_mtime  # written at each start: a later game has its own watch
        while self.loaded.stat().st_mtime == mine:
            with alone(self.busy, 'watch', 0) as free:
                # Also when it was closed or crashed: its test code is still in the Mods folder.
                if free and self.loaded.stat().st_mtime == mine and (
                        not self.game.running() or time.time() - self.used.stat().st_mtime > idle):
                    self.stop()
                    return
            time.sleep(30)

    def start_watch(self):
        if env('LT_IDLE', '30') == '0':
            return
        detached = {'creationflags': 0x00000208} if WINDOWS else {'start_new_session': True}  # DETACHED, own group
        subprocess.Popen([sys.executable, str(KIT / 'setk'), 'live', 'watch'], cwd=str(self.ctx.root), env=dict(os.environ, SETK_CONFIG=str(self.ctx.config)),
                         stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, **detached)

    def load(self, since):
        """Main menu, Continue Game, and the one notice a fresh world raises (its file format is "outdated"
        until the game has written the binary copy). The session path is checked the moment the game
        names it: anything but the test world is the player's, and stops the game before it can save."""
        ours = 'Loading session: '
        wanted = '\\%s\\%s' % (self.profile.name, self.world.name)
        log = None
        for _ in range(120):
            log = self.game.newest_log()
            text = read_text(log) if log and log.stat().st_mtime >= since else ''
            if RENDER_CRASH in text:
                break
            if 'MyConfig.Save() - END' in text:
                time.sleep(4)
                break
            time.sleep(1)
        clicks = answered = 0
        for i in range(241):
            text = read_text(log) if log else ''
            if RENDER_CRASH in text:  # it stays open, frozen, and never loads anything
                raise RendererCrashed("the game's renderer crashed while starting, twice: %s" % log)
            sessions = [line.strip() for line in text.splitlines() if ours in line]
            if sessions:
                if not all(s.endswith(wanted) for s in sessions):
                    raise Fail('stopped: the game loaded %s instead of the test world' % sessions[-1].split(ours)[1])
            elif i % 20 == 0 and clicks < 4:
                # A click that lands while the menu is still settling (a busy machine) does nothing:
                # click again until the game names the session it is loading.
                width, height = self.game.size()
                self.game.click(width // 10, height * int(env('LIVE_CONTINUE_Y', '5139')) // 10000)
                clicks += 1
            if 'Session loaded' in text:
                return
            if answered < 5 and len(sessions) == 1 and 'MyLoadingNeedXMLException' in text and i % 3 == 0:
                self.game.key('Return')
                answered += 1
            if not self.game.running():
                break
            time.sleep(1)
        raise Fail('the world did not load, game stopped: %s' % log)

    def up(self):
        if self.game.running():
            self.need_own_world()
            print('already up: %s' % self.game.newest_log())
            return
        if self.game.played():
            raise Fail('the game is running outside this harness; close it first')
        if not self.game.low or 'SETK_MAX_LOAD' in os.environ:  # at low settings it yields to everything else
            wait_for_load('booting the game')
        begun = time.time()
        try:
            self.boot()
        except RendererCrashed:
            self.boot()
        self.restore_last()
        self.start_watch()
        self.started('up', begun)

    def boot(self):
        begun = time.time()
        try:
            self.link_dependencies()
            if self.world.is_dir():
                world.set_mods(self.world, self.world_mods())
            else:
                self.build_world()
            self.deploy()
            self.point_last()
            since = time.time()
            remove(self.bridge_storage())
            self.used.touch()
            self.loaded.write_text(str(self.world), encoding='utf-8')
            self.game.start()
            self.load(since)
            self.keep_binary_sector()
            if self.with_bridge:
                self.wait_ready()
            else:
                time.sleep(float(env('LT_SETTLE', '10')))
        except BaseException as e:
            # A game left at the menu must not be handed the player's LastSession.sbl back: stop it first.
            log = self.game.newest_log()
            self.stop()
            if log and log.stat().st_mtime >= begun and not isinstance(e, RendererCrashed):
                print('\n'.join(self.errors(8)))
            raise

    def reload(self):
        """The changed mod in a fresh world, in the running game when there is one."""
        self.need_own_world()
        if env('LT_COLD', '0') == '1' or not self.game.running() or not (self.bridge_storage() / 'ready.txt').is_file():
            self.stop()
            self.up()
            return
        begun = time.time()
        self.new_faults()
        self.link_dependencies()
        self.deploy()
        self.build_world()
        self.reload_session()
        self.started('reloaded', begun)

    def started(self, what, begun):
        print('%s in %ds' % (what, time.time() - begun))
        for line in self.new_faults():
            print(line)

    # --- reading the log -------------------------------------------------------------------------------

    def lines(self):
        log = self.game.newest_log()
        return read_text(log).splitlines() if log else []

    def faults(self, text=None):
        """Compile errors, crashes and exceptions, each once (faults.py), and lines the mod calls errors."""
        return faults.find('\n'.join(self.lines()) if text is None else text, self.ctx.cfg('log', 'errors'))

    def errors(self, limit=12):
        failed = distinct((line for line in self.lines() if re.search(r'\[%s\] (FAIL|ERR)' % re.escape(self.tag), line)), limit)
        return failed + faults.describe([f for f in self.faults() if '[%s]' % self.tag not in f[0]], limit)

    def new_faults(self):
        """The faults logged since this was last asked, so each command reports what broke during it."""
        text, log, end = self.unseen()
        if log:
            self.seen.write_text('%s %d' % (log.name, end))
        return faults.describe([f for f in self.faults(text) if '[%s]' % self.tag not in f[0]])

    def unseen(self):
        """(log text since new_faults last ran, the log, where the text ends)."""
        log = self.game.newest_log()
        if not log:
            return '', None, 0
        name, _, offset = read_text(self.seen).partition(' ') if self.seen.is_file() else ('', '', '')
        start = int(offset) if name == log.name and int(offset) <= log.stat().st_size else 0
        with open(log, 'rb') as f:
            f.seek(start)
            data = f.read()
        data = data[:data.rfind(b'\n') + 1]  # a line still being written waits for next time
        return data.decode('utf-8', 'replace'), log, start + len(data)

    def log(self, limit=60):
        pattern = re.compile(r'%s|\[%s\]' % (self.ctx.cfg('log', 'mine') or re.escape(self.name), re.escape(self.tag)))
        return distinct((line for line in self.lines() if pattern.search(line)), limit)

    def report(self):
        mark = '[%s] ' % self.tag
        return [line[line.index(mark):] for line in self.lines() if mark in line]

    def e2e(self):
        """Exit 0 only when the scripts compiled, nothing threw, and the probe finished (DONE) without a
        FAIL or ERR line. Known defects (DEFECT lines) do not fail the run."""
        if self.game.running() or self.game.played():
            raise Fail('the game is already up; setk live down first')
        if not self.probe_dir:
            raise Fail('setk.ini has no [probe] dir; e2e needs a probe')
        self.with_probe = True
        self.build_world()
        try:
            self.up()
            for _ in range(int(self.ctx.cfg('probe', 'timeout', '180'))):
                if any('] DONE' in line for line in self.report()) or not self.game.running():
                    break
                time.sleep(1)
            report, log = self.report(), self.game.newest_log()
            compiled = not any(re.search(r'Compilation of .* failed|error CS[0-9]+', line) for line in self.lines())
            thrown = faults.describe([f for f in self.faults() if '[%s]' % self.tag not in f[0]], 20)
        finally:
            self.stop()
        print('\n'.join(report))
        if thrown:
            print('--- errors\n' + '\n'.join(thrown))
        saved = self.ctx.state / 'e2e-last.log'
        shutil.copyfile(log, saved)
        (self.ctx.state / 'e2e-report.txt').write_text('\n'.join(report) + '\n', encoding='utf-8')
        problem = ('the scripts did not compile' if not compiled else
                   'the probe never finished' if not any('] DONE' in line for line in report) else
                   'a check failed' if any(re.search(r'\] (FAIL|ERR)', line) for line in report) else
                   'the game or the mod threw' if thrown else None)
        if problem:
            print('E2E FAILED: %s (see %s)' % (problem, saved))
            return 1
        print('E2E PASSED (%d known defects reproduced)' % sum('] DEFECT' in line for line in report))
        return 0

    def status(self):
        state = 'running' if self.game.running() else 'running, but not started by setk' if self.game.played() else 'not running'
        print('mod      %s (%s), Mods/%s, LT_MOD=%s' % (self.name, self.ctx.root, self.folder, self.which))
        print('world    %s (from %s)' % (self.world, self.source))
        print('game     %s' % state)
        print('log      %s' % self.game.newest_log())


def main(argv):
    if not argv or argv[0] in ('help', '-h', '--help'):
        print(__doc__)
        return 0
    command, args = argv[0], argv[1:]
    needs = {'say': 1, 'key': 1, 'click': 2}
    known = ('up', 'down', 'reload', 'world', 'deploy', 'e2e', 'errors', 'log', 'probe', 'shot', 'say', 'key', 'click', 'status', 'watch', 'test')
    if command not in known or len(args) < needs.get(command, 0):
        raise Fail('usage: setk live %s (setk live help)' % '|'.join(known))
    live = Live()
    if command in ('watch', 'status', 'errors', 'log', 'probe'):  # these only look, or wait for their own moment
        return run(live, command, args)
    with alone(live.busy, 'setk live %s in %s' % (' '.join(argv), live.ctx.root)):
        return run(live, command, args)


def run(live, command, args):
    if command == 'up':
        live.up()
    elif command == 'down':
        live.stop()
        print('down')
    elif command in ('reload', 'watch'):
        getattr(live, command)()
    elif command == 'world':
        live.link_dependencies()
        print(live.build_world())
    elif command == 'deploy':
        live.with_bridge = live.with_bridge and live.game.running()  # no test code for a game that is not there
        print(live.deploy())
    elif command == 'e2e':
        return live.e2e()
    elif command == 'test':
        from . import scenarios
        return scenarios.main(live, args)
    elif command in ('errors', 'log'):
        print('\n'.join(getattr(live, command)(*map(int, args[:1]))))
    elif command == 'probe':
        print('\n'.join(live.report()))
    elif command == 'shot':
        path = live.ctx.state / ((args[0] if args else 'shot') + '.png')
        live.game.shot(str(path), float(args[1]) if len(args) > 1 else 0.35)
        print(path)
    elif command == 'say':
        live.game.say(args[0])
    elif command in ('key', 'click'):
        getattr(live.game, command)(*args)
    else:
        live.status()
    return 0
