"""The game on Windows. There is no headless display here and the game reads the real cursor through
DirectInput, so it runs in a small window that stays behind yours. For each click, key press or
screenshot the window comes forward for a moment; then your window and cursor go back where they were.
From a hold to its release it stays in front: the game lets go of all input while it is behind.

Environment: LIVE_LOW (1: a 960x540 window, lowest graphics, muted, low priority and pinned; 0: your
own settings), LIVE_WIDTH/HEIGHT, LIVE_NICE (10), LIVE_CPUS (0-7), LIVE_PULSAR. LIVE_FPS has no effect:
the frame rate follows the monitor.
"""
import ctypes
import os
import shutil
import subprocess
import time
import zlib
from contextlib import contextmanager
from pathlib import Path
from ctypes import wintypes as w

from . import png
from .common import APP, Fail, niceness, read_text, write_text
from .game import Game, env, mouse_button

user32 = ctypes.WinDLL('user32', use_last_error=True)
kernel32 = ctypes.WinDLL('kernel32', use_last_error=True)

ULONG_PTR = ctypes.c_size_t
for dll, name, result, arguments in (
        (user32, 'GetForegroundWindow', w.HWND, []),
        (user32, 'SetForegroundWindow', w.BOOL, [w.HWND]),
        (user32, 'BringWindowToTop', w.BOOL, [w.HWND]),
        (user32, 'ShowWindow', w.BOOL, [w.HWND, ctypes.c_int]),
        (user32, 'IsIconic', w.BOOL, [w.HWND]),
        (user32, 'IsWindowVisible', w.BOOL, [w.HWND]),
        (user32, 'SetWindowPos', w.BOOL, [w.HWND, w.HWND, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, w.UINT]),
        (user32, 'GetWindowThreadProcessId', w.DWORD, [w.HWND, ctypes.POINTER(w.DWORD)]),
        (user32, 'GetWindowTextW', ctypes.c_int, [w.HWND, w.LPWSTR, ctypes.c_int]),
        (user32, 'GetClientRect', w.BOOL, [w.HWND, ctypes.POINTER(w.RECT)]),
        (user32, 'ClientToScreen', w.BOOL, [w.HWND, ctypes.POINTER(w.POINT)]),
        (user32, 'GetCursorPos', w.BOOL, [ctypes.POINTER(w.POINT)]),
        (user32, 'SetCursorPos', w.BOOL, [ctypes.c_int, ctypes.c_int]),
        (user32, 'AttachThreadInput', w.BOOL, [w.DWORD, w.DWORD, w.BOOL]),
        (user32, 'MapVirtualKeyW', w.UINT, [w.UINT, w.UINT]),
        (user32, 'VkKeyScanW', ctypes.c_short, [w.WCHAR]),
        (kernel32, 'GetCurrentThreadId', w.DWORD, []),
        (kernel32, 'OpenProcess', w.HANDLE, [w.DWORD, w.BOOL, w.DWORD]),
        (kernel32, 'CloseHandle', w.BOOL, [w.HANDLE]),
        (kernel32, 'TerminateProcess', w.BOOL, [w.HANDLE, w.UINT]),
        (kernel32, 'SetProcessAffinityMask', w.BOOL, [w.HANDLE, ULONG_PTR]),
        (kernel32, 'CreateToolhelp32Snapshot', w.HANDLE, [w.DWORD, w.DWORD]),
        (kernel32, 'GetProcessTimes', w.BOOL, [w.HANDLE] + [ctypes.POINTER(w.FILETIME)] * 4)):
    function = getattr(dll, name)
    function.restype, function.argtypes = result, arguments


class PROCESSENTRY32W(ctypes.Structure):
    _fields_ = [('dwSize', w.DWORD), ('cntUsage', w.DWORD), ('th32ProcessID', w.DWORD), ('th32DefaultHeapID', ULONG_PTR),
                ('th32ModuleID', w.DWORD), ('cntThreads', w.DWORD), ('th32ParentProcessID', w.DWORD),
                ('pcPriClassBase', w.LONG), ('dwFlags', w.DWORD), ('szExeFile', w.WCHAR * 260)]


class MOUSEINPUT(ctypes.Structure):
    _fields_ = [('dx', w.LONG), ('dy', w.LONG), ('mouseData', w.DWORD), ('dwFlags', w.DWORD), ('time', w.DWORD), ('extra', ULONG_PTR)]


class KEYBDINPUT(ctypes.Structure):
    _fields_ = [('wVk', w.WORD), ('wScan', w.WORD), ('dwFlags', w.DWORD), ('time', w.DWORD), ('extra', ULONG_PTR)]


