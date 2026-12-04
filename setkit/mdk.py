"""setk mdk [--yes]    makes a plain mod an MDK2 project. Recommended, not needed: setk tests both

MDK2 (github.com/malforge/mdk2) checks the code against the game's script whitelist while it is written, and packs the mod
into the game's Mods folder at every build. The scripts move to Source/, what ships beside them to Content/.
It is tried on a copy first. Only --yes changes the mod, and only when it builds and packs to the same files as before.
The mod as it was stays in out/setk/before-mdk.
"""
import hashlib
import re
import shutil
import tempfile
from pathlib import Path

from .check import USINGS
from .common import KIT, Context, Fail, build_errors, dotnet_build, inside, read_text, write_text

SKIP = shutil.ignore_patterns('.git', '.vs', 'bin', 'obj', 'out')
TEXT = {'.sbc', '.sbmi', '.mod', '.txt', '.xml', '.cfg'}


def script_folder(ctx):
    """The one script folder of the mod. The game names each world's storage after it: it stays the project's name."""
    scripts = ctx.scripts_and_content()[0]
    names = [name for name, _ in ctx.assemblies()]
    folders = [scripts / name for name in names if (scripts / name).is_dir()]
    if not names:
        raise Fail('no scripts in %s: MDK2 is for mods with code' % scripts)
    if len(folders) > 1:
        raise Fail('%d script folders (%s): the game compiles each on its own and names the saved settings after it, MDK2 packs only one. '
                   'Leave it a plain mod' % (len(folders), ', '.join(p.name for p in folders)))
    if len(names) > len(folders):
        raise Fail('the game compiles the .cs files directly in %s each on its own, MDK2 packs all as one. Leave it a plain mod' % scripts)
    for name in ('Source', 'Content'):
        if inside(ctx.root, name).exists():
            raise Fail('there is a %s already: the scripts and the rest would go to Source and Content' % inside(ctx.root, name))
    return folders[0]


def digests(files):
    """{path: digest}, with line endings and byte order marks left out. Code counts as there: MDK2 rewrites its layout and strings."""
    found = {}
    for name, path in files:
        data = b'' if path.suffix.lower() == '.cs' else path.read_bytes()
        if path.suffix.lower() in TEXT:
            data = data.replace(b'\r', b'').replace(b'\xef\xbb\xbf', b'')
        found[name] = hashlib.sha256(data).hexdigest()
    return found


def shipped(ctx):
    """What the plain mod ships, notes beside the code left out."""
    scripts, content = ctx.scripts_and_content()
    files = []
    for top in ctx.ships():
        for path in [top] if top.is_file() else [p for p in top.rglob('*') if p.is_file()]:
            name = re.sub('(?i)^data/', 'Data/', path.relative_to(content).as_posix())
            if scripts not in path.parents:
                files.append((name, path))
            elif path.suffix.lower() == '.cs':
                files.append(('Data/Scripts/' + path.relative_to(scripts).as_posix(), path))
    return digests(files)


def packed(folder, project):
    """What MDK2 packed, with the paths of the plain mod."""
    files = []
    for path in folder.rglob('*'):
        if path.is_file() and path.name != 'mdk.meta':
            name = path.relative_to(folder).as_posix().replace('Data/Scripts/%s/Source/' % project, 'Data/Scripts/%s/' % project, 1)
            if not name.startswith('Data/Scripts/') or path.suffix.lower() == '.cs':
                files.append((name, path))
    return digests(files)


