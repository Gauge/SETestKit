"""setk sim <command>    the mod in the game's own engine, without the game: no window, no Steam, seconds to load

  up  down  reload  test [name]  do  errors  log  status  world  deploy  say  key  click      as setk live has them

Time passes only while a command runs, far faster than in the game. setk do starts it by itself; with setk live up it
talks to the real game instead. Each mod has its own: several can run at once, beside the game too.

What it cannot do: pictures and sound. Scenarios with shot or looks, or that say "# needs the game", are left to
setk live test.

SIM_IDLE (10): minutes without a command after which it stops itself. LT_MOD, LT_SOURCE: as in setk live.
"""
import hashlib
import os
import re
import shutil
import signal
import subprocess
import time
from pathlib import Path

from . import control, world
from .common import KIT, WINDOWS, Context, Fail, _lock, alone, build_errors, dotnet_build, link_folder, niceness, read_text, remove, write_text
from .game import Game, env
from .live import BRIDGE, CRASH, Live, run

COMMANDS = ('up', 'down', 'reload', 'test', 'errors', 'log', 'status', 'world', 'deploy', 'say', 'key', 'click')
GROUND = 61996.8    # metres from the planet's centre to the ground where the player stands
USER = '76561190000000001'    # the engine's player: the game keeps a world, and what mods write in it, in a folder of that name
PROGRAM = KIT / 'testing' / 'SETestKit.Sim'


def newest(bin64):
    """When the engine's code or the game last changed."""
    parts = [p for d in ('SETestKit.Engine', 'SETestKit.Sim') for p in (KIT / 'testing' / d).glob('*.cs*')]
    return max(p.stat().st_mtime for p in parts + [KIT / 'testing' / 'SETestKit.props', Path(bin64) / 'Sandbox.Game.dll'])


def program(bin64):
    """The engine's program, built when it or the game changed."""
    made = PROGRAM / 'bin' / 'Debug' / 'net9.0' / 'SETestKit.Sim.dll'
    with alone(KIT / 'out' / 'sim' / 'build', 'building the engine'):
        if not made.is_file() or made.stat().st_mtime < newest(bin64):
            code, out = dotnet_build(PROGRAM, env={'SETK_BIN64': str(bin64)})
            if code:
                raise Fail('the engine did not build\n' + '\n'.join(build_errors(out, KIT)[:20] or [out[-2000:]]))
            os.utime(made)
    return made


class Engine(Game):
    """An engine process. Stands in for the running game, or for that of a joined player."""
    low = True

    def __init__(self, ctx, player=''):
        self.bin64 = Path(ctx.bin64)
        self.library = self.bin64.parents[2]
        home = KIT / 'out' / 'sim' / ('%s-%s' % (ctx.root.name, hashlib.sha256(str(ctx.config).encode()).hexdigest()[:6]))
        self.mods = home / 'Mods'
        self.mods.mkdir(parents=True, exist_ok=True)
        self.roaming = self.state = home / 'players' / player if player else home
        self.alive, self.pid, self.port = self.roaming / 'alive', self.roaming / 'pid', self.roaming / 'port'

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

    def start(self, *arguments):
        prefix, flags = niceness(env('SETK_NICE', '10'))
        detached = {'creationflags': flags | 0x00000208} if WINDOWS else {'start_new_session': True}
        self.roaming.mkdir(parents=True, exist_ok=True)
        for old in (self.newest_log(), self.roaming / 'paused.txt', self.port):
            remove(old)
        with open(self.roaming / 'output.txt', 'wb') as out:
            started = subprocess.Popen(prefix + ['dotnet', str(program(self.bin64)), str(self.roaming), *map(str, arguments)], cwd=str(self.roaming),
                                       env=dict(os.environ, SETK_BIN64=str(self.bin64)), stdin=subprocess.DEVNULL, stdout=out, stderr=out, **detached)
        self.pid.write_text(str(started.pid), encoding='utf-8')
        while not self.running():
            if started.poll() is not None:
                raise Fail('the engine did not start\n' + read_text(self.roaming / 'output.txt')[-2000:])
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

    def use(self, text):
        """The keyboard or the mouse: Host.Use."""
        if self.mode() == 'dedicated':
            raise Fail('a dedicated server has no keyboard, mouse or screen: client %s' % text)
        place = self.roaming / 'input.txt'
        write_text(self.roaming / 'input.tmp', text)
        (self.roaming / 'input.tmp').replace(place)
        while place.is_file():
            if not self.running():
                raise Fail('the engine stopped during: %s' % text)
            time.sleep(.01)

    def key(self, chord, hold=200): self.use('key %s %s' % (chord, hold))
    def type(self, text): self.use('type ' + text)
    def click(self, x, y, button=1): self.use('click %s %s %s' % (x, y, button))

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
        (self.game.roaming / 'join.tmp').replace(self.game.roaming / 'join.txt')
        while not self.joined():
            self.need_alive('while joining')
            time.sleep(.02)

    def need_alive(self, doing):
        self.server.need_alive(doing)
        crashed = CRASH.search(self.unseen()[0])
        if crashed:
            self.game.stop()
        if crashed or not self.game.running():
            raise Fail('\n'.join(['%s crashed %s' % (self.name, doing)] + self.server.new_faults()))

    def leave(self):
        if self.joined():
            storage = self.bridge_storage()
            write_text(storage / 'cmd.tmp', '@leave\n')
            (storage / 'cmd.tmp').replace(storage / self.server.inbox)
            while self.joined():
                self.need_alive('while leaving')
                time.sleep(.02)


