"""The game on Linux: Proton in a headless gamescope. Input goes by XTEST to gamescope's own XWayland
display and frames are read back with XGetImage, so nothing appears on the desktop.

Environment: LIVE_LOW (1: 960x540 at 20 fps, lowest graphics, niced and pinned; 0: full size),
LIVE_WIDTH/HEIGHT/FPS, LIVE_NICE (19), LIVE_CPUS (0-7), LIVE_PULSAR (1: through Pulsar and its
plugins), LIVE_PROTON, LIVE_RUNTIME, LIVE_STEAM, LIVE_ALLOW_PREFIX_CHANGE.
"""
import ctypes
import os
import re
import shutil
import signal
import subprocess
from pathlib import Path

from .common import APP, KIT, Fail, kit_out, read_text, steam_roots, steamapps_of
from .game import Game, env

GAME = re.compile(r'^(\.\./Pulsar/Legacy\.exe|/.*/Bin64/SpaceEngineers\.exe|[A-Z]:\\.*\\Bin64\\SpaceEngineers\.exe)( |$)')


def started(pid):
    """Start tick of a living process. A zombie has already released its files."""
    try:
        fields = read_text('/proc/%d/stat' % pid).rsplit(')', 1)[1].split()
        return int(fields[19]) if fields[0] != 'Z' else 0
    except (OSError, IndexError, ValueError):
        return 0


def processes():
    """(pid, command line) of every process but this one."""
    for d in os.listdir('/proc'):
        if d.isdigit() and int(d) != os.getpid():
            try:
                with open('/proc/%s/cmdline' % d, 'rb') as f:
                    line = f.read().replace(b'\0', b' ').decode('utf-8', 'replace').strip()
            except OSError:
                continue
            if line:
                yield int(d), line


def steam_running():
    return any(re.match(r'(\S*/)?steam( |$)', line) for _, line in processes())


def flush_native_output():
    ctypes.cdll.LoadLibrary(None).fflush(None)


def steam_api_paths(bin64, libraries):
    for root in steam_roots():
        yield root / 'linux64' / 'libsteam_api.so'
        yield root / 'steamrt64' / 'libsteam_api.so'
    for apps in libraries:
        for pattern in ('*/libsteam_api.so', '*/*/libsteam_api.so', '*/*/*/libsteam_api.so',
                        '*/*/Plugins/*/libsteam_api.so'):
            yield from sorted((apps / 'common').glob(pattern))


def powershell_policy():
    return ''


