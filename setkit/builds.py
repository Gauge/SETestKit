"""Keep each running .NET program on the build it started with."""
import contextlib
import os
import subprocess

from .common import WINDOWS, Fail, alone, hidden_popen, kit_out, niceness, remove, write_text

if WINDOWS:
    from .game_windows import started
else:
    from .game_linux import started


class Build:
    def __init__(self, name, dll, stamp, make):
        self.home = kit_out() / 'builds' / name
        self.output = self.home / 'versions' / stamp
        self.program = self.output / dll
        self.make = make

    @contextlib.contextmanager
    def _ready(self):
        """Serialize builds and keep cleanup from racing a launch."""
        with alone(self.home / 'build', 'building ' + self.home.name):
            done = self.output / 'built'
            if not (done.is_file() and self.program.is_file()):
                stage = self.home / 'staging'
                remove(stage)
                remove(self.output)
                try:
                    self.make(stage)
                    if not (stage / self.program.name).is_file():
                        raise Fail('the build did not write ' + str(self.program))
                    write_text(stage / done.name, '')
                    self.output.parent.mkdir(parents=True, exist_ok=True)
                    stage.rename(self.output)
                finally:
                    remove(stage)
            self._prune()
            yield

    def _prune(self):
        for folder in self.output.parent.iterdir():
            leases = self.home / 'running' / folder.name
            for lease in leases.glob('*'):
                pid, token = map(int, lease.name.split('-'))
                if token != started(pid):
                    remove(lease)
            if folder != self.output and not any(leases.glob('*')):
                try:
                    remove(folder / 'built')
                    remove(folder)
                except OSError:     # a DLL can still be closing on Windows; try again next time
                    continue
                remove(leases)

    def ensure(self):
        with self._ready():
            pass

    def start(self, args, prefix=(), **options):
        with self._ready():
            process = hidden_popen([*prefix, 'dotnet', str(self.program), *map(str, args)], stdin=subprocess.DEVNULL, **options)
            token = started(process.pid)
            if token:
                leases = self.home / 'running' / self.output.name
                try:
                    leases.mkdir(parents=True, exist_ok=True)
                    (leases / ('%d-%d' % (process.pid, token))).touch()
                except OSError:
                    process.kill()
                    process.wait()
                    raise
            return process

    def run(self, *args, env=None):
        prefix, flags = niceness(os.environ.get('SETK_NICE', '10'))
        run_env = dict(os.environ, **env) if env else None
        try:
            with self.start(args, prefix=prefix, creationflags=flags, env=run_env,
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT) as process:
                try:
                    out, _ = process.communicate()
                except BaseException:
                    if process.poll() is None:
                        process.kill()
                    raise
        except FileNotFoundError as e:
            return 127, 'not found: %s' % e
        return process.returncode, out.decode('utf-8', 'replace').replace('\r\n', '\n')
