"""setk live <command>: boot Space Engineers into the mod's test world and report what the game made of
the mod. The mod is described by its setk.ini (README.md, "setk.ini"). Commands:

  up            deploy, build the world if missing, boot, load it (waits for the load gate)
  down          stop the game, give the player back their graphics settings and LastSession,
                and take the probe back out of the Mods folder
  reload        down, then up
  world         rebuild the test world from the source save
  deploy        pack or copy the mod (and the probe, with LT_PROBE=1) into the Mods folder
  e2e           fresh world + probe, boot, wait for the probe's DONE, report, stop; exit 1 on any FAIL
  errors [n]    compile errors, exceptions and the mod's own errors in this session's log
  log [n]       the mod's own log lines
  probe         the probe's lines
  shot [name] [scale]   a screenshot (PNG in out/setk)
  say <text>    type into chat
  key <chord> [ms]      press keys, e.g. ctrl+shift+t
  click <x> <y> [button]   click in the game window
  status        what is running, which log, which world

LT_MOD=local (default: this repository) | workshop (the published copy, via Mods/LT.<id>) |
none (no mod: the control run). LT_PROBE=1 adds the probe to up. LT_PROFILE, LT_SOURCE, LT_SAVES and
LT_OFFLINE_ID choose the save profile and source world. LIVE_* variables: the top of game_linux.py
and game_windows.py.
"""
import filecmp
import re
import shutil
import time
from pathlib import Path
from xml.sax.saxutils import escape

from . import world
from .common import APP, KIT, Context, Fail, build_errors, dotnet_build, is_link, link_folder, read_text, remove, wait_for_load
from .game import env, game

BUILTIN_ERRORS = (r'Compilation of .* failed|error CS[0-9]+|-> +Exception: System\.|MyInitializer\.OnCrash'
                  r'|Script.*has thrown|MOD_ERROR')
