"""setk do "<command>; <command> ..."    run commands in the running game (setk live up starts it)
setk do -f <file>                      the same, one command per line, # for comments
setk do help <word>                    explains the commands that match

TARGETS  player   rover (a grid, by name or part of it)   rover/Battery (its blocks, by name, subtype or type)
         rover/Battery[1] (the second)   "rover/=Main Cell" (exact name)   rover/@1,0,2 (by cell)   */Battery (every grid)   "quote names with spaces"
         world (settings)   def:BatteryBlock/LargeBlockBatteryBlock (a definition)
PLACES   here  ground  space  x,y,z  rover  rover+right,up,back (metres, also here+0,40,0)
VALUES   built-in (enabled working charge items integrity ...), terminal properties, item:Ingot/Iron, storage:<guid>,
         def:<field> of a block's definition, and any field in the saved game. props <target> lists them.

reload      loads the world as last saved      upgrade     saves, then loads it with your code in place of the published version
client ...  runs a command on a joined player (setk sim); client2 ... on a second one; client leave disconnects it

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

from . import screen
from .common import KIT, Context, Fail, alone, read_text, remove, write_text
from .live import Live

BLUEPRINT = re.compile(r'^\s*spawn\s+("[^"]*"|\S+)\s+("[^"]*"|\S+)(.*)$', re.I)
CLIENT = re.compile(r'^\s*client(\d*)\s+(.+)$', re.I)


def split(text):
    """Commands separated by ; outside quotes."""
    return [part.strip() for part in re.findall(r'(?:"[^"]*"|[^;"]|"[^"]*$)+', text) if part.strip()]


def clean(number, line):
    """A command without its # comment."""
    if line.count('"') % 2:
        raise Fail('line %d: a " is not closed: %s' % (number, line.strip()))
    return re.match(r'(?:"[^"]*"|(?<!\s)#|[^"#]|#(?!\s|$))*', line).group(0).rstrip()


def parse_target(line):
    """(client index or None for server, command text without client prefix)."""
    m = CLIENT.match(line)
    if not m:
        return None, line
    return int(m.group(1) or '1'), m.group(2).strip()


