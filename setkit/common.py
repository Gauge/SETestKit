"""Shared by every setk command: the kit, the mod (setk.ini), the game, links, and how heavy to run.

The mod: the nearest setk.ini at or above the working directory, or SETK_CONFIG=<file>. Every path in
it is relative to its folder. The game: binarypath (Bin64) and output (the Mods folder), first match
wins: SETK_BIN64 / SETK_MODS, the mod's mdk.local.ini, the kit's local.ini, then Steam's libraries.
"""
import contextlib
import ctypes
import hashlib
import os
import re
import shlex
import shutil
import stat
import subprocess
import sys
import tempfile
import time
from pathlib import Path

WINDOWS = os.name == 'nt'
KIT = Path(__file__).resolve().parent.parent
APP = '244850'


def _writable(folder):
    """Whether this process can actually create files in folder (os.access lies on Windows directories)."""
    probe = Path(folder) / ('.setk-probe-%d' % os.getpid())
    try:
        probe.touch()
        probe.unlink()
        return True
    except OSError:
        return False


def kit_out():
    """Where this clone keeps its own builds and caches: KIT/out when writable, else a per-user temp folder."""
    here = KIT / 'out'
    if _writable(here if here.is_dir() else KIT):
        return here
    tag = (str(os.getuid()) + '-') if not WINDOWS else ''
    return Path(tempfile.gettempdir()) / ('setk-' + tag + hashlib.sha256(str(KIT).encode()).hexdigest()[:12])


def lasting_state():
    """The user's lasting state folder: XDG_STATE_HOME or ~/.local/state/setk on Linux, %LOCALAPPDATA%/setk on Windows."""
    if WINDOWS:
        base = Path(os.environ['LOCALAPPDATA']) if os.environ.get('LOCALAPPDATA') else Path.home() / 'AppData' / 'Local'
    else:
        base = Path(os.environ['XDG_STATE_HOME']) if os.environ.get('XDG_STATE_HOME') else Path.home() / '.local' / 'state'
    return base / 'setk'


def shared_state():
    """(folder, lasting): the user's lasting state folder when writable, else a per-user temp folder."""
    path = lasting_state()
    try:
        path.mkdir(parents=True, exist_ok=True)
        if _writable(path):
            return path, True
    except OSError:
        pass
    suffix = ('-' + str(os.getuid())) if not WINDOWS else ''
    return Path(tempfile.gettempdir()) / ('setk-shared' + suffix), False


def rel_or_abs(target, start):
    """POSIX relative path from start to target, falling back to absolute across drives."""
    try:
        return Path(os.path.relpath(target, start)).as_posix()
    except ValueError:
        return Path(target).as_posix()


class Fail(Exception):
    """A usage or setup problem: printed as 'setk: ...', exit status 2."""


def read_text(path):
    with open(path, encoding='utf-8-sig', errors='replace') as f:
        return f.read()


def write_text(path, text):
    """UTF-8 with LF endings on every system, so generated files are the same everywhere."""
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    with open(path, 'w', encoding='utf-8', newline='\n') as f:
        f.write(text)


# --- ini -------------------------------------------------------------------------------------------

def read_ini(path):
    """{section: {key: value}}. ; or # starts a comment line; ' ;' ends a value; the first value wins."""
    out, section = {}, {}
    if not path or not os.path.isfile(path):
        return out
    for line in read_text(path).splitlines():
        s = line.strip()
        if not s or s[0] in ';#':
            continue
        if s[0] == '[' and ']' in s:
            section = out.setdefault(s[1:s.index(']')].strip(), {})
        elif '=' in s:
            key, _, value = s.partition('=')
            section.setdefault(key.strip(), re.sub(r'(^|[ \t]+);.*$', '', value).strip())
    return out


def find_config():
    named = os.environ.get('SETK_CONFIG')
    if named:
        if not os.path.isfile(named):
            raise Fail('SETK_CONFIG=%s does not exist' % named)
        return Path(named).resolve()
    here = Path.cwd().resolve()
    for d in [here, *here.parents]:
        if (d / 'setk.ini').is_file():
            return d / 'setk.ini'
    return None


