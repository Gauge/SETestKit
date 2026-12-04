"""setk new <Name> [--folder <script folder>] [--dir <parent>] [--no-git]

A new MDK2 mod, ready for every setk command, in <parent>/<Name> (default: current folder). The files
come from templates/mod/:

  <folder>.csproj, mdk.ini      the mod (MDK2); the project name is the script folder, which names
                                every world's storage folder: never rename it after publishing
  mdk.local.ini                 this machine's game and Mods folder (not committed)
  Source/                       a session component and a pure rules class
  Content/metadata.mod          everything in Content/ ships at the mod root
  tests/<Name>.Tests            xunit on .NET 9 over the real game assemblies, with SETestKit.Testing
  tests/setk.local.props        this machine's SETestKit path (not committed)
  tests/live/                   scenarios and the mod's own commands, for setk test
  tools/validate.py             build and test
  setk.ini, AGENTS.md, CLAUDE.md, .gitignore, <Name>.slnx, and a fresh git repository
"""
import argparse
import re
import shutil
import subprocess
from pathlib import Path
from xml.sax.saxutils import escape

from .common import KIT, Context, Fail, read_text, write_text


def main(argv):
    ap = argparse.ArgumentParser(prog='setk new', description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('name')
    ap.add_argument('--folder')
    ap.add_argument('--dir')
    ap.add_argument('--no-git', action='store_true')
    args = ap.parse_args(argv)

    name = args.name.strip()
    pascal = ''.join(word[0].upper() + word[1:] for word in re.findall('[A-Za-z0-9]+', name))
    if not re.fullmatch('[A-Za-z][A-Za-z0-9]*', pascal) or not re.fullmatch(r"[\w '.,()!-]+", name) or '--' in name:
        raise Fail("'%s': start with a letter; letters, digits, spaces and simple punctuation only" % name)
    folder = args.folder or pascal
    if not re.fullmatch('[A-Za-z][A-Za-z0-9_]*', folder):
        raise Fail('--folder must be letters, digits and _')
    parent = Path(args.dir or '.').resolve()
    in_out = parent == KIT / 'out' or (KIT / 'out') in parent.parents
    if parent == KIT or (KIT in parent.parents and not (args.dir and in_out)):
        raise Fail('refusing to create a mod inside SETestKit (%s); run setk new from another folder or pass --dir <parent>' % KIT)
    dest = parent / pascal
    if dest.exists():
        raise Fail('%s already exists' % dest)

    tokens = {'name': name, 'name_regex': re.escape(name).replace('\\ ', ' '), 'pascal': pascal, 'folder': folder}

    template = KIT / 'templates' / 'mod'
    try:
        for source in sorted(p for p in template.rglob('*') if p.is_file()):
            relative = source.relative_to(template).as_posix().replace('_gitignore', '.gitignore')
            relative = relative.replace('__pascal__', pascal).replace('__folder__', folder)
            write_text(dest / relative, re.sub(r'\{\{(\w+)\}\}', lambda m: tokens[m.group(1)], read_text(source)))
        write_text(dest / 'tests/setk.local.props',
                   '<Project>\n  <!-- This machine only (not committed). -->\n  <PropertyGroup>\n    <SetkRoot>%s</SetkRoot>\n  </PropertyGroup>\n</Project>\n'
                   % escape(KIT.as_posix()))
        ctx = Context(dest)
        write_text(dest / 'mdk.local.ini', '; This machine only (not committed). MDK2, the tests and setk all read it.\n'
                   '[mdk]\nbinarypath=%s\noutput=%s\n' % (ctx.bin64 or 'auto', ctx.mods or 'auto'))
    except OSError as e:
        raise Fail('cannot write to %s (%s); use --dir <writable folder>' % (dest.parent, e.strerror or e))

    if not args.no_git and shutil.which('git'):
        subprocess.run(['git', '-C', str(dest), 'init', '-q', '-b', 'main'])
    print('created %s' % dest)
    print('  next, in that folder: setk test, setk lint, setk check')
    return 0