class Control:
    def __init__(self, live):
        self.live, self.storage = live, live.bridge_storage()
        self.frozen = False

    def blueprint(self, line, storage):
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
        shutil.copyfile(found, storage / ('bp-%s.sbc' % short))
        return 'spawn %s %s%s' % (name, short, rest)

    @staticmethod
    def patience(lines):
        """Real seconds to allow: the game time asked for, three times over for a slow game, and a margin."""
        asked = 0.0
        for line in lines:
            m = re.search(r'within=([\d.]+)', line) or re.match(r'\s*wait\s+([\d.]+)', line, re.I)
            asked += float(m.group(1)) if m else 60 if re.match(r'\s*until\b', line, re.I) else 0
        return 30 + 3 * asked

    def send(self, lines, first=1, target=None):
        """Runs lines in the game (or a joined client when target is set): [(kind, line number, text)]."""
        client = None
        if target is None:
            storage = self.storage
        else:
            if not hasattr(self.live, 'ensure_client'):
                raise Fail('multiplayer clients need setk sim')
            client = self.live.ensure_client(target)
            storage = client.storage
        name = uuid.uuid4().hex[:8]
        answer = storage / ('res-%s.txt' % name)
        write_text(storage / 'cmd.tmp', '@%s\n%s%s\n' % (name, '\n' * (first - 1), '\n'.join(self.blueprint(l, storage) for l in lines)))
        (storage / 'cmd.tmp').replace(storage / self.live.inbox)
        limit, begun, checked = self.patience(lines), time.time(), time.time()
        while True:
            text = read_text(answer) if answer.is_file() else ''
            if text.endswith('end\n'):
                for old in storage.glob('res-*.txt'):      # not this one: the engine stops its clock when it sees it
                    if old != answer:
                        remove(old)
                return [(kind, int(n), value) for kind, n, value in (line.split('|', 2) for line in text.splitlines()[:-1])]
            if time.time() - checked > 2:
                checked = time.time()
                if client is not None:
                    self.live.need_client_alive(client, 'while this ran')
                else:
                    self.live.need_alive('while this ran')
                why = self.live.frozen(checked - begun > limit)
                if why:
                    self.frozen = True
                    return [('err', first, 'no answer after %ds: %s' % (checked - begun, why))]
            time.sleep(.05)

    def run(self, lines):
        """Runs a script, across reloads and joined clients. A failed command stops what follows it."""
        results = []
        cleaned = [clean(i + 1, line) for i, line in enumerate(lines)]
        chunk, chunk_start, chunk_target = [], 1, None

        def flush():
            nonlocal chunk
            if not chunk:
                return True
            if any(c.strip() and not c.strip().startswith('#') for c in chunk):
                results.extend(self.send(chunk, chunk_start, target=chunk_target))
                chunk = []
                return results[-1][0] != 'err'
            chunk = []
            return True

        for i, raw in enumerate(cleaned):
            if not raw.strip():
                if chunk:
                    chunk.append('')
                continue
            target, line = parse_target(raw)
            words = line.split() or ['']
            step = words[0].lower()
            reload = target is None and step in ('reload', 'upgrade')
            leave = target is not None and step == 'leave'
            outside = reload or leave or step in screen.STEPS
            if outside or (chunk and target != chunk_target):
                if step == 'upgrade':
                    if chunk and chunk_target is not None:
                        if not flush():
                            break
                    if not chunk:
                        chunk_start, chunk_target = i + 1, None
                    chunk.append('save')
                if not flush():
                    break
            if reload:
                self.live.upgrade() if step == 'upgrade' else self.live.reload_session()
                results.append(('ok', i + 1, ''))
            elif leave:
                if not hasattr(self.live, 'leave_client'):
                    raise Fail('multiplayer clients need setk sim')
                self.live.leave_client(target)
                results.append(('ok', i + 1, ''))
            elif outside:
                try:
                    if target is not None:
                        if not hasattr(self.live, 'ensure_client'):
                            raise Fail('multiplayer clients need setk sim')
                        client = self.live.ensure_client(target)
                        if step == 'key':
                            client.use('key %s %s' % (words[1], words[2] if len(words) > 2 else 200))
                        elif step == 'click':
                            client.use('click %s %s %s' % (words[1], words[2], words[3] if len(words) > 3 else 1))
                        elif step == 'type':
                            client.use('type ' + ' '.join(words[1:]))
                        else:
                            raise Fail('%s is not supported on a client' % step)
                        kind, text = 'ok', ''
                    else:
                        kind, text = screen.STEPS[step](self.live, *words[1:]) or ('ok', '')
                except (TypeError, IndexError):
                    kind, text = 'err', 'wrong number of words for %s: see setk do help' % step
                except (Fail, ValueError) as e:
                    kind, text = 'err', str(e)
                results.append((kind, i + 1, text))
                if kind == 'err':
                    break
            else:
                if not chunk:
                    chunk_start, chunk_target = i + 1, target
                chunk.append(line)
        flush()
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


def main(argv):
    if not argv or argv[0] in ('help', '-h', '--help'):
        if len(argv) > 1:
            found = [c for c in commands() if argv[1].lower() in ' '.join(c[1:]).lower()]
            found = [c for c in found if c[0] and c[0].lower() == argv[1].lower()] or found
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
    live = running()
    with alone(live.busy, 'setk do in %s' % live.ctx.root):
        if hasattr(live, 'ensure_mode') and re.search(r'#\s*dedicated server\b', '\n'.join(lines), re.I):
            live.ensure_mode('dedicated')
        elif not live.game.running():
            live.up()
        return run(live, lines)


def running():
    """The real game when it is up, else the engine."""
    from .sim import Sim
    try:
        live = Live()
    except Fail:    # no game folder to run it in
        return Sim()
    return live if live.game.running() else Sim()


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
