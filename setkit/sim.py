"""setk sim <command>    the mod in the game's own engine, without the game: no window, no Steam, seconds to load

  up  down  reload  test [name]  errors  log  status  world  deploy      as setk live has them

Time passes only while a command runs, far faster than in the game. setk do starts it by itself; with setk live up it
talks to the real game instead. Each mod has its own: several can run at once, beside the game too.

What it cannot do: pictures and sound. Scenarios with shot or looks, or that say "# needs the game", are left to
setk live test.

SIM_IDLE (30): minutes without a command after which it stops itself. LT_MOD, LT_SOURCE: as in setk live.
"""
import hashlib
import os
import re
import shutil
import signal
import subprocess
import time
from pathlib import Path

from . import faults, world
from .common import KIT, WINDOWS, Context, Fail, _lock, alone, build_errors, dotnet_build, link_folder, niceness, read_text, remove, write_text
from .game import Game, env
from .live import BRIDGE, CRASH, Live, run

COMMANDS = ('up', 'down', 'reload', 'test', 'errors', 'log', 'status', 'world', 'deploy', 'say', 'key', 'click')
GROUND = 61996.8    # metres from the planet's centre to the ground where the player stands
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


class ClientEngine:
    """A joined player process talking to the server's local hub."""
    def __init__(self, server, index):
        self.server, self.index = server, index
        self.label = 'client' if index == 1 else 'client%d' % index
        self.roaming = server.roaming / 'clients' / ('client%d' % index)
        self.alive, self.pid = self.roaming / 'alive', self.roaming / 'pid'
        self.storage = self.roaming / 'Storage' / ('%s_%s' % (BRIDGE, BRIDGE))
        self.seen = self.roaming / 'seen'

    def running(self):
        if not self.alive.is_file():
            return False
        try:
            with open(self.alive, 'a', encoding='utf-8') as f:
                return not _lock(f, 0)
        except OSError:
            return True

    def newest_log(self):
        log = self.roaming / 'game.log'
        return log if log.is_file() else None

    def start(self, port):
        self.roaming.mkdir(parents=True, exist_ok=True)
        link_folder(self.roaming / 'Mods', self.server.mods)
        remove(self.newest_log())
        remove(self.roaming / 'paused.txt')
        remove(self.storage)
        remove(self.seen)
        prefix, flags = niceness(env('SETK_NICE', '10'))
        detached = {'creationflags': flags | 0x00000208} if WINDOWS else {'start_new_session': True}
        with open(self.roaming / 'output.txt', 'wb') as out:
            started = subprocess.Popen(
                prefix + ['dotnet', str(program(self.server.bin64)), str(self.roaming), '--client', str(self.index), str(port)],
                cwd=str(self.roaming), env=dict(os.environ, SETK_BIN64=str(self.server.bin64)),
                stdin=subprocess.DEVNULL, stdout=out, stderr=out, **detached)
        self.pid.write_text(str(started.pid), encoding='utf-8')
        while not self.running():
            if started.poll() is not None:
                raise Fail('%s did not start\n%s' % (self.label, read_text(self.roaming / 'output.txt')[-2000:]))
            time.sleep(.05)

    def leave(self):
        if not self.running():
            return
        self.storage.mkdir(parents=True, exist_ok=True)
        write_text(self.storage / 'cmd.tmp', '@leave\n')
        (self.storage / 'cmd.tmp').replace(self.storage / 'ask.txt')
        deadline = time.time() + 10
        while self.running() and time.time() < deadline:
            time.sleep(.02)
        if self.running():
            self.stop()
        remove(self.storage)

    def stop(self):
        if self.running():
            try:
                os.kill(int(read_text(self.pid)), signal.SIGTERM if WINDOWS else signal.SIGKILL)
            except (ProcessLookupError, ValueError, OSError):
                pass
            while self.running():
                time.sleep(.05)

    def use(self, text):
        place = self.roaming / 'input.txt'
        write_text(self.roaming / 'input.tmp', text)
        (self.roaming / 'input.tmp').replace(place)
        while place.is_file():
            if not self.running():
                raise Fail('%s stopped during: %s' % (self.label, text))
            time.sleep(.01)

    def unseen(self):
        log = self.newest_log()
        if not log:
            return '', None, 0
        name, _, offset = read_text(self.seen).partition(' ') if self.seen.is_file() else ('', '', '')
        start = int(offset) if name == log.name and int(offset) <= log.stat().st_size else 0
        with open(log, 'rb') as f:
            f.seek(start)
            data = f.read()
        data = data[:data.rfind(b'\n') + 1]
        return data.decode('utf-8', 'replace'), log, start + len(data)


