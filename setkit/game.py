"""The running game, the same on every system. live.py drives this; game_linux.py and game_windows.py
fill in how a process is started, found, shown input and photographed."""
import os
import shutil
import time
from pathlib import Path

from . import lowcfg, png
from .common import KIT, WINDOWS, Fail, lasting_state, shared_state, steamapps_of


def env(name, default=''):
    return os.environ.get(name) or str(default)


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
        for name in ('SpaceEngineers.cfg.user', 'LastSession.user.sbl', 'added', 'world'):
            src, dst = legacy / name, self.state / name
            if src.is_file() and not dst.is_file():
                shutil.copy2(src, dst)
                try:
                    src.unlink()
                except OSError:
                    pass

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

    def stop(self):
        """Stops the game this harness started (never one the player did) and restores their settings."""
        self.kill()
        if not self.played():  # a running game would write its config over the restored one
            lowcfg.restore(str(self.cfg), str(self.cfg_backup))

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

    @staticmethod
    def wait(done, seconds):
        for _ in range(int(seconds * 2)):
            if done():
                return True
            time.sleep(.5)
        return bool(done())