# --- the game --------------------------------------------------------------------------------------

NOT_SHIPPED = set('bin obj out test tests doc docs tools examples artifacts packages properties node_modules source src license readme .csproj .sln .slnx '
                  '.user .suo .dotsettings .md .ini .props .targets .sh .bat .ps1 .py .zip .7z .rar .gz .xz .blend .psd'.split())

def steam_roots():
    roots = []
    if WINDOWS:
        import winreg
        for hive, key, name in ((winreg.HKEY_CURRENT_USER, r'Software\Valve\Steam', 'SteamPath'),
                                (winreg.HKEY_LOCAL_MACHINE, r'SOFTWARE\WOW6432Node\Valve\Steam', 'InstallPath')):
            try:
                with winreg.OpenKey(hive, key) as k:
                    roots.append(Path(winreg.QueryValueEx(k, name)[0]))
            except OSError:
                pass
        roots.append(Path(r'C:\Program Files (x86)\Steam'))
    else:
        roots += [Path.home() / where for where in (
            '.local/share/Steam', '.steam/steam', '.steam/root', '.steam/debian-installation', 'snap/steam/common/.local/share/Steam',
            '.var/app/com.valvesoftware.Steam/.local/share/Steam', '.var/app/com.valvesoftware.Steam/data/Steam')]
    return [r for r in roots if r.is_dir()]


def mdk_projects(root):
    """All MDK2 projects at root or one folder down (outside build/test folders), relative to root."""
    skip = {'bin', 'obj', 'out', '.git', 'test', 'tests'}
    found = []
    for f in sorted(Path(root).glob('*.csproj')) + sorted(Path(root).glob('*/*.csproj')):
        if not skip & {p.lower() for p in f.relative_to(root).parts[:-1]} and 'Mal.Mdk2' in read_text(f):
            found.append(f.relative_to(root).as_posix())
    return found


def mdk_project(root):
    """The first MDK2 project at root or one folder down, relative to root, or ''."""
    found = mdk_projects(root)
    return found[0] if found else ''


def inside(folder, *names):
    """folder/name/..., spelled as it is there: Windows does not mind data/scripts."""
    for name in names:
        exact = folder / name
        folder = exact if exact.exists() or not folder.is_dir() else next((p for p in sorted(folder.iterdir()) if p.name.lower() == name.lower()), exact)
    return folder


def steam_libraries():
    """Steam's steamapps folders, in client order."""
    seen = set()
    for root in steam_roots():
        libraries = [root]
        vdf = root / 'steamapps' / 'libraryfolders.vdf'
        if vdf.is_file():
            libraries += [Path(p.replace('\\\\', '\\')) for p in re.findall(r'"path"\s+"([^"]+)"', read_text(vdf))]
        for lib in libraries:
            apps = (lib / 'steamapps').resolve()
            if apps not in seen:
                seen.add(apps)
                yield apps


def detect_game():
    """Bin64 from Steam's own list of libraries, or ''."""
    for apps in steam_libraries():
        exe = apps / 'common' / 'SpaceEngineers' / 'Bin64' / 'SpaceEngineers.exe'
        if exe.is_file():
            return str(exe.parent)
    return ''


def steamapps_of(bin64):
    """The steamapps folder holding bin64 (Bin64 -> SpaceEngineers -> common -> steamapps), or its nearest parent."""
    p = Path(os.path.abspath(bin64))
    return p.parents[2] if len(p.parents) > 2 else p.parent


def is_relative_to(path, base):
    """Path.is_relative_to for Python 3.8+."""
    try:
        Path(path).relative_to(base)
        return True
    except ValueError:
        return False


