"""setk publish [--owner-approved-release] [--change-note TEXT]

Compare the default branch's last commit with the installed Workshop version. The current version
must be installed and item details readable by Steam's web API. The live metadata.mod is kept if present.
Set [mod] workshop in the committed setk.ini. This updates an existing item.
The default branch comes from origin or the only Git remote. A local-only repository
uses init.defaultBranch or its sole main/master branch.

--owner-approved-release uploads the files and optional change note. Players get the update at once.
An AI passes this flag only after the mod's owner approved this very release.
Steam must be running and signed in as the owner for the upload.
--change-note TEXT is the note players see in the Workshop change history.
The title, description, pictures, tags and visibility stay as the owner set them.

On Windows, uses the game's steam_api64.dll. On Linux, uses a compatible local libsteam_api.so,
including copies in Steam's game libraries. SETK_STEAM_API names an existing Steamworks library file
to use on either system, such as the redistributable from a local Steamworks SDK.
"""
import argparse
import ctypes as c
import filecmp
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
from contextlib import ExitStack, contextmanager, nullcontext
from pathlib import Path

from .common import (APP, NOT_SHIPPED, WINDOWS, Context, Fail, alone, build_errors, hidden_run,
                     dotnet_build, find_config, inside, is_link, is_relative_to, read_text, remove, shared_state, steam_libraries, write_text)
from .workshop import item_id
from .workshop_posts import COMMUNITY, Steam, clean, number

if WINDOWS:
    from .game_windows import flush_native_output, steam_api_paths, steam_running
else:
    from .game_linux import flush_native_output, steam_api_paths, steam_running


def git(repo, *args, optional=False):
    env = dict(os.environ, GIT_TERMINAL_PROMPT='0', GIT_LFS_SKIP_SMUDGE='1', GIT_NO_LAZY_FETCH='1')
    try:
        result = hidden_run(['git', '-C', str(repo), *map(str, args)], capture_output=True,
                                encoding='utf-8', errors='replace', stdin=subprocess.DEVNULL, env=env,
                                timeout=30 if args[0] == 'ls-remote' else None)
    except (FileNotFoundError, subprocess.TimeoutExpired) as e:
        raise Fail(f'publish needs Git and its default branch information ({clean(str(e))})') from None
    if result.returncode and not (optional and result.returncode == 1):
        raise Fail(f'git {args[0]} failed: {clean(result.stderr or result.stdout)[:400]}')
    return result.stdout.strip()


def default_branch(repo):
    remotes = git(repo, 'remote').splitlines()
    remote_name = 'origin' if 'origin' in remotes else remotes[0] if len(remotes) == 1 else None
    if remote_name:
        remote = git(repo, 'ls-remote', '--symref', '--', remote_name, 'HEAD')
        match = re.search(r'^ref: refs/heads/(.+)\tHEAD$', remote, flags=re.M)
        if match:
            return match[1]
    elif not remotes:
        configured = git(repo, 'config', '--get', 'init.defaultBranch', optional=True)
        branches = git(repo, 'for-each-ref', '--format=%(refname:short)', 'refs/heads').splitlines()
        local = [name for name in ('main', 'master') if name in branches]
        if configured in branches:
            return configured
        if len(local) == 1:
            return local[0]
    raise Fail('cannot identify the default branch; configure origin with a default branch')


def checked_path(source, path):
    if not is_relative_to(path.resolve(), source):
        raise Fail(f'release build path is outside the committed copy: {path.name}')
    return path


def developer_file(name, directory):
    name = name.lower()
    if name.startswith('.'):
        return True
    if directory:
        return name in {'test', 'tests', 'obj', 'bin', 'out', 'docs', 'tools', 'mdk'}
    if re.match(r'(?:third[-_ ]?party[-_ ]?)?(?:licen[cs]es?|licensing|copying|copyright|notices?)(?:[._ -]|$)', name):
        return False
    return (Path(name).suffix in NOT_SHIPPED or name.endswith('.debug.cs') or
            name in {'modinfo.sbmi', 'setk.ini', 'readme'})


