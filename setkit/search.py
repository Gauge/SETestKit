"""setk search <words> [--limit N | --all]    find game types and members by name
setk search uses <Type[::Member]> [--limit N | --all]    find places that reference it
setk search derives <Type> [--limit N | --all]    find descendants and interface implementations

Names contain every word, ignoring case. Search Type::Member to include the owner in the match.
For uses and derives, use a full type name or a unique short one. Uses also accepts Type.Member.
Definitions with the same full name in multiple assemblies are searched together.
Member names include all overloads, and a property or event includes its accessors. Each place
appears once by type and member name. Uses reads static references in signatures, attribute
constructors and IL. Reflection strings and native code are outside its scope. Derives follows
base classes and interfaces transitively. Both include private code. Names use + for nested
types and backtick arity for generics, as in setk decompile. Quote these names at the shell.
Reads the installed Sandbox, VRage and SpaceEngineers assemblies in Bin64 on each run. Shows
12 answers and the total by default. Exit 1 for no answers, 2 for bad arguments or a missing target.

    setk search cube grid
    setk search uses MyCubeGrid::AddBlock
    setk search derives Sandbox.ModAPI.IMyDoor
"""
import argparse
from pathlib import Path

from . import update
from .common import KIT, Context, Fail, alone, build_errors, dotnet_build, heavy, read_text, write_text
from .decompile import assemblies

PROJECT = KIT / 'testing' / 'SETestKit.Search'


def program():
    built = PROJECT / 'bin' / 'Release' / 'net9.0' / 'SETestKit.Search.dll'
    stamp = built.with_suffix('.built')
    now = update.stamp(f for f in PROJECT.iterdir() if f.suffix in ('.cs', '.csproj'))
    with alone(KIT / 'out' / 'search-build', 'building game search'):
        if not built.is_file() or not stamp.is_file() or read_text(stamp) != now:
            code, out = dotnet_build(PROJECT, '-c', 'Release')
            if code:
                raise Fail('game search did not build\n' + '\n'.join(build_errors(out, KIT) or [out[-1500:]]))
            write_text(stamp, now)
    return built


def main(argv):
    if not argv:
        print(__doc__.strip())
        return 2
    mode = argv[0].lower() if argv[0].lower() in ('uses', 'derives') else 'names'
    parser = argparse.ArgumentParser(prog='setk search' + (' ' + mode if mode != 'names' else ''))
    parser.add_argument('query', nargs='+' if mode == 'names' else None)
    display = parser.add_mutually_exclusive_group()
    display.add_argument('--all', action='store_true')
    display.add_argument('--limit', type=int, default=12, metavar='N')
    args = parser.parse_intermixed_args(argv[1:] if mode != 'names' else argv)
    if args.limit < 1:
        parser.error('--limit must be positive')
    query = ' '.join(args.query) if mode == 'names' else args.query
    if not query.strip():
        parser.error('give a name to search for')
    bin64 = Path(Context().need_game().bin64)
    files = assemblies(bin64)
    limit = 2147483647 if args.all else min(args.limit, 2147483647)
    code, out = heavy(['dotnet', program(), mode, limit, query, bin64, *(p.name for p in files)])
    if code not in (0, 1, 2):
        raise Fail('game search failed\n' + out.strip())
    print(out, end='')
    return code