class Engine(Game):
    """Stands in for the running game."""
    low = True

    def __init__(self, ctx):
        self.bin64 = Path(ctx.bin64)
        self.library = self.bin64.parents[2]
        name = '%s-%s' % (ctx.root.name, hashlib.sha256(str(ctx.config).encode()).hexdigest()[:6])
        self.roaming = self.state = KIT / 'out' / 'sim' / name
        self.mods = self.roaming / 'Mods'
        self.mods.mkdir(parents=True, exist_ok=True)
        self.alive, self.pid = self.roaming / 'alive', self.roaming / 'pid'
        self.mode_file, self.port_file = self.roaming / 'mode', self.roaming / 'net.port'
        self._clients = {}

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
        if not self.running():
            return None
        return read_text(self.mode_file).strip() if self.mode_file.is_file() else 'offline'

    def net_port(self):
        if not self.port_file.is_file():
            return None
        parts = read_text(self.port_file).split()
        return int(parts[-1]) if parts else None

    def client(self, index):
        if index not in self._clients:
            self._clients[index] = ClientEngine(self, index)
        return self._clients[index]

    def known_clients(self):
        folder = self.roaming / 'clients'
        if folder.is_dir():
            for p in sorted(folder.glob('client*')):
                m = re.match(r'^client(\d+)$', p.name)
                if m:
                    self.client(int(m.group(1)))
        return [self._clients[k] for k in sorted(self._clients)]

    def stop_clients(self):
        for c in self.known_clients():
            c.stop()

    def start(self, loads, mode='offline'):
        prefix, flags = niceness(env('SETK_NICE', '10'))
        detached = {'creationflags': flags | 0x00000208} if WINDOWS else {'start_new_session': True}
        remove(self.newest_log())
        remove(self.roaming / 'paused.txt')
        remove(self.port_file)
        self.mode_file.write_text(mode, encoding='utf-8')
        extra = ['--hosted'] if mode == 'hosted' else ['--dedicated'] if mode == 'dedicated' else []
        with open(self.roaming / 'output.txt', 'wb') as out:
            started = subprocess.Popen(prefix + ['dotnet', str(program(self.bin64)), str(self.roaming), str(loads)] + extra, cwd=str(self.roaming),
                                       env=dict(os.environ, SETK_BIN64=str(self.bin64)), stdin=subprocess.DEVNULL, stdout=out, stderr=out, **detached)
        self.pid.write_text(str(started.pid), encoding='utf-8')
        while not self.running():
            if started.poll() is not None:
                raise Fail('the engine did not start\n' + read_text(self.roaming / 'output.txt')[-2000:])
            time.sleep(.05)

    def stop(self):
        self.stop_clients()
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