def build(ctx, source, folder):
    output = folder / 'packed'
    project = ctx.cfg_path('mod', 'project')
    if project:
        checked_path(source, project)
        if not project.is_file():
            raise Fail(f'no project {ctx.cfg("mod", "project")} in the committed copy')
        write_text(project.parent / 'mdk.local.ini', f'[mdk]\nbinarypath={ctx.bin64}\noutput={output}\n')
        code, log = dotnet_build(project, '-c', 'Release', cwd=project.parent,
                                 env={'MdkArguments': f'-output "{output}"'})
        if code:
            raise Fail('release build failed:\n' + ('\n'.join(build_errors(log, source)[:10]) or log[-2000:]))
        made = [path for path in output.iterdir() if path.is_dir()] if output.is_dir() else []
        if len(made) != 1:
            raise Fail(f'expected one packed mod from the release build, found {len(made)}')
        output = made[0]
    else:
        content = checked_path(source, ctx.scripts_and_content()[1]).resolve()
        if not content.is_dir():
            raise Fail('the committed copy has no [mod] content folder')
        output.mkdir()
        for path in ctx.ships():
            relative = checked_path(source, path).resolve()
            if relative == content or not is_relative_to(relative, content):
                raise Fail('[mod] copy must name files or directories inside [mod] content')
            if developer_file(path.name, path.is_dir()):
                continue
            if path.is_dir():
                shutil.copytree(path, output / path.name, symlinks=True)
            else:
                shutil.copy2(path, output / path.name, follow_symlinks=False)
        for path in (output / 'Data', output / 'Data' / 'Scripts'):
            actual = inside(path.parent, path.name)
            if actual != path and actual.is_dir():
                actual.rename(path)
    return output


def files(folder, *, release=False):
    """Regular files by their Workshop paths. Keep the release tree self-contained."""
    if is_link(folder):
        raise Fail('release and installed Workshop folders must be real directories')
    found = {}

    def walk(directory):
        for path in directory.iterdir():
            name = path.relative_to(folder).as_posix()
            if is_link(path):
                raise Fail(f'linked file or directory in {"release" if release else "Workshop copy"}: {clean(name)}')
            subdir = path.is_dir()
            if release and directory == folder and developer_file(path.name, subdir):
                if subdir:
                    shutil.rmtree(path)
                else:
                    path.unlink()
            elif subdir:
                walk(path)
            elif path.is_file():
                if release and path.stat().st_size < 1024:
                    with path.open('rb') as f:
                        if f.readline().rstrip(b'\r\n') == b'version https://git-lfs.github.com/spec/v1':
                            raise Fail(f'missing Git LFS content for {clean(name)} in the committed copy')
                found[name] = path
            else:
                raise Fail(f'expected a regular file in the Workshop contents: {clean(name)}')

    walk(folder)
    return found


def differences(new, old):
    return [
        ('added', sorted(new.keys() - old.keys())),
        ('removed', sorted(old.keys() - new.keys())),
        ('changed', sorted(name for name in new.keys() & old.keys() if not filecmp.cmp(new[name], old[name], shallow=False))),
    ]


def report(item, commit, counts):
    print(f'Workshop {item}, commit {clean(commit)[:120]}', flush=True)
    for label, names in counts:
        if names:
            sample = ', '.join(clean(name)[:90] for name in names[:3])
            more = f', +{len(names) - 3} more' if len(names) > 3 else ''
            prefix = 'warning: ' if label == 'removed' else ''
            print(f'{prefix}{label} {len(names)}: {sample}{more}', flush=True)
    if not any(names for _, names in counts):
        print('No files differ from the live version.', flush=True)


def details(steam, item):
    info = steam.details(item)
    try:
        owner = number(info['creator'])
        updated = number(info['time_updated'])
        if number(info['publishedfileid']) != int(item) or number(info['consumer_app_id']) != int(APP):
            raise Fail(f'Workshop {item} is not a Space Engineers item')
        if not (0 < owner < 2**64 and updated > 0):
            raise ValueError()
    except (KeyError, TypeError, ValueError):
        raise Fail(f'Steam gave no owner or live version for Workshop {item}') from None
    return owner, updated


def installed_version(apps, item):
    manifest = apps / 'workshop' / f'appworkshop_{APP}.acf'
    if manifest.is_file():
        installed = re.search(r'"WorkshopItemsInstalled"\s*\{((?:[^{}]|\{[^{}]*\})*)\}', read_text(manifest))
        match = re.search(rf'"{item}"\s*\{{[^}}]*?"timeupdated"\s*"(\d+)"', installed[1]) if installed else None
        if match:
            return int(match[1])
    return None


def live_copy(libraries, item, updated):
    for apps in libraries:
        folder = apps / 'workshop' / 'content' / APP / item
        if folder.is_dir() and installed_version(apps, item) == updated and any(folder.iterdir()):
            return folder
    raise Fail(f'no current live copy of Workshop {item}; subscribe on Steam and let it finish downloading')


P, U64, U32, BOOL = c.c_void_p, c.c_uint64, c.c_uint32, c.c_bool


class SubmitResult(c.Structure):
    _fields_ = [('result', c.c_int), ('needs_agreement', BOOL), ('item', U64)]


def bind(api, name, result, *types):
    function = getattr(api, 'SteamAPI_' + name)
    function.restype, function.argtypes = result, types
    return function