def convert(ctx):
    folder = script_folder(ctx)
    name, inner = folder.name, ctx.ships()
    title = ctx.cfg('mod', 'name', ctx.root.name)
    pascal = ''.join(word[0].upper() + word[1:] for word in re.findall('[A-Za-z0-9]+', title)) or 'Mod'
    content = ctx.root / 'Content'
    content.mkdir()
    for path in inner:
        path.rename(content / ('Data' if path.name.lower() == 'data' else path.name))
    scripts = inside(content, 'Data', 'Scripts')
    (scripts / name).rename(ctx.root / 'Source')
    if not any(scripts.iterdir()):
        scripts.rmdir()

    tokens = {'name': title, 'pascal': pascal, 'folder': name}
    for template, place in (('__folder__.csproj', name + '.csproj'), ('mdk.ini', 'mdk.ini')):
        text = re.sub(r'\{\{(\w+)\}\}', lambda m: tokens[m.group(1)], read_text(KIT / 'templates/mod' / template))
        write_text(ctx.root / place, text)
    write_text(ctx.root / 'mdk.local.ini', '; This machine only (not committed). MDK2, the tests and setk all read it.\n'
               '[mdk]\nbinarypath=%s\noutput=%s\n' % (ctx.bin64 or 'auto', ctx.mods or 'auto'))
    ignore = ctx.root / '.gitignore'
    old = read_text(ignore) if ignore.is_file() else ''
    new = [line for line in read_text(KIT / 'templates/mod/_gitignore').split() if line not in old.split()]
    # A rule for project files hides the new one.
    write_text(ignore, old + ('' if old.endswith('\n') or not old else '\n') + '\n'.join(new + ['!%s.csproj' % name, '!mdk.ini']) + '\n')
    if ctx.config:
        text = re.sub(r'(?m)^(folder|copy|content|scripts)\s*=.*\n', '', read_text(ctx.config))
        write_text(ctx.config, re.sub(r'(?m)^(\[mod\].*\n(?:name\s*=.*\n)?)', lambda m: m.group(1) + 'project = %s.csproj\n' % name, text, count=1))
    for test in inside(ctx.root, 'tests').glob('*/*.csproj'):
        text = read_text(test)
        write_text(test, re.sub(r'Data[\\/]Scripts([\\/]%s)?' % re.escape(name), 'Source', text))
    return name


def main(argv):
    if argv not in ([], ['--yes']):
        raise Fail('usage: setk mdk [--yes]')
    ctx = Context().need_mod().need_game(mods=True)
    if ctx.cfg('mod', 'project'):
        print('it is an MDK2 project: %s' % ctx.cfg('mod', 'project'))
        return 0
    script_folder(ctx)

    with tempfile.TemporaryDirectory(prefix='setk-mdk-') as work:
        trial = Path(work) / ctx.root.name
        shutil.copytree(ctx.root, trial, ignore=SKIP, symlinks=True)
        before = shipped(Context(trial))
        name = convert(Context(trial))
        code, out = dotnet_build(trial / (name + '.csproj'), cwd=trial, env={'MdkArguments': '-output "%s"' % (Path(work) / 'Mods')})
        after = packed(Path(work) / 'Mods' / name, name) if not code else {}
        if code:
            hints = []
            if re.search('CS0103|CS0246', out):
                hints.append('The game puts this before every script, MDK2 does not: %s' % USINGS)
            if 'CS7036' in out and 'ProtoMemberAttribute' in out:
                hints.append('The game numbers bare [ProtoMember] itself, MDK2 needs explicit tags like [ProtoMember(1)]')
            raise Fail('MDK2 does not build it, nothing is changed:\n%s%s' % (
                '\n'.join(build_errors(out, trial)[:20]) or out[-2000:],
                ''.join('\n' + h for h in hints)))
    different = sorted(f for f in before.keys() | after.keys() if before.get(f) != after.get(f))
    if different:
        raise Fail('the packed mod would differ, nothing is changed:\n%s' % '\n'.join(
            '  %s %s' % ('missing' if f not in after else 'new' if f not in before else 'changed', f) for f in different[:20]))
    if not argv:
        print('it works: MDK2 packs the same %d files. Nothing is changed yet: setk mdk --yes' % len(before))
        return 0
    kept = ctx.state / 'before-mdk'
    shutil.rmtree(kept, ignore_errors=True)
    shutil.copytree(ctx.root, kept, ignore=SKIP, symlinks=True)
    print('the mod as it was: %s' % kept)
    old = ctx.cfg('mod', 'folder')
    convert(ctx)
    print('%s.csproj packs the same %d files. Never rename it: worlds keep their settings under that name' % (name, len(before)))
    if not ctx.cfg('tests', 'command'):
        print('optional: setk init --tests adds offline unit tests (FakeGame, Cost)')
    if old and old != name:
        print('it is packed to Mods/%s now: delete Mods/%s' % (name, old))
    return 0
