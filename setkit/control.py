"""setk do "<command>; <command> ..."    run commands in the mod's world: in the engine, or in the game when setk live has it up
                                       (setk sim do, setk live do: one or the other)
setk do -f <file>                      the same, one command per line, # for comments
setk do help <word>                    explains the commands that match

TARGETS  player   rover (a grid, by name or part of it)   rover/Battery (its blocks, by name, subtype or type)
         rover/Battery[1] (the second)   "rover/=Main Cell" (exact name)   rover/@1,0,2 (by cell)   */Battery (every grid)   "quote names with spaces"
         world (settings)   def:BatteryBlock/LargeBlockBatteryBlock (a definition)
PLACES   here  ground  space  x,y,z  rover  rover+right,up,back (metres, also here+0,40,0)
VALUES   built-in (enabled working charge items integrity ...), terminal properties, item:Ingot/Iron, storage:<guid>,
         def:<field> of a block's definition, and any field in the saved game. props <target> lists them.

reload      loads the world as last saved      upgrade     saves, then loads it with your code in place of the published version

FILES    of the mod in the world's storage (ReadFileInWorldStorage)
  put <name> <file of the repository, or the text itself>      for the next reload      wrote <name> [text]   it exists, and contains that
ERRORS   throws <text>     passes when the mod logged an error with that text since the last command. Any other error fails a test.

SCREEN   for what scripts cannot reach. Places are pixels or percent (50%); a part is left,top,width,height
  key <chord> [ms]            like ctrl+shift+t     click <x> <y> [button]     type <text>
  shot [name] [part]          a screenshot to look at
  looks <name> [part] [within=3] [off=1]    it still looks as it did the first time (off: percent that may differ)

Prints only what was asked for and what went wrong. Exit 1 on any failure or new error in the game log.

"""
import re
import shutil
import time
import uuid
from pathlib import Path

from . import steps
from .common import KIT, Context, Fail, alone, read_text, remove, write_text
from .live import Live

BLUEPRINT = re.compile(r'^\s*spawn\s+("[^"]*"|\S+)\s+("[^"]*"|\S+)(.*)$', re.I)


def split(text):
    """Commands separated by ; outside quotes."""
    return [part.strip() for part in re.findall(r'(?:"[^"]*"|[^;"]|"[^"]*$)+', text) if part.strip()]


def clean(number, line):
    """A command without its # comment."""
    if line.count('"') % 2:
        raise Fail('line %d: a " is not closed: %s' % (number, line.strip()))
    return re.match(r'(?:"[^"]*"|(?<!\s)#|[^"#]|#(?!\s|$))*', line).group(0).rstrip()


class Control:
    def __init__(self, live):
        self.live, self.storage = live, live.bridge_storage()
        self.frozen = False

    def blueprint(self, line):
        """Hands the bridge the blueprint a spawn names: a file, or one of the player's. Else it is a prefab."""
        m = BLUEPRINT.match(line)
        if not m:
            return line
        name, source, rest = m.group(1), m.group(2).strip('"'), m.group(3)
        files = [self.live.ctx.path(source)] if source.lower().endswith('.sbc') else [
            p / 'bp.sbc' for p in sorted((self.live.game.roaming / 'Blueprints').glob('*/*')) if p.name.lower() == source.lower()]
        found = next((f for f in files if f.is_file()), None)
        if found is None:
            if source.lower().endswith('.sbc'):
                raise Fail('no blueprint file %s' % files[0])
            return line
        short = re.sub(r'[^\w-]', '_', Path(source).stem)
        shutil.copyfile(found, self.storage / ('bp-%s.sbc' % short))
        return 'spawn %s %s%s' % (name, short, rest)

    @staticmethod
    def patience(lines):
        """Real seconds to allow: the game time asked for, three times over for a slow game, and a margin."""
        asked = 0.0
        for line in lines:
            m = re.search(r'within=([\d.]+)', line) or re.match(r'\s*wait\s+([\d.]+)', line, re.I)
            asked += float(m.group(1)) if m else 60 if re.match(r'\s*until\b', line, re.I) else 0
        return 30 + 3 * asked

    def send(self, lines, first=1):
        """Runs lines in the game: [(kind, line number, text)]. first is the number of the first one."""
        name = uuid.uuid4().hex[:8]
        answer = self.storage / ('res-%s.txt' % name)
        write_text(self.storage / 'cmd.tmp', '@%s\n%s%s\n' % (name, '\n' * (first - 1), '\n'.join(map(self.blueprint, lines))))
        (self.storage / 'cmd.tmp').replace(self.storage / self.live.inbox)
        limit, begun, checked = self.patience(lines), time.time(), time.time()
        while True:
            text = read_text(answer) if answer.is_file() else ''
            if text.endswith('end\n'):
                for old in self.storage.glob('res-*.txt'):      # not this one: the engine stops its clock when it sees it
                    if old != answer:
                        remove(old)
                return [(kind, int(n), value) for kind, n, value in (line.split('|', 2) for line in text.splitlines()[:-1])]
            if time.time() - checked > 2:
                checked = time.time()
                self.live.need_alive('while this ran')
                why = self.live.frozen(checked - begun > limit)
                if why:
                    self.frozen = True
                    return [('err', first, 'no answer after %ds: %s' % (checked - begun, why))]
            time.sleep(.05)

    def run(self, lines):
        """Runs a script, across reloads. A failed command stops what follows it."""
        results, start = [], 0
        lines = [clean(i + 1, line) for i, line in enumerate(lines)]
        if any(line.split()[:1] and line.split()[0].lower() in ('save', 'reload', 'upgrade') for line in lines):
            self.live.changed.touch()
        for i, line in enumerate(lines):
            last = i == len(lines) - 1
            words = line.split() or ['']
            step = words[0].lower()
            reload = step in ('reload', 'upgrade')
            refused = step == 'fails' and len(words) > 1 and words[1].lower() in steps.STEPS
            outside = reload or refused or step in steps.STEPS
            if not outside and not last:
                continue
            chunk = lines[start:i if outside else i + 1]
            if step == 'upgrade':
                chunk = chunk + ['save']
            if any(c.strip() and not c.strip().startswith('#') for c in chunk):
                results += self.send(chunk, start + 1)
                if results and results[-1][0] == 'err':
                    break
            if reload:
                self.live.upgrade() if step == 'upgrade' else self.live.reload_session()
                results.append(('ok', i + 1, ''))
            elif outside:
                if refused:
                    words = words[1:]
                    step = words[0].lower()
                try:
                    kind, text = steps.STEPS[step](self.live, *words[1:]) or ('ok', '')
                    if refused:
                        kind, text = ('pass', '') if kind == 'fail' else ('fail', 'was not refused: ' + line)
                except TypeError:
                    kind, text = 'err', 'wrong number of words for %s: see setk do help' % step
                except (Fail, ValueError) as e:
                    kind, text = 'err', str(e)
                results.append((kind, i + 1, text))
                if kind == 'err':
                    break
            start = i + 1
        return results