class Sim(Live):
    command, what = 'sim', 'the engine'
    inbox = 'ask.txt'   # Host.cs hands them on

    def __init__(self):
        super().__init__()
        self.mode = self.game.mode()    # how to load the world: offline, hosted (players can join) or dedicated

    def context(self):
        return Context().need_mod().need_game()

    def runs_in(self, ctx):
        return Engine(ctx)

    def find_world(self):
        saves = Path(self.ctx.mods).parent / 'Saves' if self.ctx.mods else None
        wanted = self.ctx.cfg('world', 'source')
        found = sorted(saves.glob('*/' + wanted)) if saves and wanted else []
        self.source = Path(env('LT_SOURCE')) if env('LT_SOURCE') else found[0] if found else Path(self.ctx.game_content) / 'CustomWorlds' / 'Empty World'
        self.world = self.game.roaming / 'Saves' / USER / self.ctx.cfg('world', 'name', re.sub('[^A-Za-z0-9]', '', self.name) + 'Sim')

    def build_world(self):
        built = super().build_world()
        if 'MyObjectBuilder_Planet"' not in read_text(self.sector()):
            self.add_planet()
        return built

    def add_planet(self):
        """Puts the game's own Earth under the player's feet."""
        home = Path(self.ctx.game_content) / 'CustomWorlds' / 'Home System'
        planet = re.search(r'    <MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_Planet">.*?</MyObjectBuilder_EntityBase>\n', read_text(home / 'SANDBOX_0_0_0_.sbs'), re.S).group()
        sector = read_text(self.sector())
        player = sector[sector.index('MyObjectBuilder_Character"'):]
        at, up = ([float(v) for v in re.search(r'<%s x="(.*?)" y="(.*?)" z="(.*?)"' % name, player).groups()] for name in ('Position', 'Up'))
        corner = ' '.join('%s="%r"' % (axis, at[i] - up[i] * GROUND - 131072) for i, axis in enumerate('xyz'))
        planet = re.sub(r'<Position [^>]*', lambda m: '<Position %s /' % corner, planet, count=1)
        write_text(self.sector(), sector.replace('  <SectorObjects>\n', '  <SectorObjects>\n' + planet, 1))
        for storage in home.glob('EarthLike*.vx2'):
            shutil.copyfile(storage, self.world / storage.name)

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

    def frozen(self, late):
        paused = self.game.roaming / 'paused.txt'
        if paused.is_file():
            return 'paused, with these screens open: ' + read_text(paused)
        return late and 'the mod or the engine is in an endless loop'

    def sources(self):
        return '%s %s' % (super().sources(), newest(self.game.bin64))

    @staticmethod
    def old(engine):
        """Whether the kit's engine changed since this one started."""
        return newest(engine.bin64) > engine.pid.stat().st_mtime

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
        (storage / 'cmd.tmp').write_text('@%s\n' % self.mode)
        (storage / 'cmd.tmp').replace(storage / self.inbox)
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
            Player(self, int(number or 1)).start()

    def players(self):
        """Their machines, joined or not."""
        found = (Player(self, int(p.name[6:] or 1)) for p in sorted((self.game.state / 'players').glob('client*')))
        return [p for p in found if p.game.running()]

    def player(self, number):
        """Joins when not there."""
        player = Player(self, number)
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
        self.link_dependencies()
        if self.world.is_dir():
            world.set_mods(self.world, self.world_mods())
        else:
            self.build_world()
        self.deploy()
        remove(self.bridge_storage())
        self.loaded.write_text(str(self.world), encoding='utf-8')
        remove(self.seen)
        self.game.start(self.world, self.mode)
        self.wait_ready(600)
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
    if not argv or argv[0] in ('help', '-h', '--help'):
        print(__doc__)
        return 0
    if argv[0] == 'do':
        return control.main(argv[1:], Sim())
    if argv[0] not in COMMANDS:
        raise Fail('usage: setk sim %s (setk sim help)' % '|'.join(COMMANDS))
    sim = Sim()
    if argv[0] in ('errors', 'log', 'status'):
        return run(sim, argv[0], argv[1:])
    with alone(sim.busy, 'setk sim ' + ' '.join(argv)):
        return run(sim, argv[0], argv[1:])