class LinuxGame(Game):
    defaults = {'LIVE_WIDTH': 960, 'LIVE_HEIGHT': 540, 'LIVE_FPS': 20}

    def __init__(self, ctx):
        super().__init__(ctx)
        self.compat = Path(str(ctx.mods).split('/pfx/')[0]) if '/pfx/' in str(ctx.mods) else steamapps_of(ctx.bin64) / 'compatdata' / APP
        self.library = self.compat.parent.parent if '/pfx/' in str(ctx.mods) else steamapps_of(ctx.bin64)
        roots = steam_roots()
        self.steam = Path(env('LIVE_STEAM') or next((r for r in roots if (r / 'steamapps').resolve() == self.library.resolve()), None)
                          or next((r for r in roots if (r / 'config' / 'config.vdf').is_file()), None)
                          or next(iter(roots), Path.home() / '.local/share/Steam'))
        self.display_file = self.state / 'display'
        self.xse = kit_out() / 'bin' / 'xse'
        self._window_id = None

    # --- what is running ---

    def _pids(self, test):
        return [pid for pid, line in processes() if test(line)]

    def _gamescope(self):
        return self._pids(lambda line: re.match(r'(\S*/)?gamescope --backend headless ', line)
                          and ('SpaceEngineers.exe' in line or 'Pulsar/Legacy.exe' in line))

    def running(self):
        return bool(self._gamescope()) and bool(self._pids(GAME.match))

    def alive(self):
        return bool(self._gamescope())  # running() also wants the game inside, which a booting one has not yet

    def played(self):
        return not self._gamescope() and bool(self._pids(lambda line: GAME.match(line) or 'AppId=' + APP in line))

    def game_pid(self):
        if not self._gamescope():
            return None, 0
        pids = self._pids(GAME.match) or self._gamescope()
        pid = pids[0]
        return pid, started(pid)

    def steam_running(self):
        return steam_running()

    # --- Proton ---

    def proton(self):
        if env('LIVE_PROTON'):
            return Path(env('LIVE_PROTON'))
        # Only the tool Steam maps to this app, else its global default ("0"). Never guess: another
        # Proton rewrites the prefix.
        vdf = self.steam / 'config' / 'config.vdf'
        mapping = read_text(vdf).partition('"CompatToolMapping"')[2] if vdf.is_file() else ''
        for key in (APP, '0'):
            m = re.search(r'"%s"\s*\{[^}]*?"name"\s+"([^"]+)"' % key, mapping)
            if m:
                for d in (self.steam / 'compatibilitytools.d', self.steam / 'steamapps/common', self.library / 'common'):
                    if (d / m.group(1) / 'proton').is_file():
                        return d / m.group(1)
                return None
        return None

    def prefix_problem(self, proton):
        """The prefix records the Proton that last ran it; a different one upgrades or downgrades it."""
        want = re.search(r'^CURRENT_PREFIX_VERSION="(.*)"', read_text(proton / 'proton'), re.M)
        version = self.compat / 'version'
        have = read_text(version).splitlines()[0].strip() if version.is_file() and read_text(version).strip() else ''
        if not have or (want and want.group(1) == have) or env('LIVE_ALLOW_PREFIX_CHANGE') == '1':
            return None
        return '%s would rewrite the prefix, which %s last ran; set LIVE_PROTON, or LIVE_ALLOW_PREFIX_CHANGE=1 to accept' % (
            want.group(1) if want else proton, have)

    def runtime(self):
        if env('LIVE_RUNTIME'):
            return Path(env('LIVE_RUNTIME'))
        for name in ('SteamLinuxRuntime_4', 'SteamLinuxRuntime_sniper'):
            for base in (self.steam / 'steamapps/common', self.library / 'common'):
                if (base / name / '_v2-entry-point').is_file():
                    return base / name
        return None

    # --- start and stop ---

    def low_settings(self):
        # FullscreenWindow fills gamescope's small nested screen
        return {'WindowMode': 1, 'ScreenWidth': self.width, 'ScreenHeight': self.height, 'RefreshRate': self.fps * 1000}

    def launch(self):
        if not shutil.which('gamescope'):
            raise Fail('gamescope is not installed (needed by setk live)')
        self._build_xse()
        proton, runtime = self.proton(), self.runtime()
        if not proton or not runtime:
            raise Fail('no Proton mapped for %s (%s) or no Steam Linux Runtime (%s)' % (APP, proton, runtime))
        problem = self.prefix_problem(proton)
        if problem:
            raise Fail(problem)
        if self._gamescope():
            raise Fail('gamescope is already running; setk live down first')

        # Silence: a null sink, removed again by stop.
        if shutil.which('pactl'):
            sinks = subprocess.run(['pactl', 'list', 'short', 'sinks'], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL).stdout
            if b'live_game_null' not in sinks:
                made = subprocess.run(['pactl', 'load-module', 'module-null-sink', 'sink_name=live_game_null',
                                       'sink_properties=device.description=LiveGameNull'], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
                (self.state / 'null-sink').write_bytes(made.stdout)

        self.display_file.unlink(missing_ok=True)
        self._window_id = None
        common = self.steam / 'steamapps/common'
        # Pulsar tells Proton from Windows by STEAM_COMPAT_PROTON and exits on the Windows path without it.
        compat_lib = self.compat.parent.parent
        lib_paths = ':'.join(dict.fromkeys(str(p) for p in (self.steam / 'steamapps', self.library, compat_lib)))
        environ = dict(os.environ, SteamAppId=APP, SteamGameId=APP, SteamOverlayGameId=APP, STEAM_COMPAT_APP_ID=APP,
                       SteamClientLaunch='1', SteamEnv='1', STEAM_COMPAT_PROTON='1',
                       STEAM_COMPAT_CLIENT_INSTALL_PATH=str(self.steam), STEAM_COMPAT_DATA_PATH=str(self.compat),
                       STEAM_COMPAT_INSTALL_PATH=str(self.bin64.parent),
                       STEAM_COMPAT_LIBRARY_PATHS=lib_paths,
                       STEAM_COMPAT_TOOL_PATHS='%s:%s' % (proton, runtime),
                       STEAM_COMPAT_MOUNTS='%s:%s' % (common / 'Steamworks Shared', runtime),
                       STEAM_COMPAT_SHADER_PATH=str(self.library / 'shadercache' / APP), STEAM_COMPAT_FLAGS='search-cwd',
                       DISABLE_MANGOHUD='1', ENABLE_GAMESCOPE_WSI='0', PULSE_SINK='live_game_null')
        wrap = []
        if self.low:
            wrap += ['nice', '-n', env('LIVE_NICE', '19')]
            if shutil.which('taskset'):
                wrap += ['taskset', '-c', env('LIVE_CPUS', '0-7')]
        size = [str(self.width), str(self.height)]
        cmd = wrap + ['gamescope', '--backend', 'headless', '-W', size[0], '-H', size[1], '-w', size[0], '-h', size[1],
                      '-r', str(self.fps), '--force-windows-fullscreen', '--',
                      'env', '-u', 'WAYLAND_DISPLAY', 'sh', '-c', 'echo "$DISPLAY" > "$0"; exec "$@"', str(self.display_file),
                      str(runtime / '_v2-entry-point'), '--verb=waitforexitandrun', '--',
                      str(proton / 'proton'), 'waitforexitandrun'] + self.command()
        with open(self.state / 'gamescope.log', 'wb') as log:
            subprocess.Popen(cmd, cwd=str(self.bin64), env=environ, stdin=subprocess.DEVNULL, stdout=log,
                             stderr=subprocess.STDOUT, start_new_session=True)
        if not self.wait(lambda: self.display_file.is_file() and self.display_file.stat().st_size, 30):
            raise Fail('gamescope did not start; see %s' % (self.state / 'gamescope.log'))

    def kill(self):
        if self._gamescope():  # ours: never a game the player started
            for pid in self._pids(GAME.match)[:1]:
                self._signal(pid)
            if not self.wait(lambda: not self._gamescope(), 40):
                for pid in self._gamescope():
                    self._signal(pid)
            self.wait(lambda: not self._pids(lambda line: str(self.compat) in line), 20)
        sink = self.state / 'null-sink'
        if sink.is_file():
            module = read_text(sink).strip()
            if module and shutil.which('pactl'):
                subprocess.run(['pactl', 'unload-module', module], stderr=subprocess.DEVNULL)
            sink.unlink()
        self.display_file.unlink(missing_ok=True)
        self._window_id = None

    @staticmethod
    def _signal(pid):
        try:
            os.kill(pid, signal.SIGTERM)
        except OSError:
            pass

    # --- input and frames ---

    def _build_xse(self):
        source = KIT / 'setkit' / 'xse.c'
        if not self.xse.is_file() or self.xse.stat().st_mtime < source.stat().st_mtime:
            if not shutil.which('gcc'):
                raise Fail('could not build %s (gcc is not installed)' % source)
            self.xse.parent.mkdir(parents=True, exist_ok=True)
            if subprocess.run(['gcc', '-O2', '-o', str(self.xse), str(source), '-lXtst', '-lX11']).returncode:
                raise Fail('could not build %s (gcc and libXtst headers)' % source)

    def _xse(self, *args):
        self._build_xse()
        if not self.display_file.is_file():
            raise Fail('the game is not running')
        done = subprocess.run([str(self.xse)] + [str(a) for a in args], env=dict(os.environ, DISPLAY=read_text(self.display_file).strip()),
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        if done.returncode:
            raise Fail(done.stderr.decode('utf-8', 'replace').strip())
        return done.stdout.decode('utf-8', 'replace')

    def size(self):
        return self.width, self.height

    def click(self, x, y, button=1): self._xse('click', x, y, button)
    def key(self, chord, hold=200): self._xse('key', chord, hold)
    def type(self, text): self._xse('type', text)

    def hold_one(self, name, down, x=None, y=None):
        place = (self.width // 2 if x is None else x, self.height // 2 if y is None else y) if down else ()
        self._xse('down' if down else 'up', name, *place)

    def frame(self):
        ppm = self.state / 'frame.ppm'
        if self._window_id:
            try:
                self._xse('shot', self._window_id, ppm)
            except Fail:
                self._window_id = None
        if not self._window_id:
            windows = self._xse('find', 'Space Engineers').split()
            if not windows:
                raise Fail('no game window')
            self._window_id = windows[0]
            self._xse('shot', self._window_id, ppm)
        data = ppm.read_bytes()
        ppm.unlink()
        _, size, _, rgb = data.split(b'\n', 3)
        width, height = map(int, size.split())
        return width, height, rgb

    def game_path(self, path):
        return 'C:\\' + str(path).split('/drive_c/')[-1].replace('/', '\\')

    def doctor(self, ok, missing, warn):
        for tool in ('gamescope', 'gcc', 'pactl'):
            (ok if shutil.which(tool) else missing)(tool, shutil.which(tool) or 'needed by setk live')
        probe = subprocess.run(['gcc', '-E', '-x', 'c', '-'], input=b'#include <X11/extensions/XTest.h>',
                               stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) if shutil.which('gcc') else None
        if probe and probe.returncode == 0:
            ok('XTest headers', 'found')
        else:
            missing('XTest headers', 'install libXtst-devel (Fedora) or libxtst-dev (Debian)')
        proton, runtime = self.proton(), self.runtime()
        if proton:
            ok('Proton', str(proton))
            problem = self.prefix_problem(proton)
            (warn if problem else ok)('Proton prefix', problem or 'matches %s' % self.compat)
        else:
            missing('Proton', 'no compatibility tool mapped to Space Engineers in Steam (or set LIVE_PROTON)')
        (ok if runtime else missing)('Steam Linux Runtime', str(runtime or 'install SteamLinuxRuntime_sniper (or set LIVE_RUNTIME)'))
