"""setk init [dir] [--force]: write a setk.ini for an existing mod, guessing what it can from the
repository: an MDK2 project (a .csproj using Mal.Mdk2, at the root or one folder down) or a plain mod
(a Data folder, at the root or up to two folders down), the Workshop id (modinfo.sbmi) and the test command. Review the
result: the sections it could not guess are left commented. Also writes, when there is none yet, a first scenario
that builds every block of the mod, and AGENTS.md and CLAUDE.md, which tell AI about the kit.

setk init --tests    adds a unit test project (setk how unit tests) to a mod that has a setk.ini
"""
import re
import shutil
import subprocess
import time
from pathlib import Path
from xml.etree import ElementTree
from xml.sax.saxutils import escape

from .common import KIT, NOT_SHIPPED, Context, Fail, hidden_run, inside, mdk_projects, read_text, rel_or_abs, write_text
from .lint import definition_id

SKIP = {'bin', 'obj', 'out', '.git'}


def find(root, pattern, depth):
    """Files and folders matching pattern at most depth levels down, outside build output."""
    for p in sorted(Path(root).rglob(pattern)) if Path(root).is_dir() else []:
        parts = p.relative_to(root).parts
        if len(parts) <= depth and not SKIP & set(parts):
            yield p


def plain_mods(root):
    """The folders that hold a mod: its Data has definitions or scripts."""
    found = [data.parent for data in find(root, '[Dd][Aa][Tt][Aa]', 3)
             if not (NOT_SHIPPED - {'src', 'source'}) & {p.lower() for p in data.relative_to(root).parts} and any(f.suffix.lower() in ('.sbc', '.cs') for f in data.rglob('*'))]
    return [root] if root in found else [f for f in found if not any(other in f.parents for other in found)]


def blocks(content):
    """{cube size: [what setk do calls each block the mod defines]}"""
    found = {}
    for path in sorted(inside(content, 'Data').rglob('*.sbc')):
        try:
            tree = ElementTree.parse(path)
        except ElementTree.ParseError:
            continue  # setk lint reports it
        for el in tree.iter():
            if (el.get('Enabled') or '').strip().lower() == 'false':
                continue
            if (el.findtext('Enabled') or '').strip().lower() == 'false' or (el.findtext('Public') or '').strip().lower() == 'false':
                continue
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


FIRST_TEST = """using System.Linq;
using SETestKit.Testing;
using VRage.Game.Components;

// FakeGame swaps the game's static services: tests in this assembly must not run in parallel.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace %s.Tests
{
    public class FirstTests
    {
        [Fact]
        public void The_mods_code_is_compiled_in()     // replace it with tests of the mod's calculations
        {
            Assert.Contains(typeof(FirstTests).Assembly.GetTypes(), t => typeof(MySessionComponentBase).IsAssignableFrom(t) || typeof(MyGameLogicComponent).IsAssignableFrom(t));
        }
    }
}
"""


def _write_local_props(folder):
    write_text(folder / 'setk.local.props',
               '<Project>\n  <!-- This machine only (not committed). -->\n  <PropertyGroup>\n    <SetkRoot>%s</SetkRoot>\n  </PropertyGroup>\n</Project>\n'
               % escape(KIT.as_posix()))


def _ignore_local_props(root):
    ignore = root / '.gitignore'
    if ignore.is_file():
        lines = read_text(ignore).splitlines()
        if not any(line.strip() in ('setk.local.props', 'tests/setk.local.props') for line in lines):
            text = read_text(ignore)
            write_text(ignore, text + ('' if text.endswith('\n') or not text else '\n') + 'setk.local.props\n')


