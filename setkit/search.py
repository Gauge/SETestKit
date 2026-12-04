"""setk search <words>                          find game names containing every word: exact names first, then types
setk search uses <Type|Member|Type::Member>  find static references, including inherited members
setk search derives <Type>                   find descendants (also implements and inherits)

Uses also accepts Type.Member. Short names can match several targets, listed in the total.
Shows 12 answers by default. Use --limit N or --all to see more.
"""
import argparse
from pathlib import Path

from . import update
from .common import KIT, Context, Fail, alone, build_errors, dotnet_build, heavy, read_text, write_text
from .decompile import assemblies

PROJECT = KIT / 'testing' / 'SETestKit.Search'
MODES = dict(uses='uses', derives='derives', implements='derives', inherits='derives')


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
    verb = argv[0].lower()
    mode = MODES.get(verb, 'names')
    parser = argparse.ArgumentParser(prog='setk search' + (' ' + verb if mode != 'names' else ''))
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
        raise Fail('game search failed\n' + out.strip() + '\nIf this is a kit fault: setk how report')
    print(out, end='')
    return code