def detect_mods(bin64):
    """The game's Mods folder: %AppData% on Windows, inside the game's Proton prefix on Linux."""
    if WINDOWS:
        bases = [Path(os.environ.get('APPDATA', '')) / 'SpaceEngineers']
    elif bin64:
        libraries = ([steamapps_of(bin64)] if len(Path(os.path.abspath(bin64)).parents) > 2 else []) + list(steam_libraries())
        seen, bases = set(), []
        for apps in libraries:
            key = str(apps.resolve()) if apps.exists() else str(apps)
            if key not in seen:
                seen.add(key)
                bases.append(apps / 'compatdata' / APP / 'pfx/drive_c/users/steamuser/AppData/Roaming/SpaceEngineers')
    else:
        return ''
    for base in bases:
        if not base.is_dir():
            continue
        mods = base / 'Mods'
        if mods.is_dir():
            return str(mods)
        try:
            mods.mkdir(exist_ok=True)    # the game makes it with the first local mod
            return str(mods)
        except OSError:
            continue
    return ''


class Context:
    """Where everything is, for one command."""

    def __init__(self, root=None, *, config=None, detect_output=True):
        """The mod in folder root (with or without a setk.ini), or the one the working directory is in."""
        if config is not None:
            self.config = Path(config).resolve()
            self.root = self.config.parent
        elif root:
            self.root = Path(root).resolve()
            self.config = self.root / 'setk.ini' if (self.root / 'setk.ini').is_file() else None
        else:
            self.config = find_config()
            self.root = self.config.parent if self.config else None
        self.ini = read_ini(self.config)
        self.state = (self.root / 'out' / 'setk') if self.root else kit_out()
        self.bin64 = os.environ.get('SETK_BIN64') or self._machine('binarypath') or detect_game()
        self.mods = os.environ.get('SETK_MODS') or self._machine('output')
        if not self.mods and detect_output:
            self.mods = detect_mods(self.bin64)

    def _machine(self, key):
        for path in ([self.root / 'mdk.local.ini'] if self.root else []) + [KIT / 'local.ini']:
            value = read_ini(path).get('mdk', {}).get(key, '')
            if value and value.lower() != 'auto' and not value.startswith('<'):  # MDK's own default is "auto"
                return value
        return ''

    def cfg(self, section, key, default=''):
        return self.ini.get(section, {}).get(key) or default

    def path(self, value):
        """A setk.ini path made absolute against the mod root ('' stays None).
        Accepts mods:<Name> for the game's Mods folder on any OS, plus ~ and environment variables."""
        if not value:
            return None
        if value.startswith('mods:'):
            if not self.mods:
                raise Fail("path %r needs the game's Mods folder (set output in %s or mdk.local.ini, or SETK_MODS)" % (value, KIT / 'local.ini'))
            rest = os.path.expandvars(value[5:]).lstrip('/\\')
            return Path(os.path.normpath(Path(self.mods) / rest)) if rest else Path(os.path.normpath(self.mods))
        expanded = os.path.expanduser(os.path.expandvars(value))
        return Path(os.path.normpath(self.root / expanded))

    def cfg_path(self, section, key, default=''):
        return self.path(self.cfg(section, key, default))

    def cfg_list(self, section, key):
        return [v.strip() for v in self.cfg(section, key).split(',') if v.strip()]

    def need_mod(self):
        if not self.config:
            raise Fail('no setk.ini here or above %s (setk init writes one; SETK_CONFIG names one)' % os.getcwd())
        if not self.state.is_dir():
            write_text(self.state / '.gitignore', '*\n')  # reports and screenshots: nothing to commit
        return self

    def need_game(self, mods=False):
        where = 'set it in %s or the mod\'s mdk.local.ini' % (KIT / 'local.ini')
        if not self.bin64 or not (Path(self.bin64) / 'VRage.Game.dll').is_file():
            raise Fail("no game at binarypath '%s' (%s, or SETK_BIN64)" % (self.bin64, where))
        if mods and not (self.mods and os.path.isdir(self.mods)):
            raise Fail("no Mods folder at output '%s' (%s, or SETK_MODS)" % (self.mods, where))
        return self

    @property
    def game_content(self):
        content = Path(self.bin64).parent / 'Content' if self.bin64 else None
        return str(content) if content and content.is_dir() else None

    def scripts_and_content(self, project=None):
        """(scripts folder, content root). MDK2: the project's Source/ (or its folder) and Content/."""
        project = project if project is not None else self.cfg('mod', 'project')
        if project:
            folder = self.path(project).parent
            src = inside(folder, 'Source')
            source = src if src.is_dir() else folder
            return self.cfg_path('mod', 'scripts') or source, self.cfg_path('mod', 'content') or inside(folder, 'Content')
        content = self.cfg_path('mod', 'content', '.')
        return self.cfg_path('mod', 'scripts') or inside(content, 'Data', 'Scripts'), content

    def assemblies(self):
        """[(name, files)]: what the game compiles of a plain mod, in its order. A file beside the script folders is on its own."""
        scripts = self.scripts_and_content()[0]
        places = sorted(scripts.iterdir(), key=lambda p: (p.is_dir(), p.name.upper())) if scripts.is_dir() else []
        found = [(p.name, sorted(p.rglob('*.cs')) if p.is_dir() else [p] if p.suffix.lower() == '.cs' else []) for p in places]
        return [(name, files) for name, files in found if files]

    def ships(self):
        """What a plain mod is published with: [mod] copy, or all that is beside Data but a developer's own files."""
        content, named = self.cfg_path('mod', 'content', '.'), self.cfg('mod', 'copy').split()
        if named:
            return [p for p in (inside(content, n) for n in named) if p.exists()]
        return [p for p in sorted(content.iterdir()) if p.name[0] != '.' and p.name.lower() not in NOT_SHIPPED and p.suffix.lower() not in NOT_SHIPPED]


