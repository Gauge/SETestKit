"""setk live <command>: boot Space Engineers into the mod's test world and report what the game made of
the mod. The mod is described by its setk.ini (setk how setk.ini). Commands:

  up            deploy, build the world if missing, boot, load it (waits for the load gate)
  down [--force]  stop the game, give the player back their graphics settings and LastSession,
                and take test code back out of the Mods folder (--force restores changed backups too)
  reload        load the changed mod into the running game: deploy, fresh world, no restart
                (starts the game when it is not up; LT_COLD=1 restarts it)
  world         rebuild the test world from the source save
  deploy        pack or copy the mod into the Mods folder
  test [name]   the mod's scenarios: text files of setk do commands (setk how scenarios)
  do "<commands>"   setk do, in the game even when the engine has this mod up too
  errors [n]    compile errors, exceptions and the mod's own errors in this session's log
  log [n]       the mod's own log lines
  shot [name] [scale]   a screenshot (PNG in out/setk)
  say <text>    type into chat
  key <chord> [ms]      press keys, e.g. ctrl+shift+t
  click <x> <y> [button]   click in the game window
  status        one line: lease (free or held by whom since when), game state, and any leftovers

Lease and recovery: one mod folder uses the real game at a time (a lease recording folder, pid,
command and start time). A second setk live from another folder while the holder is alive refuses
in one line naming the holder. If a run is interrupted or killed (for example SIGKILL), its lease
becomes stale and the next setk live, deploy, publish or doctor command restores SpaceEngineers.cfg,
LastSession.sbl, Mods/ links and test code, and recording leftovers — only for items still exactly
as setk left them. Changed items are left alone with their backups kept (run 'setk live down --force'
to restore anyway). While any game runs, nothing is restored or touched: one the player started, or
one setk started (perhaps from another setk copy); only setk live down stops it.

LT_MOD               local (default: this repository), workshop (the published copy) or none (no mod: the control run)
LT_BRIDGE=0          without the mod that setk do talks to; LT_BRIDGE_DIR: another copy of it
LT_IDLE (30)         minutes without a command after which a game left up is stopped
LT_SETTLE (10)       seconds a world without the bridge gets to settle
LIVE_CONTINUE_Y (5139)   the height of the menu's Continue button, in ten-thousandths of the screen
LT_PROFILE, LT_SOURCE, LT_SAVES, LT_OFFLINE_ID   the save profile and source world
LT_NO_PLANET=1       build a space world without adding Earth (used by setk effect film)
LIVE_*               the top of game_linux.py and game_windows.py; LIVE_VIDEO_RECORD, LIVE_SYNC_RENDERING, LIVE_HIDE_HUD, LIVE_GFX for filming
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
from xml.sax.saxutils import escape

from . import faults, screen, world
from .common import (APP, KIT, WINDOWS, Context, Fail, alone, build_errors, dotnet_build, inside, is_link, link_folder, mdk_projects, read_text, remove,
                     replace_file, wait_for_load, write_text)
from .game import (BRIDGE, check_lease, clean_recording as _clean_recording, note_recording as _note_recording, clear_lease, dir_sha256, env, file_sha256,
                   finish_lease, game, lease_alive, recover, status_line, take_out_mods, write_lease)
RENDER_CRASH = 'Exception in render!'
CRASH = re.compile('MyInitializer\\.OnCrash|' + RENDER_CRASH)
PREFIX = re.compile(r'^[0-9-]+ [0-9:.]+ - Thread: +[0-9]+ -> +')
# A level place on the game's Earth, from its centre, and which way a player stands there.
GROUND, FORWARD, UP = (-31979.7, -3362.8, 51790.0), (-0.0289827, 0.9984773, 0.0469365), (-0.5245947, -0.0551637, 0.8495631)


class RendererCrashed(Fail):
    """The game's renderer sometimes loses the graphics device while it starts. The next start works."""


