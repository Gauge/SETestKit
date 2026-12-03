"""setk init [dir] [--force]: write a setk.ini for an existing mod, guessing what it can from the
repository: an MDK2 project (a .csproj using Mal.Mdk2, at the root or one folder down) or a plain mod
(Data/ at the root), the Workshop id (modinfo.sbmi), a live-test probe and the test command. Review the
result: the sections it could not guess are left commented. Also writes, when there is none yet, a first scenario
that builds every block of the mod, and AGENTS.md and CLAUDE.md, which tell AI about the kit.
"""
import os
import re
import shutil
import subprocess
import time
from pathlib import Path
from xml.etree import ElementTree

from .common import KIT, Fail, mdk_project, read_text, write_text
from .lint import definition_id

SKIP = {'bin', 'obj', 'out', '.git'}


def find(root, pattern, depth):
    """Files and folders matching pattern at most depth levels down, outside build output."""
    for p in sorted(Path(root).rglob(pattern)) if Path(root).is_dir() else []:
        parts = p.relative_to(root).parts
        if len(parts) <= depth and not SKIP & set(parts):
            yield p


def find_probe(root, project):
    """(dir, mode, tag) of the first Data/Scripts under tools/ or tests/ whose scripts log "[Tag] " lines
    or use ProbeBase; folders named probe first."""
    scripts = [s for top in ('tools', 'tests') for s in find(root / top, 'Scripts', 8) if s.parent.name == 'Data' and s.is_dir()]
    for s in sorted(scripts, key=lambda s: ('probe' not in s.as_posix()[len(root.as_posix()):], str(s))):
        for f in sorted(s.rglob('*.cs')):
            text = read_text(f)
            if not re.search(r'MyLog\.Default\.\w+\("\[\w+\] |ProbeBase', text):
                continue
            tag = re.search(r'"\[(\w+)\] |Tag \{ get \{ return "(\w+)"', text)
            folder = min(p.name for p in s.iterdir() if p.is_dir())
            # inject when the probe sits in the mod's own script folder name
            own = folder == Path(project).stem if project else (root / 'Data' / 'Scripts' / folder).is_dir()
            return s.parent.parent.relative_to(root).as_posix(), 'inject' if own else 'mod', tag and (tag.group(1) or tag.group(2))
    return None


def blocks(content):
    """{cube size: [what setk do calls each block the mod defines]}"""
    found = {}
    for path in sorted((content / 'Data').rglob('*.sbc')):
        try:
            tree = ElementTree.parse(path)
        except ElementTree.ParseError:
            continue  # setk lint reports it
        for el in tree.iter():
            size, ident = el.findtext('CubeSize'), definition_id(el)
            if size and ident and el.findtext('BlockPairName'):
                found.setdefault(size.strip(), {})[ident[1] or ident[0] + '/'] = True
    return {size: list(names) for size, names in found.items()}


