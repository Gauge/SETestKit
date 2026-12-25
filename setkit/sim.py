"""setk sim <command>    the mod in the game's own engine, without the game: no window, no Steam, seconds to load

  up            deploy, build the world if missing, and start the engine
  down          stop the engine and any joined players (frees ~1 GB RAM each)
  reload        deploy the changed mod and load a fresh world in the running engine
  test [name]   run the mod's scenarios (setk how scenarios)
  do "<cmds>"   run setk do commands in the engine
  errors [n]    compile errors, exceptions and the mod's own errors in this session's log
  log [n]       the mod's own log lines
  status        what is running, which log, which world
  world         rebuild the test world from the source save
  deploy        pack or copy the mod into the engine's Mods folder
  say, key, click   send chat, key or mouse input to the engine (see setk live help)

Time passes only while a command runs, far faster than in the game. setk do starts it by itself; with setk live up it
talks to the real game instead. Each mod has its own: several can run at once, beside the game too.

It makes no pictures, but knows which sounds play, what LCDs show, and what glows (setk how sound). Scenarios with shot or
looks, or that say "# needs the game", are left to setk live test.

SIM_IDLE (10): minutes without a command after which it stops itself. LT_MOD, LT_SOURCE: as in setk live.
SIM_PLUGINS: client plugin .dll files (Pulsar builds them in %APPDATA%/Pulsar/Legacy/GitHub/<name>/Bin/plugin.dll),
separated by the path separator, loaded as the dedicated server loads its plugins (no check of the client's loader):
Init at start, Update every tick, Dispose when it stops by itself (setk sim down ends it at once). Joined players load
them too. A new list or a rebuilt plugin starts a new engine at setk test and reload; setk sim up and do keep the running
one, so setk sim down first. The engine holds the files open while it runs: stop it before Pulsar rebuilds them.
The kit's own scenarios (tests/features) load none; its plugin scenarios (tests/plugins) load only its test plugin
(testing/SETestKit.FeaturePlugin), and its Torch scenarios (tests/torch) only its test Torch plugin (testing/SETestKit.TorchPlugin,
built against SIM_TORCH). None reads SIM_PLUGINS.
SIM_TORCH: the Torch folder (Torch.dll, Torch.API.dll, NLog.dll) for Torch server plugins in SIM_PLUGINS, which run as Torch
runs them: setk how torch.
"""
import functools
import hashlib
import os
import re
import signal
import sys
import time
from pathlib import Path

from . import control, faults, update, world
from .common import WINDOWS, Context, Fail, _lock, alone, kit_out, link_folder, niceness, read_text, remove, replace_file, steamapps_of, write_text
from .game import Game, env
from .live import BRIDGE, CRASH, Live, run

COMMANDS = ('up', 'down', 'reload', 'test', 'errors', 'log', 'status', 'world', 'deploy', 'say', 'key', 'click')
USER = '76561190000000001'    # the engine's player: the game keeps a world, and what mods write in it, in a folder of that name


def plugins(ctx, bin64, build=False):
    """The plugin files the engine loads, path-separated: SIM_PLUGINS; for the kit's own scenarios none, and for its plugin
    scenarios (tests/plugins) only its test plugin, built only when the engine starts."""
    if ctx.root == update.FEATURES:
        return ''
    if ctx.root == update.PLUGINS:
        return _test_plugin(bin64) if build else str(update.plugin(bin64).program)
    if ctx.root == update.TORCH:
        missing = [f for f in update.TORCH_FILES if not env('SIM_TORCH') or not (Path(env('SIM_TORCH')) / f).is_file()]
        if missing:
            raise Fail("tests/torch runs the kit's test Torch plugin: SIM_TORCH (%s) has no %s; set it to a copy of the Torch folder"
                       % (env('SIM_TORCH') or 'not set', ', '.join(missing)))
        return _test_plugin(bin64, env('SIM_TORCH')) if build else str(update.plugin(bin64, env('SIM_TORCH')).program)
    files = [Path(f.strip()).resolve() for f in env('SIM_PLUGINS').split(os.pathsep) if f.strip()]
    missing = [str(f) for f in files if not f.is_file()]
    if missing:
        raise Fail('SIM_PLUGINS: no such file: ' + ', '.join(missing))
    return os.pathsep.join(map(str, files))


@functools.lru_cache(maxsize=None)
def _test_plugin(bin64, torch=None):
    """Built once per command. If it does not build, the engine goes on without it and the plugins scenario fails."""
    plugin = update.plugin(bin64, torch)
    try:
        plugin.ensure()
        return str(plugin.program)
    except Fail as e:
        print('setk: %s' % e, file=sys.stderr, flush=True)
        return ''