def add_tests():
    ctx = Context().need_mod()
    name = re.sub('[^A-Za-z0-9]', '', ctx.cfg('mod', 'name', ctx.root.name)) or 'Mod'
    if name[0].isdigit():
        name = 'Mod' + name
    folder = next((p for p in ctx.root.iterdir() if p.is_dir() and p.name.lower() == 'tests'), ctx.root / 'tests')
    there = list(folder.glob('*/*.csproj'))
    if there:
        # Collaborator cloned a repo with unit tests and needs their local kit path written.
        props_files = [folder / 'Directory.Build.props'] + [p.parent / 'Directory.Build.props' for p in there]
        for pf in props_files:
            if pf.is_file() and 'setk.local.props' in read_text(pf) and not (pf.parent / 'setk.local.props').is_file():
                _write_local_props(pf.parent)
                _ignore_local_props(ctx.root)
                print('wrote %s\nnext: setk test' % (pf.parent / 'setk.local.props'))
                return 0
        raise Fail('it has unit tests: %s' % there[0])
    template = KIT / 'templates/mod/tests'
    tests = folder / (name + '.Tests')
    props = folder / 'Directory.Build.props'
    if not props.is_file():
        write_text(props, read_text(template / 'Directory.Build.props'))
        _write_local_props(folder)
    elif 'SETestKit.props' not in read_text(props):
        write_text(tests / 'Directory.Build.props',
                   '<Project>\n'
                   '  <Import Project="$([MSBuild]::GetPathOfFileAbove(\'Directory.Build.props\', \'$(MSBuildThisFileDirectory)../\'))" />\n'
                   + read_text(template / 'Directory.Build.props').split('<Project>\n', 1)[1])
        _write_local_props(tests)
    _ignore_local_props(ctx.root)
    scripts_rel = rel_or_abs(ctx.scripts_and_content()[0], ctx.root)
    scripts = '$(SetkModRoot)%s**/*.cs' % ('' if scripts_rel == '.' else scripts_rel + '/')
    project = read_text(next(template.glob('*/*.csproj'))).replace(
        '$(SetkModRoot)Source/**/*.cs"',
        escape(scripts, {'"': '&quot;'}) + '" Exclude="$(SetkModRoot)**/bin/**;$(SetkModRoot)**/obj/**;$(SetkModRoot)%s/**"' % escape(folder.name, {'"': '&quot;'}))
    write_text(tests / (name + '.Tests.csproj'), project)
    write_text(tests / 'FirstTests.cs', FIRST_TEST % name)
    command = 'command = dotnet test %s/%s.Tests' % (folder.name, name)
    existing = ctx.cfg('tests', 'command')
    if existing:
        print('created %s\nsetk.ini already has [tests] command = %s; add dotnet test %s/%s.Tests to it' % (tests / 'FirstTests.cs', existing, folder.name, name))
        return 0
    ini = re.sub(r'(?m)^;? *command = dotnet test.*$', command, read_text(ctx.config), count=1)
    if command not in ini:
        ini += '\n[tests]\n%s\n' % command
    write_text(ctx.config, ini)
    print('created %s\nnext: setk test' % (tests / 'FirstTests.cs'))
    return 0