def first_scenario(name, content):
    lines = ['# %s loads without errors, and each of its blocks can be built and runs.' % name, 'expect world def.errors=none']
    for size, names in sorted(blocks(content).items()):
        for i in range(0, len(names), 20):
            grid = size.lower() + (str(i // 20 + 1) if i else '')
            lines += ['build %s %s' % (grid, ' '.join('"%s"' % n if ' ' in n else n for n in names[i:i + 20])), 'expect %s exists=true' % grid]
    return '\n'.join(lines + ['wait 3', ''])


def main(argv):
    force = '--force' in argv
    argv = [a for a in argv if a != '--force']
    if len(argv) > 1 or (argv and argv[0].startswith('-')):
        raise Fail('usage: setk init [dir] [--force]')
    root = Path(argv[0] if argv else '.').resolve()
    out = root / 'setk.ini'
    if not root.is_dir():
        raise Fail('no folder %s' % root)
    if out.exists() and not force:
        raise Fail('%s exists (--force replaces it)' % out)

    name, project, probe = root.name, mdk_project(root), None
    workshop = None
    for sbmi in find(root, 'modinfo.sbmi', 3):
        ids = re.findall(r'<(?:Id|WorkshopId)>([1-9]\d*)</', read_text(sbmi))
        if ids:
            workshop = (ids[0], sbmi.relative_to(root).as_posix())
            break
    probe = find_probe(root, project)
    # Tests and tests are one folder on Windows, two on Linux.
    tests_folder = next((p.name for p in sorted(root.iterdir()) if p.is_dir() and p.name.lower() == 'tests'), 'tests')
    if (root / 'tools/validate.py').is_file():
        tests = 'python tools/validate.py'
    elif (root / 'tools/validate.sh').is_file():
        tests = 'bash tools/validate.sh'
    else:
        projects = sorted(root.glob(tests_folder + '/*/*Test*.csproj'))
        tests = 'dotnet test ' + projects[0].parent.relative_to(root).as_posix() if projects else None

    lines = ['; setk.ini for %s, written by setk init %s. Paths are relative to this file.' % (name, time.strftime('%Y-%m-%d')),
             "; Every key: setk how setk.ini",
             '[mod]', 'name = %s' % name]
    if project:
        lines += ['project = %s              ; MDK2: setk live packs it to Mods/<project name>' % project]
    else:
        lines += ['folder = %s                  ; Mods/<folder>' % name,
                  'copy = Data Models Textures Audio metadata.mod modinfo.sbmi thumb.png thumb.jpg']
    lines += ['workshop = %s            ; from %s' % workshop if workshop else '; workshop = <published id>', '',
              '[log]', "mine = %s                    ; regex for the mod's own log lines (setk live log)" % name,
              "; errors = <regex for the mod's own error lines>", '',
              '[world]', 'name = %sLive' % re.sub('[^A-Za-z0-9]', '', name),
              'source = ToastyBugs             ; a save in your profile to copy the planet and player from',
              '; grids = tests/live/grids.py   ; setk how grids.py', '; set = TrashRemovalEnabled=false', '',
              '[mods]', '; extra = OtherMod=../OtherMod  ; local mods loaded beside this one',
              '; workshop = 1234567890         ; workshop dependencies (subscribed once)', '']
    if probe:
        lines += ['[probe]', 'dir = %s' % probe[0],
                  "mode = %s                  ; inject: into the mod's script folder; mod: a mod of its own" % probe[1],
                  'tag = %s' % (probe[2] or name + 'Probe'), 'timeout = 180']
    else:
        lines += ['; [probe]                       ; setk how probe', '; dir = tests/live/probe',
                  '; mode = inject', '; tag = %sProbe' % name]
    if tests_folder != 'tests':
        lines += ['', '[live]', 'scenarios = %s/live/scenarios' % tests_folder, 'commands = %s/live/commands' % tests_folder]
    lines += ['', '[tests]', 'command = %s' % tests if tests else '; command = dotnet test        ; what setk test and mutate run']
    write_text(out, '\n'.join(lines) + '\n')
    scenarios = root / tests_folder / 'live/scenarios'
    first = not any(scenarios.rglob('*.txt'))
    if first:
        content = (root / project).parent / 'Content' if project else root
        write_text(scenarios / 'loads.txt', first_scenario(name, content if content.is_dir() else root))
    notes = [root / 'AGENTS.md', root / 'CLAUDE.md']
    told = not any(f.exists() for f in notes)
    if told:
        write_text(notes[0], '# %s\n\nA Space Engineers mod. Test it in the real game with SETestKit: run `setk guide` (or `%s guide`).\n'
                   % (name, Path(os.path.relpath(KIT / 'setk', root)).as_posix()))
        write_text(notes[1], '@AGENTS.md\n')

    print('wrote %s' % out)
    print('  ' + ('MDK2 project %s' % project if project else 'plain mod (no MDK2 project found)'))
    print('  ' + ('workshop %s' % workshop[0] if workshop else 'no workshop id (modinfo.sbmi not found)'))
    print('  ' + ('probe %s (%s, tag %s)' % probe if probe else 'no probe found'))
    print('  ' + ('AGENTS.md and CLAUDE.md point to setk guide' if told else
                  'add to %s: test in the game with SETestKit, run setk guide' % next(f.name for f in notes if f.exists())))
    if shutil.which('git') and subprocess.run(['git', '-C', str(root), 'check-ignore', '-q', 'setk.ini'], stderr=subprocess.DEVNULL).returncode == 0:
        print('  git ignores setk.ini: add !setk.ini to .gitignore')
    print('next: setk lint; setk check%s' % ('; setk live test (tests/live/scenarios/loads.txt)' if first else ''))
    return 0