class INPUT(ctypes.Structure):
    class _Union(ctypes.Union):
        _fields_ = [('mi', MOUSEINPUT), ('ki', KEYBDINPUT)]
    _anonymous_ = ('u',)
    _fields_ = [('type', w.DWORD), ('u', _Union)]


KEYS = {'ctrl': 0x11, 'control': 0x11, 'shift': 0x10, 'alt': 0x12, 'return': 0x0D, 'enter': 0x0D, 'escape': 0x1B, 'esc': 0x1B,
        'space': 0x20, 'tab': 0x09, 'backspace': 0x08, 'slash': 0xBF, 'equal': 0xBB, 'minus': 0xBD, 'period': 0xBE, 'comma': 0xBC,
        'insert': 0x2D, 'delete': 0x2E, 'home': 0x24, 'end': 0x23, 'prior': 0x21, 'page_up': 0x21, 'pageup': 0x21, 'next': 0x22, 'page_down': 0x22, 'pagedown': 0x22,
        'left': 0x25, 'up': 0x26, 'right': 0x27, 'down': 0x28}
KEYS.update(('f%d' % n, 0x6F + n) for n in range(1, 13))
EXTENDED = set(range(0x21, 0x29)) | {0x2D, 0x2E}
BUTTONS = {1: (0x02, 0x04), 2: (0x20, 0x40), 3: (0x08, 0x10)}  # left, middle, right, numbered as X11 does


def processes():
    """{pid: executable name in lower case}"""
    entry = PROCESSENTRY32W()
    entry.dwSize = ctypes.sizeof(entry)
    snapshot = kernel32.CreateToolhelp32Snapshot(2, 0)
    if snapshot in (0, -1, w.HANDLE(-1).value):
        return {}
    found = {}
    more = kernel32.Process32FirstW(w.HANDLE(snapshot), ctypes.byref(entry))
    while more:
        found[entry.th32ProcessID] = entry.szExeFile.lower()
        more = kernel32.Process32NextW(w.HANDLE(snapshot), ctypes.byref(entry))
    kernel32.CloseHandle(snapshot)
    return found


def started(pid):
    """When a living process started, so that a reused pid is never taken for it."""
    handle = kernel32.OpenProcess(0x1000, False, pid)
    if not handle:
        return 0
    times = [w.FILETIME() for _ in range(4)]
    found = kernel32.GetProcessTimes(handle, *map(ctypes.byref, times))
    kernel32.CloseHandle(handle)
    created, exited = times[:2]
    if not found or exited.dwHighDateTime or exited.dwLowDateTime:
        return 0
    return created.dwHighDateTime << 32 | created.dwLowDateTime


def send(*inputs):
    array = (INPUT * len(inputs))(*inputs)
    if user32.SendInput(len(inputs), array, ctypes.sizeof(INPUT)) != len(inputs):
        raise Fail('Windows refused the input (is a window running as administrator in front?)')


def keyboard(vk=0, scan=0, flags=0):
    event = INPUT(type=1)
    event.ki = KEYBDINPUT(vk, scan, flags, 0, 0)
    return event


def press(vk, down):
    send(keyboard(vk, user32.MapVirtualKeyW(vk, 0), (0 if down else 2) | (1 if vk in EXTENDED else 0)))


def mouse(flags):
    event = INPUT(type=0)
    event.mi = MOUSEINPUT(0, 0, 0, flags, 0, 0)
    send(event)


def key_code(name):
    if name.lower() in KEYS:
        return KEYS[name.lower()]
    code = user32.VkKeyScanW(name) if len(name) == 1 else -1
    if code == -1:
        raise Fail("unknown key '%s'" % name)
    return code & 0xFF


def steam_running():
    return 'steam.exe' in processes().values()


def flush_native_output():
    ctypes.cdll.ucrtbase.fflush(None)


def steam_api_paths(bin64, libraries):
    yield Path(bin64) / 'steam_api64.dll'


def powershell_policy():
    """Windows PowerShell's effective execution policy, or '' when PowerShell is missing or fails."""
    exe = shutil.which('powershell.exe')
    if not exe:
        candidate = Path(os.environ.get('SystemRoot', r'C:\Windows')) / 'System32' / 'WindowsPowerShell' / 'v1.0' / 'powershell.exe'
        exe = str(candidate) if candidate.is_file() else None
    if not exe:
        return ''
    try:
        done = subprocess.run(
            [exe, '-NoProfile', '-NonInteractive', '-Command', 'Get-ExecutionPolicy'],
            stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            timeout=10, creationflags=subprocess.CREATE_NO_WINDOW,
        )
    except (OSError, subprocess.SubprocessError):
        return ''
    if done.returncode != 0:
        return ''
    lines = [line.strip().lstrip('\ufeff') for line in done.stdout.decode('utf-8', 'replace').splitlines() if line.strip()]
    return lines[-1] if lines else ''