# --- running things: niced, one build node -----------------------------------------------------------

def niceness(value):
    """(command prefix, creation flags) that lower a process tree's priority by a Unix nice value."""
    value = int(value)
    if value <= 0:
        return [], 0
    if WINDOWS:
        return [], 0x40 if value >= 15 else 0x4000  # IDLE / BELOW_NORMAL_PRIORITY_CLASS, inherited by children
    return ['nice', '-n', str(value)], 0


def has_console():
    """Whether this process is attached to a console, with or without a window (False when started detached or by pythonw)."""
    return bool(ctypes.windll.kernel32.GetConsoleProcessList((ctypes.c_ulong * 1)(), 1))


def hidden_options(options):
    """options for subprocess that open no console window on Windows when setk has no console at all.

    A setk with no console (the update watcher, a pythonw parent) gives every console program it starts a fresh
    window that flashes up and vanishes. A setk with any console, including one with no window, is left as it
    was: its children share that console and their output still reaches it.
    """
    flags = options.get('creationflags', 0)
    if WINDOWS and not has_console() and not flags & (subprocess.DETACHED_PROCESS | subprocess.CREATE_NEW_CONSOLE):
        return dict(options, creationflags=flags | subprocess.CREATE_NO_WINDOW)
    return options


def hidden_run(*args, **options):
    """subprocess.run that never opens a console window."""
    return subprocess.run(*args, **hidden_options(options))


def hidden_popen(*args, **options):
    """subprocess.Popen that never opens a console window."""
    return subprocess.Popen(*args, **hidden_options(options))


_TESTING_WRITABLE = None


def _testing_writable():
    global _TESTING_WRITABLE
    if _TESTING_WRITABLE is None:
        _TESTING_WRITABLE = _writable(KIT / 'testing')
    return _TESTING_WRITABLE


