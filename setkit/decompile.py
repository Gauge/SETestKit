"""setk decompile <Full.Type.Name> [assembly.dll]

The decompiled C# of one game type, to see what the game really does (save order, script loading,
storage paths, whitelists) instead of guessing. Without an assembly, the game's assemblies are
searched for the type. Use setk search to find its full name. Output is cached in out/decompiled, by version
of the game, and printed as its path. ilspycmd is
installed into .tools/ on first use (one NuGet download).
"""
import os
import re
import sys
from pathlib import Path

from . import update
from .common import KIT, WINDOWS, Context, Fail, heavy, kit_out, write_text

ASSEMBLIES = ('Sandbox.Game Sandbox.Common VRage.Game VRage SpaceEngineers.Game SpaceEngineers.ObjectBuilders VRage.Library '
              'VRage.Scripting VRage.Math VRage.Input VRage.Render VRage.Render11 Sandbox.Graphics VRage.Platform.Windows').split()


def assemblies(bin64):
    """First-party assembly candidates shared by search and decompile."""
    return sorted(p for p in bin64.iterdir()
                  if p.is_file() and p.suffix.lower() in ('.dll', '.exe')
                  and (p.stem.lower().startswith(('sandbox.', 'vrage.', 'spaceengineers.'))
                       or p.stem.lower() in ('vrage', 'spaceengineers')))


def main(argv):
    if not argv or argv[0].startswith('-'):
        print(__doc__)
        return 2
    kind = argv[0]
    bin64 = Path(Context().need_game().bin64)
    dest = kit_out() / 'decompiled' / update.game(bin64) / (re.sub(r'[^\w.+-]', '_', kind) + '.cs')
    if not dest.is_file():
        tools_dir = KIT / '.tools' if os.access(KIT, os.W_OK) else kit_out() / 'tools'
        tool = tools_dir / ('ilspycmd.exe' if WINDOWS else 'ilspycmd')
        if not tool.is_file():
            print('installing ilspycmd into %s' % tool.parent, file=sys.stderr)
            code, output = heavy(['dotnet', 'tool', 'install', 'ilspycmd', '--tool-path', tool.parent])
            if code and 'Format version is higher than supported' in output:
                # ilspycmd 10+ uses the .NET 10 tool format; fall back to the last .NET 8/9 release on .NET 9 SDKs.
                code, output = heavy(['dotnet', 'tool', 'install', 'ilspycmd', '--version', '9.1.0.7988', '--tool-path', tool.parent])
            if code:
                raise Fail('could not install ilspycmd\n%s' % output)
        if len(argv) > 1:
            candidates = [Path(argv[1]) if Path(argv[1]).is_file() else bin64 / argv[1]]
        else:
            candidates = list(dict.fromkeys([bin64 / (a + '.dll') for a in ASSEMBLIES] + assemblies(bin64)))
        for dll in candidates:
            # ilspycmd targets an older .NET; let it run on whatever runtime is installed
            code, source = heavy([tool, '-t', kind, dll], env={'DOTNET_ROLL_FORWARD': 'Major'}) if dll.is_file() else (1, '')
            if not code and re.search(r'\b(class|struct|interface|enum|delegate) ', source):
                print('found in %s' % dll.name, file=sys.stderr)
                write_text(dest, source)
                break
        else:
            raise Fail('%s not found in %s' % (kind, candidates[0] if len(argv) > 1 else 'the usual game assemblies; name the dll'))
    print(dest)
    return 0