class Client:
    def __init__(self, api):
        self.api = api
        self.user = self.interface('SteamUser', 21, 23)
        self.ugc = self.interface('SteamUGC', 16, 22)
        self.utils = self.interface('SteamUtils', 10, 10)
        self.shutdown = bind(api, 'Shutdown', None)
        self.account = bind(api, 'ISteamUser_GetSteamID', U64, P)
        self.logged_on = bind(api, 'ISteamUser_BLoggedOn', BOOL, P)
        self.start = bind(api, 'ISteamUGC_StartItemUpdate', U64, P, U32, U64)
        self.content = bind(api, 'ISteamUGC_SetItemContent', BOOL, P, U64, c.c_char_p)
        self.submit = bind(api, 'ISteamUGC_SubmitItemUpdate', U64, P, U64, c.c_char_p)
        self.completed = bind(api, 'ISteamUtils_IsAPICallCompleted', BOOL, P, U64, P)
        self.result = bind(api, 'ISteamUtils_GetAPICallResult', BOOL, P, U64, P, c.c_int, c.c_int, P)
        if hasattr(api, 'SteamAPI_InitFlat'):
            self.init_flat = bind(api, 'InitFlat', c.c_int, P)
        else:
            self.init_safe = bind(api, 'InitSafe', BOOL)

    def interface(self, name, oldest, newest):
        for version in range(newest, oldest - 1, -1):
            accessor = f'{name}_v{version:03}'
            if hasattr(self.api, 'SteamAPI_' + accessor):
                return bind(self.api, accessor, P)
        raise AttributeError(f'no compatible {name} interface')

    @contextmanager
    def connect(self, owner):
        previous = {key: os.environ.get(key) for key in ('SteamAppId', 'SteamGameId')}
        os.environ.update({key: APP for key in previous})
        try:
            if hasattr(self, 'init_flat'):
                error = c.create_string_buffer(1024)
                if self.init_flat(error):
                    raise Fail('Steam could not open Space Engineers: ' + clean(error.value.decode('utf-8', 'replace')))
            elif not self.init_safe():
                raise Fail('Steam could not open Space Engineers; start Steam and sign in')
            try:
                user = self.user()
                if not user or not self.logged_on(user):
                    raise Fail('Steam is not signed in and online')
                if self.account(user) != owner:
                    raise Fail('the account signed in to Steam does not own this Workshop item')
                yield
            finally:
                self.shutdown()
        finally:
            for key, old in previous.items():
                if old is None:
                    os.environ.pop(key, None)
                else:
                    os.environ[key] = old

    def upload(self, item, output, note):
        ugc, utils = self.ugc(), self.utils()
        if not ugc or not utils:
            raise Fail('Steam did not provide Workshop access for Space Engineers')
        update = self.start(ugc, int(APP), int(item))
        if update in (0, 2**64 - 1) or not self.content(ugc, update, str(output).encode('utf-8')):
            raise Fail('Steam refused the Workshop update folder before submission')
        call = self.submit(ugc, update, note.encode('utf-8') if note else None)
        if not call:
            raise Fail('Steam refused to submit the Workshop update')
        failed, reply = BOOL(), SubmitResult()
        deadline = time.monotonic() + 1800
        while not self.completed(utils, call, c.byref(failed)):
            if time.monotonic() >= deadline:
                raise Fail(f'no answer from Steam for Workshop {item}; check the page before retrying')
            time.sleep(.2)
        got = self.result(utils, call, c.byref(reply), c.sizeof(reply), 3404, c.byref(failed))
        if failed.value or not got or reply.item != int(item) or reply.result != 1:
            raise Fail(f'Steam did not confirm Workshop {item} (result {reply.result}); check the page before retrying')
        if reply.needs_agreement:
            raise Fail(f'Steam requires the Workshop agreement for item {item}; check the page before retrying')


def client(bin64, libraries):
    override = os.environ.get('SETK_STEAM_API')
    candidates = [Path(override)] if override else steam_api_paths(bin64, libraries)
    legacy = None
    for path in candidates:
        if path.is_file():
            try:
                found = Client(c.CDLL(str(path.resolve())))
            except (OSError, AttributeError) as e:
                if override:
                    raise Fail(f'cannot use SETK_STEAM_API: {clean(str(e))}') from None
            else:
                if override or hasattr(found, 'init_flat'):
                    return found
                if legacy is None:
                    legacy = found
    if legacy:
        return legacy
    raise Fail('no compatible local Steamworks library; set SETK_STEAM_API to an existing library file')