def report(results, numbered):
    """Only answers and problems; passes and successes are counted."""
    out, passed = [], sum(kind == 'pass' for kind, _, _ in results)
    failed = [r for r in results if r[0] in ('fail', 'err')]
    for kind, number, text in results:
        if kind in ('say', 'note'):
            out.append(text)
        elif kind in ('fail', 'err'):
            out.append('%s%s %s' % ('FAIL' if kind == 'fail' else 'ERROR', ' line %d:' % number if numbered else '', text))
    if passed:
        out.append('%d passed%s' % (passed, ', %d failed' % len(failed) if failed else ''))
    return out or ['ok']


def commands():
    """(verb, usage, explanation) of every command, from where the bridge registers them."""
    call = re.compile(r'\bOn\("(\w+)",\s*"((?:[^"\\]|\\.)*)",\s*"((?:[^"\\]|\\.)*)"')
    value = re.compile(r'\bAdds(?:<\w+>)?\("([^"]+)",\s*"((?:[^"\\]|\\.)*)"')
    ctx = Context()
    own = ctx.path(ctx.cfg('live', 'commands', 'tests/live/commands')) if ctx.root else KIT / 'bridge' / 'Data'
    for file in sorted({*(KIT / 'bridge' / 'Data').rglob('*.cs'), *own.rglob('*.cs')}):
        for verb, usage, text in call.findall(read_text(file)):
            yield verb, usage, text.replace('\\"', '"')
        for name, text in value.findall(read_text(file)):
            yield None, 'value ' + name, text.replace('\\"', '"')


def built_in():
    """The values that need no registration: [(of what, their names)]."""
    text = read_text(KIT / 'bridge/Data/Scripts/SETestKitBridge/Values.cs')
    for const, what in (('BlockValues', 'blocks'), ('EntityValues', 'grids and characters')):
        yield what, ''.join(re.findall(r'"([^"]*)"', re.search(r'const string %s = (.*?);' % const, text, re.S).group(1)))


def main(argv, live=None):
    if not argv or argv[0] in ('help', '-h', '--help'):
        if len(argv) > 1:
            word = re.compile(r'\b' + re.escape(argv[1]), re.I)
            found = [c for c in commands() if argv[1].lower() in ' '.join(c[1:]).lower()]
            found += [(None, 'values of ' + what, names) for what, names in built_in() if word.search(names)]
            found = ([c for c in found if c[0] and c[0].lower() == argv[1].lower()]
                     or [c for c in found if re.search(r'\b%s\b' % re.escape(argv[1]), ' '.join(c[1:]), re.I)] or found)
            print('\n'.join('%s\n    %s' % (usage, text) for _, usage, text in found) or 'nothing matches')
        else:
            print(__doc__ + '\n'.join('  ' + usage for verb, usage, _ in commands() if verb))
        return 0
    if argv[0] == '-f':
        if len(argv) != 2 or not Path(argv[1]).is_file():
            raise Fail('usage: setk do -f <file>')
        lines = read_text(argv[1]).splitlines()
    else:
        lines = split(' '.join(argv))
    if not any(line.strip() and not line.strip().startswith('#') for line in lines):
        raise Fail('nothing to run')
    live = live or running()
    with alone(live.busy, 'setk do in %s' % live.ctx.root):
        if not live.game.running():
            live.up()
        return run(live, lines)


def running():
    """The real game when it is up with this mod's world, else the engine."""
    from .sim import Sim
    try:
        live = Live()
    except Fail:    # no game folder to run it in
        return Sim()
    ours = live.loaded.is_file() and read_text(live.loaded) == str(live.world)
    return live if ours and live.game.running() else Sim()


def run(live, lines):
    live.need_bridge()
    results = Control(live).run(lines)
    print('\n'.join(report(results, len(lines) > 1)))
    if live.outdated():
        print('the mod changed since it was loaded: setk %s reload' % live.command)
    broke = live.new_faults()
    if broke:
        print('\n'.join(['--- errors in the game log since the last command'] + broke))
    return 1 if broke or any(kind in ('fail', 'err') for kind, _, _ in results) else 0