def plugins_stamp(loaded):
    """For the engine's stamp: another list, or a rebuilt plugin, starts a new engine."""
    torch = update.torch_files(env('SIM_TORCH')) if env('SIM_TORCH') else []     # Torch updated in place starts a new one too
    return ' plugins=%s %s' % (loaded, update.stamp([Path(f) for f in loaded.split(os.pathsep) if Path(f).is_file()] + torch)) if loaded else ''


class Engine(Game):
    """An engine process. Stands in for the running game, or for that of a joined player."""
    low = True

    def __init__(self, ctx, player=''):
        self.ctx, self.bin64, self.player = ctx, Path(ctx.bin64), player
        self.library = steamapps_of(ctx.bin64)
        # No 'gs-': the game's save (MyGridStorageHelper.CopyGridFilesTo) copies every file whose path holds it over the new save.
        home = kit_out() / 'sim' / ('%s-%s' % (ctx.root.name, hashlib.sha256(str(ctx.config).encode()).hexdigest()[:6])).replace('gs-', 'gs_')
        self.mods = home / 'Mods'
        self.mods.mkdir(parents=True, exist_ok=True)
        self.roaming = self.state = home / 'players' / player if player else home
        self.alive, self.pid, self.port, self.made = (self.roaming / name for name in ('alive', 'pid', 'port', 'made'))

    def running(self):
        """The engine holds a lock on a file for as long as it lives."""
        if not self.alive.is_file():
            return False
        try:
            with open(self.alive, 'a', encoding='utf-8') as f:
                return not _lock(f, 0)
        except OSError:
            return True

    played = running

    def mode(self):
        """The engine writes it, with the port players join at."""
        return read_text(self.port).split()[0] if self.running() and self.port.is_file() else 'offline'

    def version(self):
        """The build of the engine and game that would start now."""
        return str(update.program(self.bin64, update.state(self.bin64).get('use')).program) + plugins_stamp(plugins(self.ctx, self.bin64))

    def start(self, *arguments):
        program, note = update.settle(self.ctx)
        if note and '--client' not in arguments:
            print(note)
        prefix, flags = niceness(env('SETK_NICE', '10'))
        detached = {'creationflags': flags | 0x00000208} if WINDOWS else {'start_new_session': True}
        self.roaming.mkdir(parents=True, exist_ok=True)
        for old in (self.newest_log(), self.roaming / 'paused.txt', self.port):
            remove(old)
        loaded = plugins(self.ctx, self.bin64, build=True)
        with open(self.roaming / 'output.txt', 'wb') as out:
            started = program.start((self.roaming, *arguments), prefix=prefix, cwd=str(self.roaming),
                                    env=dict(os.environ, SETK_BIN64=str(self.bin64), SIM_PLUGINS=loaded), stdout=out, stderr=out, **detached)
        self.pid.write_text(str(started.pid), encoding='utf-8')
        write_text(self.made, str(program.program) + plugins_stamp(loaded))
        while not self.running():
            if started.poll() is not None:
                raise Fail('the engine did not start\n' + read_text(self.roaming / 'output.txt')[-2000:]
                           + '\nIf this is a kit fault: setk how report')
            time.sleep(.05)

    def stop(self):
        if self.running():
            try:
                os.kill(int(read_text(self.pid)), signal.SIGTERM if WINDOWS else signal.SIGKILL)
            except (ProcessLookupError, ValueError, OSError):
                pass
            while self.running():
                time.sleep(.05)

    def newest_log(self):
        log = self.roaming / 'game.log'
        return log if log.is_file() else None

    def size(self):
        return 1920, 1080

    def use(self, text, patience=None):
        """The keyboard or the mouse: Host.Use. Patience: real seconds to wait for the engine to take it."""
        if self.mode() == 'dedicated':
            raise Fail('a dedicated server has no keyboard, mouse or screen: client %s' % text)
        place, limit = self.roaming / 'input.txt', patience and time.time() + patience
        write_text(self.roaming / 'input.tmp', text)
        replace_file(self.roaming / 'input.tmp', place)
        while place.is_file():
            if not self.running():
                remove(place)
                raise Fail('the engine stopped during: %s' % text)
            if limit and time.time() > limit:
                remove(place)
                raise Fail('the engine did not take "%s" within %d s: it is frozen, paused or still on the last command' % (text, patience))
            time.sleep(.01)
        refused = self.roaming / 'refused.txt'
        if refused.is_file():
            said = read_text(refused)
            remove(refused)
            raise Fail(said)

    def key(self, chord, hold=200): self.use('key %s %s' % (chord, hold))
    def type(self, text): self.use('type ' + text)
    def click(self, x, y, button=1): self.use('click %s %s %s' % (x, y, button))

    def hold_one(self, name, down, x=None, y=None):
        if not down and self.player and not (self.roaming / 'Storage' / ('%s_%s' % (BRIDGE, BRIDGE)) / 'ready.txt').is_file():
            return  # a player who left: the engine let go of everything when it left the world
        w, h = self.size()
        self.use('%s %s %s %s' % ('hold' if down else 'release', name, w // 2 if x is None else x, h // 2 if y is None else y),
                 None if down else 10)

    def frame(self):
        raise Fail('pictures need the real game: setk live')


class Player:
    """A joined player's machine: an engine that gets its world from the server. It stays up after leaving, to join again."""
    unseen, new_errors, faults, lines = Live.unseen, Live.new_errors, Live.faults, Live.lines

    def __init__(self, sim, number):
        self.ctx, self.server, self.number = sim.ctx, sim, number
        self.name = 'client%s' % (number if number > 1 else '')
        self.game = Engine(sim.ctx, self.name)
        self.seen = self.game.roaming / 'seen'

    def bridge_storage(self):
        return self.game.roaming / 'Storage' / ('%s_%s' % (BRIDGE, BRIDGE))

    def start(self):
        if self.game.running() and self.server.old(self.game):
            self.game.stop()
        if not self.game.running():
            self.game.roaming.mkdir(parents=True, exist_ok=True)
            link_folder(self.game.roaming / 'Mods', self.game.mods)
            remove(self.bridge_storage())
            remove(self.seen)
            self.game.start('--client', self.number)

    def joined(self):
        return self.game.running() and (self.bridge_storage() / 'ready.txt').is_file()

    def join(self):
        self.start()
        write_text(self.game.roaming / 'join.tmp', '%s %s' % (read_text(self.server.game.port).split()[1], read_text(self.server.game.pid)))
        replace_file(self.game.roaming / 'join.tmp', self.game.roaming / 'join.txt')
        while not self.joined():
            self.need_alive('while joining')
            time.sleep(.02)

    def need_alive(self, doing):
        self.server.need_alive(doing)
        crashed = CRASH.search(self.unseen()[0])
        if crashed:
            self.game.stop()
        if crashed or not self.game.running():
            errors = self.server.new_errors()
            mod = faults.from_mod(errors)
            head = '%s: the mod threw %s' % (self.name, doing) if mod else '%s crashed %s' % (self.name, doing)
            report = [] if mod else ['If this is a kit fault: setk how report']
            raise Fail('\n'.join([head] + faults.describe(errors, command=self.server.command) + report))

    def leave(self):
        if self.joined():
            storage = self.bridge_storage()
            write_text(storage / 'cmd.tmp', '@leave\n')
            replace_file(storage / 'cmd.tmp', storage / self.server.inbox)
            while self.joined():
                self.need_alive('while leaving')
                time.sleep(.02)


class Sim(Live):
    command, what = 'sim', 'the engine'
    inbox = 'ask.txt'   # Host.cs hands them on

    def __init__(self):
        self._machines = {}
        super().__init__()
        self.mode = self.game.mode()    # how to load the world: offline, hosted (players can join) or dedicated

    def context(self):
        return Context().need_mod().need_game()

    def runs_in(self, ctx):
        return Engine(ctx)

    def find_world(self):
        self.source = self.find_source(Path(self.ctx.mods).parent / 'Saves' if self.ctx.mods else None)
        self.world = self.game.roaming / 'Saves' / USER / self.ctx.cfg('world', 'name', re.sub('[^A-Za-z0-9]', '', self.name) + 'Sim')

    def need_own_world(self):
        loaded = read_text(self.loaded) if self.loaded.is_file() else ''
        if self.game.running() and loaded != str(self.world):   # setk.ini names another now
            self.game.stop()

    def binary_sector(self):
        return self.game.state / 'none'     # the engine does not ask about the file format

    def keep_last(self):
        pass

    def restore_last(self):
        pass

    def stop(self):
        for player in self.players():
            player.game.stop()
        self.game.stop()
        remove(self.bridge_storage())

    def status(self):
        state = 'running%s' % {'hosted': ', players can join', 'dedicated': ', as a dedicated server'}.get(self.mode, '') if self.game.running() else 'not running'
        print('mod      %s (%s), Mods/%s, LT_MOD=%s' % (self.name, self.ctx.root, self.folder, self.which))
        print('world    %s (from %s)' % (self.world, self.source))
        print('game     %s' % state)
        print('log      %s' % self.game.newest_log())

    def frozen(self, late):
        paused = self.game.roaming / 'paused.txt'
        if paused.is_file():
            return 'paused, with these screens open: ' + read_text(paused)
        return late and 'the mod or the engine is in an endless loop'

    def sources(self):
        return '%s %s' % (super().sources(), self.game.version())

    @staticmethod
    def old(engine):
        """Whether the kit's engine or the game changed since this one started."""
        return not engine.made.is_file() or read_text(engine.made) != engine.version()

    def reload(self):
        if self.game.running() and self.old(self.game):
            self.game.stop()
        super().reload()

    def reload_session(self):
        for player in self.players():   # the connection is about to end
            remove(player.bridge_storage() / 'ready.txt')
        if 'dedicated' in (self.mode, self.game.mode()) and self.mode != self.game.mode():
            self.game.stop()    # a dedicated server is another kind of engine
            self.up()
            return
        self.need_bridge()
        storage = self.bridge_storage()
        (storage / 'ready.txt').unlink()
        write_text(storage / 'cmd.tmp', '@%s\n' % self.mode)
        replace_file(storage / 'cmd.tmp', storage / self.inbox)
        self.wait_ready()

    def open_to_players(self, mode):
        """Loads the world so that players can join, when they cannot."""
        now = self.game.mode()
        self.mode = mode if mode == 'dedicated' or now == 'offline' else now
        if self.game.running() and self.mode != now:
            print('loaded the world again: %s' % ('as a dedicated server' if mode == 'dedicated' else 'players can join now'))
            self.reload_session()

    def expect_players(self, text):
        """Starts the machines of the players a script names, while something else goes on: it takes a while."""
        for number in set(re.findall(r'^\s*client(\d*)\s', text, re.I | re.M)):
            self.machine(int(number or 1)).start()

    def machine(self, number):
        """One object per player, so what they hold is known from one command to the next."""
        if number not in self._machines:
            self._machines[number] = Player(self, number)
        return self._machines[number]

    def players(self):
        """Their machines, joined or not."""
        found = (self.machine(int(p.name[6:] or 1)) for p in sorted((self.game.state / 'players').glob('client*')))
        return [p for p in found if p.game.running()]

    def player(self, number):
        """Joins when not there."""
        player = self.machine(number)
        if not player.joined():
            player.join()
        return player

    def new_errors(self):
        found = super().new_errors()
        here = [e[:2] for e in found]   # what breaks on every machine is said once
        return found + [('%s: %s' % (player.name, e[0]),) + e[1:] for player in self.players() for e in player.new_errors() if e[:2] not in here]

    def up(self):
        if self.game.running():
            print('already up')
            return
        begun = time.time()
        update.settle(self.ctx)     # before deploy notes what it loads
        self.link_dependencies()
        if self.world.is_dir():
            world.set_mods(self.world, self.world_mods(), self.workshop_ids)
        else:
            self.build_world()
        self.deploy()
        remove(self.bridge_storage())
        self.loaded.write_text(str(self.world), encoding='utf-8')
        remove(self.seen)
        self.game.start(self.world, self.mode)
        self.wait_ready(600)
        out_log = self.game.roaming / 'output.txt'
        if out_log.is_file():
            for line in re.findall(r'^SETestKit: missing game members: .*', read_text(out_log), re.M):
                print(line, flush=True)
        self.started('up', begun)


def needs_game(file):
    """Why a scenario cannot run here, or ''."""
    text = read_text(file)
    said = re.search(r'#\s*(needs the game.*)', text)
    step = re.search(r'^\s*(%s)\b' % 'shot|looks', text, re.M)
    return said.group(1) if said else step.group(1) if step else ''


def needs_engine(file):
    """Whether the real game cannot run a scenario."""
    text = read_text(file)
    return '# needs the engine' in text or control.mode(text) != 'offline'


def main(argv):
    if not argv:
        print(__doc__)
        return 0
    if argv[0] == 'do':
        return control.main(argv[1:], None if not argv[1:] or argv[1] in ('help', '-h', '--help') else Sim())
    if argv[0] not in COMMANDS:
        raise Fail('usage: setk sim %s (setk sim help)' % '|'.join(COMMANDS))
    if any(a in ('-h', '--help') for a in argv[1:]):
        if argv[0] == 'test':
            from . import scenarios
            print(scenarios.__doc__.strip())
        else:
            print(__doc__.strip())
        return 0
    sim = Sim()
    if argv[0] in ('errors', 'log', 'status'):
        return run(sim, argv[0], argv[1:])
    with alone(sim.busy, 'setk sim ' + ' '.join(argv)):
        return run(sim, argv[0], argv[1:])