RENDER_CRASH = 'Exception in render!'
PREFIX = re.compile(r'^[0-9-]+ [0-9:.]+ - Thread: +[0-9]+ -> +')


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
        self.which = env('LT_MOD', 'local')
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
        return mods + [name for name, _ in self.extras()] + ['LT.' + i for i in self.ctx.cfg('mods', 'workshop').split()]

    def link_dependencies(self):
        links = list(self.extras())
        ids = self.ctx.cfg('mods', 'workshop').split() + ([self.workshop_id] if self.which == 'workshop' else [])
        for item in ids:
            links.append(('LT.' + item, self.game.library / 'workshop' / 'content' / APP / item))
        for name, path in links:
            if not path.is_dir():
                raise Fail('%s is not at %s (a Workshop item: subscribe once)' % (name, path))
            link_folder(self.mods / name, path)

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
            (dest / relative).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, dest / relative)

    def undeploy_probe(self):
        """Takes the probe back out, so the Mods folder never holds test code once the game is down (the
        mod is published from there). Removes only files identical to the probe's own."""
        if not self.probe_dir or not self.script_folder(self.probe_dir):
            return
        dest = self.mods / (self.folder if self.inject else self.tag)
        if is_link(dest) or not dest.is_dir():
            return
        for source, relative in self.probe_files():
            f = dest / relative
            if f.is_file() and filecmp.cmp(source, f, shallow=False):
                f.unlink()
                for parent in list(relative.parents)[:-1]:
                    if not any((dest / parent).iterdir()):
                        (dest / parent).rmdir()
        if not self.inject and not any(dest.iterdir()):
            dest.rmdir()

    def deploy(self):
        if self.which == 'local':
            dest = self.mods / self.folder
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
        return 'deployed %s' % ', '.join(self.world_mods())

    # --- world and session -----------------------------------------------------------------------------

    def build_world(self):
        if not self.source.is_dir():
            raise Fail('no source world %s ([world] source, LT_SOURCE)' % self.source)
        copy = []
        for entry in self.ctx.cfg_list('world', 'copy'):
            relative, _, source = entry.partition('=')
            copy.append('%s=%s' % (relative.strip(), self.ctx.path(source.strip())))
        return world.build(self.source, self.world, self.world_mods(), self.ctx.cfg_path('world', 'grids'),
                           self.ctx.cfg_list('world', 'set'), copy)

    def point_last(self):
        if not self.last.is_file():
            raise Fail('no %s to point at the test world; run the game once in this profile' % self.last)
        if not self.kept.is_file():
            shutil.copy2(self.last, self.kept)
        with open(self.last, encoding='utf-8-sig', newline='') as f:
            text = f.read()
        for tag, value in (('Path', self.game.game_path(self.world)), ('GameName', self.world.name), ('RelativePath', self.world.name)):
            text = re.sub('<%s>[^<]*</%s>' % (tag, tag), lambda m: '<%s>%s</%s>' % (tag, escape(value), tag), text)
        with open(self.last, 'w', encoding='utf-8', newline='') as f:
            f.write(text)

    def restore_last(self):
        if self.kept.is_file():
            shutil.copy2(self.kept, self.last)
            self.kept.unlink()

    def stop(self):
        self.game.stop()
        self.restore_last()
        self.undeploy_probe()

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
                raise Fail("the game's renderer crashed while starting; try again: %s" % log)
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
            if i and i % 10 == 0 and answered < 3 and 'MyLoadingNeedXMLException' in text and text.count('MyConfig.Save() - END') >= 2:
                time.sleep(1)
                self.game.key('Return')
                answered += 1
            if not self.game.running():
                break
            time.sleep(1)
        raise Fail('the world did not load, game stopped: %s' % log)

    def up(self):
        if self.game.running():
            print('already up: %s' % self.game.newest_log())
            return
        if self.game.played():
            raise Fail('the game is running outside this harness; close it first')
        wait_for_load('booting the game')
        begun = time.time()
        try:
            self.link_dependencies()
            if not self.world.is_dir():
                self.build_world()
            self.deploy()
            self.point_last()
            since = time.time()
            self.game.start()
            self.load(since)
        except BaseException:
            # A game left at the menu must not be handed the player's LastSession.sbl back: stop it first.
            log = self.game.newest_log()
            self.stop()
            if log and log.stat().st_mtime >= begun:
                print('\n'.join(self.errors(8)))
            raise
        self.restore_last()
        time.sleep(float(env('LT_SETTLE', '10')))
        print('up %ds: %s' % (time.time() - begun, self.game.newest_log()))
        for line in self.errors(8):
            print(line)

    # --- reading the log -------------------------------------------------------------------------------

    def lines(self):
        log = self.game.newest_log()
        return read_text(log).splitlines() if log else []

    def errors(self, limit=12):
        own = self.ctx.cfg('log', 'errors')
        pattern = re.compile(r'%s|\[%s\] (FAIL|ERR)%s' % (BUILTIN_ERRORS, re.escape(self.tag), '|' + own if own else ''))
        return distinct((line for line in self.lines() if pattern.search(line)), limit)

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
            thrown = [line for line in self.errors(20) if '[%s]' % self.tag not in line]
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
    known = ('up', 'down', 'reload', 'world', 'deploy', 'e2e', 'errors', 'log', 'probe', 'shot', 'say', 'key', 'click', 'status')
    if command not in known or len(args) < needs.get(command, 0):
        raise Fail('usage: setk live %s (setk live help)' % '|'.join(known))
    live = Live()
    if command == 'up':
        live.up()
    elif command == 'down':
        live.stop()
        print('down')
    elif command == 'reload':
        live.stop()
        live.up()
    elif command == 'world':
        live.link_dependencies()
        print(live.build_world())
    elif command == 'deploy':
        print(live.deploy())
    elif command == 'e2e':
        return live.e2e()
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