class WindowsGame(Game):
    defaults = {'LIVE_WIDTH': 960, 'LIVE_HEIGHT': 540, 'LIVE_FPS': 20}
    GAMES = ('spaceengineers.exe', 'legacy.exe')
    _kept = None    # the player's window and cursor while the game is in front

    def __init__(self, ctx):
        super().__init__(ctx)
        self.pid_file = self.state / 'game.pid'
        try:
            user32.SetProcessDPIAware()  # so window sizes and the cursor are in real pixels
        except AttributeError:
            pass

    # --- what is running ---

    def _pid(self):
        """The game this harness started, or None."""
        if self.pid_file.is_file():
            pid, since = map(int, read_text(self.pid_file).split())
            if started(pid) == since and processes().get(pid) in self.GAMES:
                return pid
        return None

    def running(self):
        return self._pid() is not None

    def played(self):
        return self._pid() is None and 'spaceengineers.exe' in processes().values()

    def game_pid(self):
        pid = self._pid()
        return (pid, started(pid)) if pid else (None, 0)

    def steam_running(self):
        return steam_running()

    # --- start and stop ---

    def low_settings(self):
        # A window (0), and silence: there is no null sink to send the sound to
        return {'WindowMode': 0, 'ScreenWidth': self.width, 'ScreenHeight': self.height,
                'GameVolume': 0, 'Music_Volume': 0, 'VoiceChatVolume': 0}

    def launch(self):
        environ = dict(os.environ, SteamAppId=APP, SteamGameId=APP, SteamOverlayGameId=APP)
        _, flags = niceness(env('LIVE_NICE', '10')) if self.low else ([], 0)
        show = subprocess.STARTUPINFO(dwFlags=subprocess.STARTF_USESHOWWINDOW, wShowWindow=4)  # SW_SHOWNOACTIVATE
        game = subprocess.Popen(self.command(), cwd=str(self.bin64), env=environ, startupinfo=show,
                                creationflags=flags | subprocess.DETACHED_PROCESS | subprocess.CREATE_NEW_PROCESS_GROUP,
                                stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        if self.low:
            first, _, last = env('LIVE_CPUS', '0-7').partition('-')
            cpus = range(int(first), min(int(last or first), (os.cpu_count() or 1) - 1) + 1)
            if cpus:
                kernel32.SetProcessAffinityMask(int(game._handle), sum(1 << n for n in cpus))
        write_text(self.pid_file, '%d %d' % (game.pid, started(game.pid)))
        game.returncode = 0  # it outlives this command; nothing to wait for

    def kill(self):
        pid = self._pid()
        if pid:
            handle = kernel32.OpenProcess(1, False, pid)
            if handle:
                kernel32.TerminateProcess(handle, 0)
                kernel32.CloseHandle(handle)
            self.wait(lambda: not started(pid) or pid not in processes(), 40)
        if self.pid_file.is_file():
            self.pid_file.unlink()

    # --- the window ---

    def window(self):
        """The game's main window: the largest visible one it has."""
        pid, found = self._pid(), []

        @ctypes.WINFUNCTYPE(w.BOOL, w.HWND, w.LPARAM)
        def each(hwnd, _):
            owner = w.DWORD()
            user32.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
            if owner.value == pid and user32.IsWindowVisible(hwnd):
                width, height = self.client(hwnd)
                found.append((width * height, hwnd))
            return True
        if pid:
            user32.EnumWindows(each, 0)
        if not found:
            raise Fail('no game window')
        return max(found)[1]

    @staticmethod
    def client(hwnd):
        rect = w.RECT()
        user32.GetClientRect(hwnd, ctypes.byref(rect))
        return rect.right, rect.bottom

    def size(self):
        return self.client(self.window())

    @contextmanager
    def focused(self, keep=False):
        """The game in front, for as long as the input takes; then the player's window and cursor back.
        While a key or button is held (setk do hold) it stays in front, and keep leaves it there for the one
        going down now: the game lets go of all input in a frame it is not in front."""
        hwnd = self._take()
        try:
            yield hwnd
            time.sleep(.2)
        finally:
            if not (keep or self.held):
                self._give_back()

    def _take(self):
        hwnd = self.window()
        if self._kept is None:
            cursor = w.POINT()
            user32.GetCursorPos(ctypes.byref(cursor))
            self._kept = user32.GetForegroundWindow(), cursor
        if user32.GetForegroundWindow() == hwnd:
            return hwnd
        self._front(hwnd)
        # The switch completes when the game's thread next reads its messages: a busy frame later.
        for _ in range(60):
            if user32.GetForegroundWindow() == hwnd:
                break
            time.sleep(.05)
        else:
            if not self.held:
                self._give_back()
            raise Fail('Windows would not bring the game to the front')
        time.sleep(.4)  # the game takes the mouse and keyboard on its next frames
        return hwnd

    def let_go(self):
        self._give_back()

    def _give_back(self):
        """The player's window and cursor, as they were before the game came forward."""
        if self._kept is None:
            return
        (before, cursor), self._kept = self._kept, None
        user32.SetCursorPos(cursor.x, cursor.y)
        try:
            hwnd = self.window()
        except Fail:  # the game is gone
            hwnd = None
        if before and before != hwnd:
            self._front(before)
            if hwnd:
                user32.SetWindowPos(hwnd, w.HWND(1), 0, 0, 0, 0, 0x13)  # to the bottom, without moving or activating

    @staticmethod
    def _front(hwnd):
        # Windows only lets the thread that has the foreground hand it over: join its input queue first.
        ours = kernel32.GetCurrentThreadId()
        theirs = user32.GetWindowThreadProcessId(user32.GetForegroundWindow(), None)
        joined = theirs and theirs != ours and user32.AttachThreadInput(ours, theirs, True)
        if user32.IsIconic(hwnd):
            user32.ShowWindow(hwnd, 9)
        user32.BringWindowToTop(hwnd)
        user32.SetForegroundWindow(hwnd)
        if joined:
            user32.AttachThreadInput(ours, theirs, False)

    # --- input and frames ---

    @staticmethod
    def _point(hwnd, x, y):
        point = w.POINT(int(x), int(y))
        user32.ClientToScreen(hwnd, ctypes.byref(point))
        user32.SetCursorPos(point.x, point.y)
        time.sleep(.2)

    def click(self, x, y, button=1):
        down, up = BUTTONS[int(button)]
        with self.focused() as hwnd:
            self._point(hwnd, x, y)
            for flags in (down, up):
                mouse(flags)
                time.sleep(.12)

    def hold_one(self, name, down, x=None, y=None):
        """One key or mouse button (mouse1-3) down or up, until the other. The cursor goes to x, y of the window,
        or its middle, before a button goes down: never over another window."""
        button = mouse_button(name)
        code = None if button else key_code(name)

        def up():
            mouse(BUTTONS[button][1]) if button else press(code, False)
        if not down:   # even when the game is no longer in front: Windows would keep it down
            up()
            time.sleep(.05)  # a frame, so the game sees it let go before its window goes behind
            return
        sent = False
        try:
            with self.focused(keep=True) as hwnd:
                if button:
                    width, height = self.client(hwnd)
                    self._point(hwnd, width // 2 if x is None else x, height // 2 if y is None else y)
                    mouse(BUTTONS[button][0])
                else:
                    press(code, True)
                sent = True
                time.sleep(.05)
        except BaseException:  # Ctrl+C while the game takes it: not held, so not left down either
            if sent:
                up()
            raise

    def key(self, chord, hold=200):
        codes = [key_code(k) for k in chord.split('+')]
        with self.focused():
            for code in codes:
                press(code, True)
                time.sleep(.03)
            time.sleep(int(hold) / 1000)
            for code in reversed(codes):
                press(code, False)
                time.sleep(.03)

    def type(self, text):
        with self.focused():
            for unit in memoryview(text.encode('utf-16-le')).cast('H'):
                send(keyboard(0, unit, 4), keyboard(0, unit, 6))
                time.sleep(.03)

    def frame(self):
        """The game's own screenshot (F4): other programs cannot reliably read a Direct3D window."""
        folder = self.roaming / 'Screenshots'
        before = set(folder.glob('*.png'))
        self.key('F4', 120)
        for _ in range(40):
            time.sleep(.25)
            for path in set(folder.glob('*.png')) - before:
                try:
                    picture = png.load(path)
                    path.unlink()
                    return picture
                except (OSError, ValueError, zlib.error):
                    pass  # still being written
        raise Fail('the game took no screenshot (is it still bound to F4?)')

    def game_path(self, path):
        return str(path)

    def doctor(self, ok, missing, warn):
        ok('game window', 'a small window behind yours; it comes forward briefly for clicks, keys and screenshots, and stays in front while a key is held')