def main(argv):
    if argv == ['--tests']:
        return add_tests()
    force = '--force' in argv
    argv = [a for a in argv if a != '--force']
    if len(argv) > 1 or (argv and argv[0].startswith('-')):
        raise Fail('usage: setk init [dir] [--force], setk init --tests')
    root = Path(argv[0] if argv else '.').resolve()
    out = root / 'setk.ini'
    if not root.is_dir():
        raise Fail('no folder %s' % root)
    if out.exists() and not force:
        raise Fail('%s exists (--force replaces it)' % out)

    projects = mdk_projects(root)
    if len(projects) > 1:
        dirs = [Path(p).parent.as_posix() for p in projects]
        raise Fail('%d mods here, each needs its own setk.ini: %s' % (len(projects), ', '.join('setk init "%s"' % d for d in dirs)))
    project = projects[0] if projects else ''
    mods = [root] if project else plain_mods(root)
    if len(mods) > 1:
        raise Fail('%d mods here, each needs its own setk.ini: %s' % (len(mods), ', '.join('setk init "%s"' % m.relative_to(root).as_posix() for m in mods)))
    if not mods and not force:
        raise Fail('an in-game script, not a mod: a programmable block runs it (setk how programmable block)' if list(root.glob('[Ss]cript.cs')) else
                   'no mod here: no Data folder with definitions or scripts. A new one: setk new (--force writes setk.ini anyway)')
    content = mods[0] if mods else root
    name = Path(project).stem if project else content.name     # not the checkout's folder, which a worktree names after its branch
    workshop = None
    for sbmi in find(root, 'modinfo.sbmi', 3):
        ids = re.findall(r'<(?:Id|WorkshopId)>([1-9]\d*)</', read_text(sbmi))
        if ids:
            workshop = (ids[0], sbmi.relative_to(root).as_posix())
            break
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
        lines += ['project = %s              ; MDK2: setk packs it to Mods/<project name>' % project]
    else:
        lines += ['folder = %s                  ; Mods/<folder>' % content.name]
        if content != root:
            lines += ['content = %s' % content.relative_to(root).as_posix()]
    lines += ['workshop = %s            ; from %s' % workshop if workshop else '; workshop = <published id>', '',
              '[log]', "mine = %s                    ; regex for the mod's own log lines (setk sim log, setk live log)" % re.sub(r'([][\\.^$*+?{}|()])', r'\\\1', name),
              "; errors = <regex for the mod's own error lines>", '',
              '[world]', 'name = %sLive' % re.sub('[^A-Za-z0-9]', '', name),
              "; source = <one of your saves>   ; copies its planet and player (default: the game's Empty World, on Earth)",
              '; set = InventorySizeMultiplier=3', '',
              '[mods]', '; extra = OtherMod=../OtherMod  ; local mods loaded beside this one',
              '; workshop = 1234567890         ; workshop dependencies (subscribed once)', '']
    if tests_folder != 'tests':
        lines += ['[live]', 'scenarios = %s/live/scenarios' % tests_folder, 'commands = %s/live/commands' % tests_folder, '']
    lines += ['[tests]', 'command = %s' % tests if tests else '; command = dotnet test        ; what setk test and mutate run']
    write_text(out, '\n'.join(lines) + '\n')
    scenarios = root / tests_folder / 'live/scenarios'
    first = not any(scenarios.rglob('*.txt'))
    if first:
        content = inside((root / project).parent, 'Content') if project else content
        write_text(scenarios / 'loads.txt', first_scenario(name, content if content.is_dir() else root))
    notes = [root / 'AGENTS.md', root / 'CLAUDE.md']
    told = not any(f.exists() for f in notes)
    if told:
        write_text(notes[0], '# %s\n\nA Space Engineers mod. Test it with [SETestKit](https://github.com/Gauge/SETestKit): run `setk guide`.\n' % name)
        write_text(notes[1], '@AGENTS.md\n')

    print('wrote %s' % out)
    print('  ' + ('MDK2 project %s' % project if project else 'plain mod, in %s' % content.relative_to(root).as_posix() if content != root else 'plain mod'))
    if not project and inside(content, 'Data', 'Scripts').is_dir():
        print('  recommended, not needed: setk mdk makes it an MDK2 project')
    print('  ' + ('workshop %s' % workshop[0] if workshop else 'no workshop id (modinfo.sbmi not found)'))
    print('  ' + ('AGENTS.md and CLAUDE.md point to setk guide' if told else
                  'add to %s: test with SETestKit, run setk guide' % next(f.name for f in notes if f.exists())))
    if shutil.which('git') and hidden_run(['git', '-C', str(root), 'check-ignore', '-q', 'setk.ini'], stderr=subprocess.DEVNULL).returncode == 0:
        print('  git ignores setk.ini: add !setk.ini to .gitignore')
    print('next: setk test')
    return 0