class Sim(Live):
    command = 'sim'
    inbox = 'ask.txt'   # Host.cs hands them on

    def context(self):
        return Context().need_mod().need_game()

    def runs_in(self, ctx):
        return Engine(ctx)

    def find_world(self):
        saves = Path(self.ctx.mods).parent / 'Saves' if self.ctx.mods else None
        wanted = self.ctx.cfg('world', 'source')
        found = sorted(saves.glob('*/' + wanted)) if saves and wanted else []
        self.source = Path(env('LT_SOURCE')) if env('LT_SOURCE') else found[0] if found else Path(self.ctx.game_content) / 'CustomWorlds' / 'Empty World'
        self.world = self.game.roaming / 'Saves' / '1' / self.ctx.cfg('world', 'name', re.sub('[^A-Za-z0-9]', '', self.name) + 'Sim')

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

    def binary_sector(self):
        return self.game.state / 'none'     # the engine does not ask about the file format

    def keep_last(self):
        pass

    def restore_last(self):
        pass

    def stop(self):
        self.game.stop()
        remove(self.bridge_storage())

    def stop_clients(self):
        self.game.stop_clients()

    def frozen(self, late):
        paused = self.game.roaming / 'paused.txt'
        if paused.is_file():
            return 'paused, with these screens open: ' + read_text(paused)
        return late and 'the mod or the engine is in an endless loop'

    def sources(self):
        return '%s %s' % (super().sources(), newest(self.game.bin64))

    def reload(self):
        self.stop_clients()
        if self.game.running() and newest(self.game.bin64) > self.game.pid.stat().st_mtime:
            self.game.stop()
        super().reload()

    def reload_session(self, tag='reload'):
        self.need_bridge()
        storage = self.bridge_storage()
        (storage / 'ready.txt').unlink()
        (storage / 'cmd.tmp').write_text('@%s\n' % tag)
        (storage / 'cmd.tmp').replace(storage / self.inbox)
        self.wait_ready()

    def ensure_mode(self, mode):
        current = self.game.mode()
        if current == mode:
            return
        if not self.game.running():
            self.up(mode=mode)
            return
        self.stop_clients()
        if current in ('offline', 'hosted') and mode in ('offline', 'hosted'):
            self.game.mode_file.write_text(mode, encoding='utf-8')
            self.reload_session(mode)
        else:
            self.stop()
            self.up(mode=mode)

    def ensure_client(self, index):
        if self.game.mode() == 'offline':
            self.ensure_mode('hosted')
        elif not self.game.running():
            self.up(mode='hosted')
        client = self.game.client(index)
        if client.running():
            return client
        port = self.game.net_port()
        if not port:
            raise Fail('server has no multiplayer port (mode=%s)' % self.game.mode())
        client.start(port)
        self.wait_client_ready(client, 120)
        return client

    def wait_client_ready(self, client, seconds=120):
        ready = client.storage / 'ready.txt'
        for _ in range(int(seconds * 20)):
            if ready.is_file():
                return
            self.need_client_alive(client, 'while joining')
            time.sleep(.05)
        raise Fail('%s did not finish joining within %ds' % (client.label, seconds))

    def need_client_alive(self, client, doing):
        self.need_alive(doing)
        text = client.unseen()[0]
        crashed = CRASH.search(text)
        if crashed and client.running():
            client.stop()
        if crashed or not client.running():
            out = read_text(client.roaming / 'output.txt')[-1500:]
            raise Fail('\n'.join(['%s crashed %s' % (client.label, doing)] + self.client_faults(client) + ([out] if out else [])))

    def client_faults(self, client):
        text, log, end = client.unseen()
        if log:
            client.seen.write_text('%s %d' % (log.name, end))
        return ['[%s] %s' % (client.label, line) for line in faults.describe(self.faults(text))]

    def new_faults(self):
        found = super().new_faults()
        for client in self.game.known_clients():
            if client.newest_log():
                found += self.client_faults(client)
        return found

    def leave_client(self, index):
        self.game.client(index).leave()

    def clear_clients(self, control):
        for client in self.game.known_clients():
            if client.running():
                control.send(['clear'], target=client.index)

    def up(self, mode='offline'):
        if self.game.running():
            if self.game.mode() != mode:
                self.ensure_mode(mode)
                return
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
        self.game.start(self.world, mode=mode)
        self.wait_ready(600)
        self.started('up', begun)


def needs_game(file):
    """Why a scenario cannot run here, or ''."""
    text = read_text(file)
    said = re.search(r'#\s*(needs the game.*)', text)
    step = re.search(r'^\s*(%s)\b' % 'shot|looks', text, re.M)
    return said.group(1) if said else step.group(1) if step else ''


def main(argv):
    if not argv or argv[0] in ('help', '-h', '--help'):
        print(__doc__)
        return 0
    if argv[0] not in COMMANDS:
        raise Fail('usage: setk sim %s (setk sim help)' % '|'.join(COMMANDS))
    sim = Sim()
    if argv[0] in ('errors', 'log', 'status'):
        return run(sim, argv[0], argv[1:])
    with alone(sim.busy, 'setk sim ' + ' '.join(argv)):
        return run(sim, argv[0], argv[1:])