def distinct(lines, limit):
    return list(dict.fromkeys(PREFIX.sub('', line)[:240] for line in lines))[:limit]


class Live:
    mode = 'offline'    # no players join: sim.py
    command, what = 'live', 'the game'    # setk <command>, and what it runs
    broke = ()    # what the last start or reload reported
    inbox = 'cmd.txt'   # where the bridge finds commands
    workshop_ids = True     # LT.<id> mods carry their Workshop id (world.with_mods)

    def __init__(self):
        self.ctx = ctx = self.context()
        self.game = self.runs_in(ctx)
        self.mods = self.game.mods
        self.name = ctx.cfg('mod', 'name', ctx.root.name)
        self.project = ctx.cfg('mod', 'project')
        self.folder = ctx.cfg('mod', 'folder', Path(self.project).stem)
        if not self.folder:
            raise Fail('setk.ini: [mod] needs project= (an MDK2 project) or folder= (a plain mod)')
        self.workshop_id = ctx.cfg('mod', 'workshop')
        self.which = env('LT_MOD', ctx.cfg('mod', 'load', 'local'))
        if self.which not in ('local', 'workshop', 'none'):
            raise Fail('LT_MOD is local, workshop or none')
        if self.which == 'workshop' and not self.workshop_id:
            raise Fail('setk.ini: [mod] workshop= is needed for LT_MOD=workshop')

        self.find_world()
        self.with_bridge = env('LT_BRIDGE', '1') == '1'
        self.busy = self.game.state / 'busy'    # held by the setk that is using the game
        self.used = self.game.state / 'used'    # touched by every command: how long a game has sat idle
        self.loaded = self.game.state / 'world'  # the world the game was started with
        self.loading = self.game.state / 'loading'  # the sources it was started or reloaded with
        self.seen = self.game.state / 'seen'    # how much of the log has been reported
        self.changed = self.game.state / 'changed'  # there when the saved world is no longer the one that was built
        self.added = self.game.state / 'added'  # what runs put in the Mods folder that does not belong there

    def context(self):
        return Context().need_mod().need_game(mods=True)

    def runs_in(self, ctx):
        return game(ctx)

    def find_world(self):
        ctx = self.ctx
        # With Steam closed a bare launch plays as the offline user, whose saves are a folder of their
        # own. With Steam running it signs in as the Steam user and Continue Game reads that user's
        # LastSession.sbl, so the test world sits beside the player's, and LastSession.sbl is swapped
        # for the load and put back straight after.
        all_saves = self.game.roaming / 'Saves'
        self.source = self.find_source(all_saves)
        players = sorted(all_saves.glob('7656119*/LastSession.sbl'), key=lambda f: f.stat().st_mtime)
        saves = Path(env('LT_SAVES')) if env('LT_SAVES') else self.source.parent if self.source.parent.parent == all_saves else players[-1].parent if players else None
        if env('LT_PROFILE'):
            self.profile = Path(env('LT_PROFILE'))
        elif saves and self.game.steam_running():
            self.profile = saves
        else:
            self.profile = all_saves / env('LT_OFFLINE_ID', '1234567891011')
        self.world = self.profile / ctx.cfg('world', 'name', re.sub('[^A-Za-z0-9]', '', self.name) + 'Live')
        self.last = self.profile / 'LastSession.sbl'
        self.kept = self.game.state / 'LastSession.user.sbl'

    def find_source(self, saves):
        """What the test world is made from: the save setk.ini names, if this player has it, or the game's own empty world."""
        wanted = self.ctx.cfg('world', 'source')
        found = sorted(saves.glob('*/' + wanted)) if saves and wanted else []
        return Path(env('LT_SOURCE')) if env('LT_SOURCE') else found[0] if found else Path(self.ctx.game_content) / 'CustomWorlds' / 'Empty World'

    # --- mods ----------------------------------------------------------------------------------------

    def extras(self):
        for entry in self.ctx.cfg_list('mods', 'extra'):
            name, sep, path = entry.partition('=')
            name, path = name.strip(), path.strip()
            if not sep and name.startswith('mods:'):
                path = name
                name = name[5:].strip('/\\')
            yield name, self.ctx.path(path or name)

    def world_mods(self):
        """Every mod the world loads, in load order: the mod, extras, dependencies."""
        mods = {'local': [self.folder], 'workshop': ['LT.' + self.workshop_id], 'none': []}[self.which]
        mods += [name for name, _ in self.extras()] + ['LT.' + i for i in self.ctx.cfg('mods', 'workshop').split()]
        return mods + ([BRIDGE] if self.with_bridge else [])

    def packed(self, name, path):
        """An extra's mod folder. An MDK2 project's is packed into out/setk/extras first, as deploy packs the mod, when its files changed."""
        projects = mdk_projects(path) if path.is_dir() and not inside(path, 'Data').is_dir() else []
        if not projects:
            return path
        out = self.ctx.state / 'extras'
        dest, stamp = out / Path(projects[0]).stem, out / (Path(projects[0]).stem + '.sources')
        if (dest / 'Data').is_dir() and stamp.is_file() and read_text(stamp) == self.stamp([path]):
            return dest
        code, said = dotnet_build(path / projects[0], cwd=path, env={'MdkArguments': '-output "%s"' % out})
        if code or not (dest / 'Data').is_dir():
            raise Fail('the MDK2 build did not pack extra %s into %s\n%s' % (name, dest, '\n'.join(build_errors(said, path)[:20]) or said[-2000:]))
        write_text(stamp, self.stamp([path]))
        return dest

    def link_dependencies(self):
        extras = [(name, self.packed(name, path)) for name, path in self.extras()]
        for name, path in extras:    # the game would fail on such a mod with six NullReferenceExceptions, naming no mod
            if path.is_dir() and not inside(path, 'Data').is_dir():
                raise Fail("extra %s has no Data folder in %s: point extra at the mod's folder, the one with Data in it, or at its MDK2 project" % (name, path))
        links = extras + ([(BRIDGE, Path(env('LT_BRIDGE_DIR', KIT / 'bridge')))] if self.with_bridge else [])
        ids = self.ctx.cfg('mods', 'workshop').split() + ([self.workshop_id] if self.which == 'workshop' else [])
        for item in ids:
            links.append(('LT.' + item, self.game.library / 'workshop' / 'content' / APP / item))
        for name, path in links:
            if not path.is_dir():
                raise Fail('%s is not at %s (a Workshop item: subscribe once)' % (name, path))
            dest = self.mods / name
            if name != BRIDGE and not is_link(dest) and dest.is_dir() and os.path.samefile(dest, path):
                continue
            if name == BRIDGE or not os.path.lexists(dest):
                self.note(dest, link=path)
            link_folder(dest, path)

    def note(self, place, text=b'', *, link=None, dir_hash=None):
        """Remembers a link (with target), a file (by its content) or a folder (by its tree hash), for take_out."""
        if link is not None:
            spec = 'link:%s' % Path(link).resolve()
        elif dir_hash is not None:
            spec = 'dir:%s' % dir_hash
        elif text:
            spec = hashlib.sha256(text).hexdigest()
        else:
            spec = ''
        with open(self.added, 'a', encoding='utf-8') as f:
            f.write('%s\t%s\n' % (place, spec))

    def put(self, source, place):
        """Adds test code to a mod."""
        place.parent.mkdir(parents=True, exist_ok=True)
        place.write_bytes(source.read_bytes())
        self.note(place, source.read_bytes())

    def take_out(self, force=False):
        """Takes everything noted out of the Mods folder again, whichever mod it was for: mods are published from there."""
        take_out_mods(self.mods, self.added, force=force)

    @staticmethod
    def script_folder(mod):
        """The top script folder: the game compiles each Data/Scripts/<folder> separately."""
        scripts = Path(mod) / 'Data' / 'Scripts'
        folders = sorted(p.name for p in scripts.iterdir() if p.is_dir()) if scripts.is_dir() else []
        return folders[0] if folders else None

    def command_files(self):
        """(source, place) of the mod's own setk do commands, compiled into it for the run (bridge/ModCommands.cs)."""
        mine = sorted(self.ctx.path(self.ctx.cfg('live', 'commands', 'tests/live/commands')).glob('*.cs'))
        dest = self.mods / self.folder
        scripts = self.script_folder(dest) if mine and dest.is_dir() and not is_link(dest) else None
        if scripts and any((dest / 'Data' / 'Scripts').glob('*.cs')):
            raise Fail("the mod's own setk do commands never start beside .cs files directly in Data/Scripts: put those in the script folder")
        for f in [KIT / 'bridge' / 'ModCommands.cs'] + mine if scripts else []:
            yield f, dest / 'Data' / 'Scripts' / scripts / 'SETestKitCommands' / f.name

    def sources(self):
        """Changes with every edit of what the game loads: the mod, its test commands, its extras, the kit's bridge."""
        places = [path for _, path in self.extras()] + [KIT / 'bridge', self.ctx.path(self.ctx.cfg('live', 'commands', 'tests/live/commands'))]
        if self.which == 'local':
            places.append(self.ctx.root)
        return self.stamp(places)

    @staticmethod
    def stamp(places):
        """Changes with every edit of a file in places, but not of build output, tests or docs."""
        found = hashlib.sha256()
        for place in places:
            for folder, inside, files in os.walk(str(place)):
                inside[:] = sorted(d for d in inside if d[0] != '.' and d.lower() not in ('bin', 'obj', 'out', 'tests', 'docs'))
                for f in sorted(files):
                    if f[0] != '.' and not f.endswith('.md'):
                        stat = os.stat(os.path.join(folder, f))
                        found.update(('%s/%s %d %d\n' % (folder, f, stat.st_mtime_ns, stat.st_size)).encode())
        return found.hexdigest()

    def outdated(self):
        return not self.loading.is_file() or read_text(self.loading) != self.sources()

    def deploy(self):
        write_text(self.loading, self.sources())
        if self.which == 'local':
            dest = self.mods / self.folder
            remove(dest)
            if self.project:
                # As an environment variable MSBuild reads as a property: a Mods path with spaces survives.
                proj_path = self.ctx.path(self.project)
                code, out = dotnet_build(proj_path, cwd=self.ctx.root, env={'MdkArguments': '-output "%s"' % self.mods})
                if code or not (dest / 'Data').is_dir():
                    hint = ('\nMDK2 needs %s with:\n  [mdk]\n  binarypath=%s' % (proj_path.parent / 'mdk.local.ini', self.ctx.bin64)
                            if 'SpaceEngineersFinder' in out or 'Unable to determine the location of Space Engineers' in out else '')
                    raise Fail("the MDK2 build did not pack %s (is the project named '%s'?)\n%s%s" % (
                        dest, self.folder, '\n'.join(build_errors(out, self.ctx.root)[:20]) or out[-2000:], hint))
            else:
                dest.mkdir(parents=True)
                for source in self.ctx.ships():
                    if source.is_dir():
                        shutil.copytree(source, dest / source.name)
                    else:
                        shutil.copy2(source, dest)
                for place in (dest / 'Data', dest / 'Data' / 'Scripts'):    # spelled as the game does
                    if not place.exists() and inside(place.parent, place.name).exists():
                        inside(place.parent, place.name).rename(place)
                if not (dest / 'Data').is_dir():
                    raise Fail('nothing deployed: no Data in %s ([mod] content, copy)' % self.ctx.scripts_and_content()[1])
            if self.ctx.cfg('mod', 'keep') == 'no':
                self.note(dest, dir_hash=dir_sha256(dest))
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
        built = world.build(self.source, self.world, self.world_mods(), self.ctx.cfg_list('world', 'set'), copy, self.workshop_ids)
        sector = read_text(self.sector())
        if 'MyObjectBuilder_Character"' not in sector:
            raise Fail('nobody stands in %s: save it with the player out of any seat' % self.source)
        if 'MyObjectBuilder_Planet"' not in sector and env('LT_NO_PLANET', '0') != '1':
            self.add_planet()
        cached = self.binary_sector()
        if cached.is_file():
            shutil.copyfile(cached, self.sector(binary=True))
        remove(self.changed)
        return built

    def add_planet(self):
        """Puts the game's own Earth under the player's feet."""
        home = Path(self.ctx.game_content) / 'CustomWorlds' / 'Home System'
        planet = re.search(r'    <MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_Planet">.*?</MyObjectBuilder_EntityBase>\n', read_text(home / 'SANDBOX_0_0_0_.sbs'), re.S).group()

        def vector(name, values):
            return '<%s x="%r" y="%r" z="%r" />' % (name, *values)
        before, player = read_text(self.sector()).split('MyObjectBuilder_Character"', 1)
        at = [float(v) for v in re.search(r'<Position x="(.*?)" y="(.*?)" z="(.*?)"', player).groups()]
        player = re.sub(r'(?s)<Forward .*?(?=\s*</PositionAndOrientation>)', lambda m: vector('Forward', FORWARD) + vector('Up', UP), player, count=1)
        planet = re.sub(r'<Position [^>]*>', lambda m: vector('Position', [a - g - 131072 for a, g in zip(at, GROUND)]), planet, count=1)
        sector = before + 'MyObjectBuilder_Character"' + player
        write_text(self.sector(), sector.replace('  <SectorObjects>\n', '  <SectorObjects>\n' + planet, 1))
        for storage in home.glob('EarthLike*.vx2'):
            shutil.copyfile(storage, self.world / storage.name)

    def wrote(self):
        """Whether a mod wrote files in the world since it was loaded: the next reload would find them."""
        ready = (self.bridge_storage() / 'ready.txt').stat().st_mtime
        return any(f.is_file() and f.stat().st_mtime > ready for f in (self.world / 'Storage').rglob('*'))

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
        write_text(self.game.state / 'LastSession.target', json.dumps({'path': str(self.last), 'world': self.world.name}) + '\n')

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
        write_text(self.game.state / 'LastSession.target',
                   json.dumps({'path': str(self.last), 'world': self.world.name, 'sha256': file_sha256(self.last)}) + '\n')

    def restore_last(self):
        """Once the world has loaded, and again when the game stops: it records the test world at every save."""
        if self.kept.is_file() and self.last_is_test():
            shutil.copy2(self.kept, self.last)

    def stop(self, force=False):
        ours = self.game.running()
        if ours:  # its frames, up to the last one it writes as it stops
            self.note_recording()
        self.game.stop()
        if ours:
            self.note_recording()
        self.restore_last()
        remove(self.kept)
        remove(self.game.state / 'LastSession.target')
        self.take_out(force=True) if force else self.take_out()
        remove(self.bridge_storage())
        remove(self.game.state / 'film_mode')
        self.clean_recording(finish=True)
        clear_lease(self.game.state)

    def recording_snapshot_file(self):
        return self.game.state / 'recording_before'

    def snapshot_recording(self):
        """Remembers whether Recording/ existed and which files were in it before filming started."""
        snap = self.recording_snapshot_file()
        if snap.is_file():
            return
        rec = self.game.roaming / 'Recording'
        existed = rec.is_dir()
        names = sorted(p.name for p in rec.iterdir()) if existed else []
        write_text(snap, ('1\n' if existed else '0\n') + ''.join(n + '\n' for n in names))

    def recording_before(self):
        """(existed, set_of_preexisting_names) from before filming started, or (True, None) if no snapshot exists."""
        snap = self.recording_snapshot_file()
        if not snap.is_file():
            return True, None
        lines = read_text(snap).splitlines()
        existed = bool(lines and lines[0] == '1')
        return existed, set(lines[1:])

    def note_recording(self):
        _note_recording(self.game.roaming, self.game.state)

    def clean_recording(self, finish=False):
        """Deletes only the frames setk's own game recorded since snapshot_recording() (noted by name and hash, while it
        runs); removes Recording/ on finish only if it did not exist before."""
        if self.game.running():
            self.note_recording()
        _clean_recording(self.game.roaming, self.game.state, finish=finish)

    def recording_progress(self):
        """(frame_count, newest_mtime) in Recording/ while -video_record runs, so slow recording is not mistaken for a freeze."""
        rec = self.game.roaming / 'Recording'
        if not rec.is_dir():
            return (0, 0.0)
        count = 0
        newest = 0.0
        for p in rec.iterdir():
            if p.name.startswith('img_') and p.name.endswith('.png'):
                count += 1
                try:
                    mt = p.stat().st_mtime
                    if mt > newest:
                        newest = mt
                except OSError:
                    pass
        return (count, newest)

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
            raise Fail('%s is not up: setk %s up' % (self.what, self.command))
        self.need_own_world()
        if not (self.bridge_storage() / 'ready.txt').is_file():
            raise Fail('the bridge is not answering (LT_BRIDGE=0, or the world is still loading): setk %s errors' % self.command)
        self.used.touch()

    def players(self):
        """Joined players: only the engine has them."""
        return []

    def player(self, number):
        raise Fail('players join in the engine only: setk sim')

    open_to_players = player

    def expect_players(self, text):
        pass

    def need_alive(self, doing):
        """A crashed game stays behind with a dialog, answering nothing: it is stopped and reported here."""
        crashed = CRASH.search(self.unseen()[0])
        if crashed and self.game.running():
            self.stop()
        if crashed or not self.game.running():
            errors = self.new_errors()
            mod = faults.from_mod(errors)
            head = 'the mod threw %s' % doing if mod else '%s crashed %s%s' % (self.what, doing, ' and was stopped' if crashed else '')
            report = ['If this is a kit fault: setk how report'] if self.command == 'sim' and not mod else []
            raise Fail('\n'.join([head] + faults.describe(errors, command=self.command) + report))

    def wait_ready(self, seconds=120):
        """Waits until the bridge says the session is playable."""
        ready = self.bridge_storage() / 'ready.txt'
        for _ in range(int(seconds * 5)):
            if ready.is_file():
                return
            self.need_alive('while loading the world')
            time.sleep(.2)
        raise Fail('the world did not become playable: setk %s errors%s' % (self.command, '' if self.command == 'sim' else ', setk live shot'))

    def frozen(self, late):
        """Why no answer comes, or nothing: late says that it should have come by now."""
        return late and 'the game is frozen, paused or showing a dialog: %s' % screen.shot(self, 'frozen')[1]

    def use(self, version):
        """Chooses which version of the mod (as LT_MOD does) the next world loads."""
        self.which = version
        if self.game.running():
            self.link_dependencies()
            self.deploy()

    def upgrade(self):
        """Loads the saved world again with this repository's code in place of the published version."""
        if self.which != 'workshop':
            raise Fail('upgrade needs the published version loaded first: LT_MOD=workshop setk %s up, or a scenario' % self.command)
        published, self.which = 'LT.' + self.workshop_id, 'local'
        self.deploy()
        world.set_mods(self.world, self.world_mods(), self.workshop_ids)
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
            write_text(storage / 'cmd.tmp', '@reload\nreload\n')
            replace_file(storage / 'cmd.tmp', storage / self.inbox)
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
                self.game.record_cfg_left()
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
        if not self.game.steam_running():
            print('Steam is not running: no skins, DLC or achievements')

    def boot(self):
        self.game.require_lasting_state()
        begun = time.time()
        try:
            self.link_dependencies()
            if self.world.is_dir():
                world.set_mods(self.world, self.world_mods(), self.workshop_ids)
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
        self.broke = self.new_faults()
        for line in self.broke:
            print(line)

    # --- reading the log -------------------------------------------------------------------------------

    def lines(self):
        log = self.game.newest_log()
        return read_text(log).splitlines() if log else []

    def faults(self, text=None):
        """Compile errors, crashes and exceptions, each once (faults.py), and lines the mod calls errors."""
        return faults.find('\n'.join(self.lines()) if text is None else text, self.ctx.cfg('log', 'errors'))

    def errors(self, limit=12):
        return faults.describe(self.faults(), limit, self.command)

    def new_errors(self):
        """The faults logged since this was last asked, so each command reports what broke during it."""
        text, log, end = self.unseen()
        if log:
            write_text(self.seen, '%s %d' % (log.name, end))
        return self.faults(text)

    def new_faults(self):
        return faults.describe(self.new_errors(), command=self.command)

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
        pattern = re.compile(self.ctx.cfg('log', 'mine') or re.escape(self.name))
        return distinct((line for line in self.lines() if pattern.search(line)), limit)

    def status(self):
        print(status_line(self.game))