@contextmanager
def quiet_native_output():
    """The native library writes to process streams, bypassing Python's streams."""
    sys.stdout.flush()
    sys.stderr.flush()
    flush_native_output()
    with open(os.devnull, 'wb') as sink, ExitStack() as restore:
        for fd in (1, 2):
            saved = os.dup(fd)
            restore.callback(os.close, saved)
            restore.callback(os.dup2, saved, fd)
            os.dup2(sink.fileno(), fd)
        try:
            yield
        finally:
            flush_native_output()


def verify(steam, item, before):
    last = ''
    for _ in range(12):
        try:
            after = details(steam, item)
            if after[0] == before[0] and after[1] > before[1]:
                print(f'Steam confirms Workshop {item} updated: {COMMUNITY}/sharedfiles/filedetails/?id={item}')
                return
        except Fail as e:
            last = f' ({e})'
        time.sleep(2)
    raise Fail(f'Steam accepted Workshop {item}, but its new version is unverified{last}; check the page before retrying')


def main(argv):
    parser = argparse.ArgumentParser(prog='setk publish', allow_abbrev=False)
    parser.add_argument('--owner-approved-release', action='store_true')
    parser.add_argument('--change-note')
    args = parser.parse_args(argv)
    if args.change_note and '\0' in args.change_note:
        raise Fail('the change note contains a NUL character')
    config = find_config()
    if not config:
        raise Fail('no setk.ini here; run setk publish in the mod repository')
    repo = Path(git(config.parent, 'rev-parse', '--show-toplevel')).resolve()
    branch = git(repo, 'branch', '--show-current')
    default = default_branch(repo)
    if branch != default:
        raise Fail(f'publish requires the default branch {default}; found {branch or "detached HEAD"}')
    sha = git(repo, 'rev-parse', 'HEAD')
    commit = git(repo, 'show', '-s', '--format=%h %s', sha)
    if git(repo, 'status', '--porcelain'):
        print('warning: uncommitted changes are excluded', flush=True)

    work = Path(tempfile.mkdtemp(prefix='setk-publish-')).resolve()
    try:
        source = work / 'source'
        git(repo, 'clone', '--quiet', '--no-checkout', '--no-hardlinks', '--', repo, source)
        tree = git(source, 'ls-tree', '-rz', sha).split('\0')
        if any(entry.startswith(('120000 ', '160000 ')) for entry in tree):
            raise Fail('the committed release contains symbolic links or submodules; publish needs self-contained files')
        git(source, 'checkout', '--quiet', '--no-recurse-submodules', '--detach', sha)
        ctx = Context(config=source / config.relative_to(repo), detect_output=False)
        value = ctx.cfg('mod', 'workshop')
        if not value:
            raise Fail('no Workshop id in the committed setk.ini; set [mod] workshop to the existing item id')
        try:
            item = item_id(value)
        except argparse.ArgumentTypeError as e:
            raise Fail(f'committed setk.ini [mod] workshop: {e}') from None
        ctx.bin64 = Context(config=config, detect_output=False).need_game().bin64
        common = Path(ctx.bin64).resolve().parent.parent
        game_library = [common.parent] if common.name.lower() == 'common' else []
        libraries = list(dict.fromkeys([*game_library, *steam_libraries()]))
        lock = alone(shared_state()[0] / 'publish' / item, f'publishing Workshop {item}', seconds=0)
        with lock if args.owner_approved_release else nullcontext(True) as free:
            if not free:
                raise Fail(f'another setk publish is updating Workshop {item}')
            steam = Steam()
            before = details(steam, item)
            live_copy(libraries, item, before[1])
            output = build(ctx, source, work)
            live = live_copy(libraries, item, before[1])
            new, old = files(output, release=True), files(live)
            if not new:
                raise Fail('the release build produced no mod files')
            metadata = next((file for name, file in old.items() if name.lower() == 'metadata.mod'), None)
            if metadata:
                for name in [name for name in new if name.lower() == 'metadata.mod']:
                    new.pop(name).unlink()
                new[metadata.name] = Path(shutil.copy2(metadata, output))
            counts = differences(new, old)
            report(item, commit, counts)
            if args.owner_approved_release and (any(names for _, names in counts) or args.change_note):
                if git(repo, 'rev-parse', 'HEAD') != sha or git(repo, 'branch', '--show-current') != default:
                    raise Fail('the checked-out commit or branch changed during the build; review the release again')
                if details(steam, item) != before:
                    raise Fail('the live Workshop version changed during the build; review the release again')
                if not steam_running():
                    raise Fail('Steam is not running; start it and sign in as the Workshop owner')
                with quiet_native_output():
                    native = client(ctx.bin64, libraries)
                    with native.connect(before[0]):
                        native.upload(item, output, args.change_note)
                verify(steam, item, before)
    finally:
        remove(work)
    return 0