def heavy(cmd, cwd=None, env=None, shell=False):
    """Runs cmd at low priority; (exit status, combined output). A missing program is status 127."""
    prefix, flags = niceness(os.environ.get('SETK_NICE', '10'))
    if shell:
        cmd = ' '.join(prefix + (['sh', '-c', shlex.quote(cmd)] if prefix else [cmd]))
    else:
        cmd = prefix + [str(c) for c in cmd]
    run_env = dict(os.environ, **(env or {}))
    run_env['DOTNET_CLI_UI_LANGUAGE'] = 'en'
    if not _testing_writable():
        run_env.setdefault('_SETK_ARTIFACTS', str(kit_out() / 'artifacts'))
    try:
        p = hidden_run(cmd, cwd=cwd and str(cwd), env=run_env, shell=shell, creationflags=flags,
                           stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    except FileNotFoundError as e:
        return 127, 'not found: %s' % e
    return p.returncode, p.stdout.decode('utf-8', 'replace').replace('\r\n', '\n')


def dotnet_build(project, *args, cwd=None, env=None):
    return heavy(['dotnet', 'build', project, *args, '-m:1', '-nr:false', '-v', 'quiet', '-clp:NoSummary'], cwd, env)


def build_errors(output, *strip):
    """The distinct error lines of a build, without the trailing [project]."""
    seen = []
    for line in output.splitlines():
        if re.search(r'\berror [A-Z]+\d+|: error ', line):
            line = re.sub(r' \[[^\]]*\]$', '', line.strip())
            for s in strip:
                line = line.replace(str(s) + os.sep, '')
            if line not in seen:
                seen.append(line)
    return seen


def git_bash():
    """Git for Windows' bash. Never System32's bash.exe, which is WSL: another filesystem."""
    git = shutil.which('git')
    for base in ([Path(git).resolve().parent.parent] if git else []) + [Path(r'C:\Program Files\Git')]:
        for exe in (base / 'bin' / 'bash.exe', base.parent / 'bin' / 'bash.exe'):
            if exe.is_file():
                return str(exe)
    raise Fail('this command needs bash: install Git for Windows')


def run_configured(command, cwd, env=None):
    """A command line from setk.ini, the same on every system: python is this Python, bash is bash."""
    first, _, rest = command.partition(' ')
    if first in ('python', 'python3', 'py'):
        command = ('call "%s" %s' if WINDOWS else '"%s" %s') % (sys.executable, rest)
    elif first == 'bash' and WINDOWS:
        command = 'call "%s" %s' % (git_bash(), rest)
    return heavy(command, cwd, env, shell=True)


# --- folders and links -------------------------------------------------------------------------------

def is_link(path):
    """A symbolic link, or on Windows a junction (which needs no administrator rights to make)."""
    try:
        st = os.lstat(path)
    except OSError:
        return False
    return stat.S_ISLNK(st.st_mode) or getattr(st, 'st_reparse_tag', 0) == 0xA0000003


def _remove_readonly(func, path, _exc):
    os.chmod(path, stat.S_IWRITE)
    func(path)


def remove(path):
    """Removes a file, a folder tree, or a link (never what the link points to)."""
    path = str(path)
    if is_link(path):
        is_junction = WINDOWS and getattr(os.lstat(path), 'st_reparse_tag', 0) == 0xA0000003
        os.rmdir(path) if WINDOWS and (os.path.isdir(path) or is_junction) else os.unlink(path)
    elif os.path.isdir(path):
        shutil.rmtree(path, onerror=_remove_readonly)
    elif os.path.exists(path):
        try:
            os.remove(path)
        except PermissionError:
            os.chmod(path, stat.S_IWRITE)
            os.remove(path)


def replace_file(src, dst):
    """Atomically replaces dst with src, retrying briefly on Windows when another process is reading dst."""
    src, dst = Path(src), Path(dst)
    for attempt in range(20):
        try:
            src.replace(dst)
            return
        except PermissionError:
            if not WINDOWS or attempt == 19:
                raise
            time.sleep(.05)


def link_folder(link, target):
    if is_link(link):
        remove(link)
    elif os.path.exists(link):
        raise Fail('%s is a real folder, not a setk link; move it away' % link)
    if WINDOWS:
        import _winapi
        _winapi.CreateJunction(str(Path(target).resolve()), str(link))
    else:
        os.symlink(str(Path(target).resolve()), str(link))


# --- one at a time ------------------------------------------------------------------------------------

def _lock(file, wait):
    """Whether this process now holds the lock on an open file. The system lets go of it when the process ends."""
    try:
        if WINDOWS:
            import msvcrt
            file.seek(1 << 20)  # past the text, which others read
            msvcrt.locking(file.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(file, fcntl.LOCK_EX | fcntl.LOCK_NB)
        return True
    except OSError:
        if not wait:
            return False
        time.sleep(.2)
        return None


@contextlib.contextmanager
def alone(path, what, seconds=900):
    """Holds path for this process. There is one game, so what uses it takes turns. Yields False at once when seconds
    is 0 and it is taken."""
    path.parent.mkdir(parents=True, exist_ok=True)
    with open(path, 'a+', encoding='utf-8') as file:
        begun, told = time.time(), False
        while True:
            got = _lock(file, seconds)
            if got is not None:
                break
            waited = time.time() - begun
            if waited > 2 and not told:
                told = True
                print('waiting for another setk: %s' % read_text(path).strip(), file=sys.stderr, flush=True)
            if waited > seconds:
                raise Fail('another setk has used the game for %d minutes: %s' % (seconds / 60, read_text(path).strip()))
        if got:
            file.seek(0)
            file.truncate()
            file.write('%s (process %d)\n' % (what, os.getpid()))
            file.flush()
        yield got


# --- load gate ---------------------------------------------------------------------------------------

def _windows_busy():
    idle, kernel, user = (ctypes.c_ulonglong() for _ in range(3))
    ctypes.windll.kernel32.GetSystemTimes(ctypes.byref(idle), ctypes.byref(kernel), ctypes.byref(user))
    return idle.value, kernel.value + user.value  # kernel time includes idle time


def _windows_queue():
    """Threads waiting for a processor, or 0 where the counter is missing."""
    try:
        pdh = ctypes.windll.pdh
        query, counter = ctypes.c_void_p(), ctypes.c_void_p()

        class Value(ctypes.Structure):
            _fields_ = [('status', ctypes.c_ulong), ('value', ctypes.c_double)]
        value = Value()
        if pdh.PdhOpenQueryW(None, None, ctypes.byref(query)):
            return 0
        try:
            if (pdh.PdhAddEnglishCounterW(query, r'\System\Processor Queue Length', None, ctypes.byref(counter))
                    or pdh.PdhCollectQueryData(query)
                    or pdh.PdhGetFormattedCounterValue(counter, 0x200, None, ctypes.byref(value))):
                return 0
            return value.value
        finally:
            pdh.PdhCloseQuery(query)
    except (OSError, AttributeError):
        return 0


def load_average():
    """Running plus waiting threads: Linux's 1-minute average; on Windows the same sum over 3 seconds."""
    if not WINDOWS:
        return os.getloadavg()[0]
    idle, total = _windows_busy()
    queue = []
    for _ in range(6):
        time.sleep(0.5)
        queue.append(_windows_queue())
    idle2, total2 = _windows_busy()
    busy = 1 - (idle2 - idle) / max(1, total2 - total)
    return busy * (os.cpu_count() or 1) + sum(queue) / len(queue)


def wait_for_load(what):
    limit, patience = float(os.environ.get('SETK_MAX_LOAD', '40')), int(os.environ.get('SETK_LOAD_WAIT', '3600'))
    waited = 0
    while limit:
        load = load_average()
        if load < limit:
            return
        if not waited:
            print('setk: load %.1f is over %g; waiting before %s (SETK_MAX_LOAD, SETK_LOAD_WAIT)' % (load, limit, what),
                  file=sys.stderr, flush=True)
        if waited >= patience:
            raise Fail('load still %.1f after %ds; giving up' % (load, waited))
        time.sleep(30)
        waited += 30