def main(argv):
    if not argv:
        print(__doc__)
        return 0
    command, args = argv[0], argv[1:]
    needs = {'say': 1, 'key': 1, 'click': 2}
    known = ('up', 'down', 'reload', 'world', 'deploy', 'errors', 'log', 'shot', 'say', 'key', 'click', 'status', 'watch', 'test', 'do')
    if command in known and any(a in ('-h', '--help') for a in args):
        if command == 'do':
            from . import control
            return control.main(['--help'])
        if command == 'test':
            from . import scenarios
            print(scenarios.__doc__.strip())
            return 0
        print(__doc__.strip())
        return 0
    if command not in known or len(args) < needs.get(command, 0):
        raise Fail('usage: setk live %s (setk live help)' % '|'.join(known))
    if command == 'status':
        print(status_line(game(Context().need_game(mods=True))))
        return 0
    live = Live()
    if command == 'do':
        from . import control
        return control.main(args, live)
    if command in ('watch', 'errors', 'log'):  # these only look, or wait for their own moment
        return run(live, command, args)
    force = command == 'down' and '--force' in args
    if command == 'down' and set(args) - {'--force'}:
        raise Fail('usage: setk live down [--force]')
    check_lease(live.game.state, live.ctx.root)
    if force:  # without it, main.py has already recovered, once per command
        recover(live.game, force=True)
    with alone(live.busy, 'setk live %s in %s' % (' '.join(argv), live.ctx.root)):
        prev = check_lease(live.game.state, live.ctx.root)
        since = prev['since'] if lease_alive(prev) else time.time()
        write_lease(live.game.state, live.ctx.root, 'setk live ' + ' '.join(argv), kind='command', since=since)
        try:
            return run(live, command, args)
        finally:
            finish_lease(live.game, live.ctx.root, 'setk live ' + command, since)


def run(live, command, args):
    if command == 'up':
        live.up()
        return 1 if live.broke else 0
    elif command == 'down':
        live.stop(force=True) if '--force' in args else live.stop()
        print('down')
    elif command in ('reload', 'watch'):
        getattr(live, command)()
        return 1 if live.broke else 0
    elif command == 'world':
        live.link_dependencies()
        print(live.build_world())
    elif command == 'deploy':
        live.with_bridge = live.with_bridge and live.game.running()  # no test code for a game that is not there
        print(live.deploy())
    elif command == 'test':
        from . import scenarios
        return scenarios.main(live, args)
    elif command in ('errors', 'log'):
        print('\n'.join(getattr(live, command)(*map(int, args[:1]))))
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
