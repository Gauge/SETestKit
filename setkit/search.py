"""setk search <words>                          find game names containing every word: exact names first, then types
setk search uses <Type|Member|Type::Member>  find static references, including inherited members
setk search derives <Type>                   find descendants (also implements and inherits)

Each result is marked [allowed] or [forbidden] for mod scripts by the whitelist setk check uses.
Uses also accepts Type.Member. Short names can match several targets, listed in the total.
Shows 12 answers by default. Use --limit N or --all to see more.
"""
import argparse
from pathlib import Path

from . import update
from .builds import Build
from .common import KIT, Context, Fail, build_errors, dotnet_build
from .decompile import assemblies

PROJECT = KIT / 'testing' / 'SETestKit.Search'
MODES = dict(uses='uses', derives='derives', implements='derives', inherits='derives')


def program():
    def make(to):
        code, out = dotnet_build(PROJECT, '-t:Rebuild', '-c', 'Release', '-o', to)
        if code:
            raise Fail('game search did not build\n' + '\n'.join(build_errors(out, KIT) or [out[-1500:]]))
    return Build('search', 'SETestKit.Search.dll', update.stamp(f for f in PROJECT.iterdir() if f.suffix in ('.cs', '.csproj')), make)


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
    code, out = program().run(mode, limit, query, bin64, *(p.name for p in files))
    if code not in (0, 1, 2):
        raise Fail('game search failed\n' + out.strip() + '\nIf this is a kit fault: setk how report')
    print(out, end='')
    return code
