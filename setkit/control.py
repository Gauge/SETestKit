"""setk do "<command>; <command> ..."    run commands in the mod's world: in the engine, or in the game when setk live has it up
                                       (setk sim do, setk live do: one or the other)
setk do -f <file>                      the same, one command per line, # for comments
setk do help <word>                    explains the commands that match

TARGETS  player   client (one who joined)   rover (a grid, by name or part of it)   rover/Battery (its blocks, by name, subtype or type)
         rover/Battery[1] (the second)   "rover/=Main Cell" (exact name)   rover/@1,0,2 (by cell)   */Battery (every grid)   "quote names with spaces"
         world (settings)   def:BatteryBlock/LargeBlockBatteryBlock (a definition)
PLACES   here  ground  space  x,y,z  rover  rover+right,up,back (metres, also here+0,40,0)
VALUES   built-in (enabled working charge items integrity ...), terminal properties, item:Ingot/Iron, storage:<guid>,
         def:<field> of a block's definition, and any field in the saved game. props <target> lists them.

reload      loads the world as last saved      upgrade     saves, then loads it with your code in place of the published version
client <command>   on the machine of a player who joins with the first one; client2 a second player; client leave (engine only)

FILES    of the mod in the world's storage (ReadFileInWorldStorage)
  put <name> <file of the repository, or the text itself>      for the next reload      wrote <name> [text]   it exists, and contains that
ERRORS   throws <text>     passes when the mod logged an error with that text since the last command. Any other error fails a test.

SCREEN   for what scripts cannot reach. Places are pixels or percent (50%); a part is left,top,width,height
  key <chord> [ms]            like ctrl+shift+t     click <x> <y> [button]     type <text>
  hold <chord> [<x> <y>]      keys and mouse1-3 (left, middle, right) stay down     release [chord]  lets go (of all)
                              until release or the end of the commands; a button goes down at x y, or mid-window
  shot [name] [part]          a screenshot to look at
  looks <name> [part] [within=3] [off=1]    it still looks as it did the first time (off: percent that may differ)

Prints only what was asked for and what went wrong. Exit 1 on any failure or new error in the game log.

"""
import math
import os
import re
import shutil
import time
import uuid
from pathlib import Path

from . import screen, steps
from .common import KIT, Context, Fail, alone, read_text, remove, replace_file, write_text
from .game import check_lease, finish_lease, lease_alive, recover, write_lease
from .live import Live

BLUEPRINT = re.compile(r'^\s*(spawn|project)\s+("[^"]*"|\S+)\s+("[^"]*"|\S+)(.*)$', re.I)
CLIENT = re.compile(r'^\s*client(\d*)\s+(\S.*)$', re.I)
MOVE_CLIENT = re.compile(r'^\s*move\s+client(\d*)\s+\S', re.I)
OUTSIDE = {'reload', 'upgrade', 'leave', *steps.STEPS}    # not the bridge's


def split(text):
    """Commands separated by ; outside quotes."""
    return [part.strip() for part in re.findall(r'(?:"[^"]*"|[^;"]|"[^"]*$)+', text) if part.strip()]


def clean(number, line):
    """A command without its # comment."""
    if line.count('"') % 2:
        raise Fail('line %d: a " is not closed: %s' % (number, line.strip()))
    return re.match(r'(?:"[^"]*"|(?<!\s)#|[^"#]|#(?!\s|$))*', line).group(0).rstrip()


def mode(text):
    """How the world has to run for a script: offline, hosted (players can join) or dedicated."""
    if re.search(r'#\s*dedicated server\b', text, re.I):
        return 'dedicated'
    return 'hosted' if re.search(r'(?:^|;)\s*client\d*\s+[^\s#]', text, re.I | re.M) else 'offline'


def parts(lines):
    """(line number, joined player or 0, commands for the bridge there, or one that is not the bridge's)."""
    chunk, first, whose = [], 0, 0
    for number, line in enumerate(lines, 1):
        called = CLIENT.match(line)
        if re.match(r'\s*client\d*\s*$', line, re.I):
            raise Fail('line %d: client <command>: what to do on a joined player\'s machine' % number)
        player, line = (int(called.group(1) or 1), called.group(2)) if called else (0, line)
        words = line.lower().split()
        outside = words and (words[0] in OUTSIDE or words[0] == 'fails' and words[1:2] and words[1] in steps.STEPS)
        if chunk and words and (outside or player != whose):
            yield first, whose, chunk
            chunk = []
        if outside:
            yield number, player, line
        elif words or chunk:
            if not chunk:
                first, whose = number, player
            chunk.append(line)
            if not player and MOVE_CLIENT.match(line):
                yield first, whose, chunk
                chunk = []
    if chunk:
        yield first, whose, chunk


def _parse_pos(results):
    """Extract (text, (x, y, z)) from a 'get <target> pos' bridge result, or ('', None)."""
    for kind, _, text in results:
        if kind == 'say':
            m = re.search(r'pos=([-\d.]+,[-\d.]+,[-\d.]+)', text)
            if m:
                coords = tuple(float(v) for v in m.group(1).split(','))
                return m.group(1), coords
    return '', None


class Control:
    def __init__(self, live):
        self.live, self.storage = live, live.bridge_storage()
        self.frozen = False
        self.last_line = 0

    def blueprint(self, line, storage):
        """Hands the bridge the blueprint a spawn or project names: a file, or one of the player's. Else it is a prefab."""
        m = BLUEPRINT.match(line)
        if not m:
            return line
        verb, name, source, rest = m.group(1), m.group(2), m.group(3).strip('"'), m.group(4)
        if verb.lower() == 'project' and source.lower() == 'build':
            return line
        files = [self.live.ctx.path(source)] if source.lower().endswith('.sbc') else [
            p / 'bp.sbc' for p in sorted((self.live.game.roaming / 'Blueprints').glob('*/*')) if p.name.lower() == source.lower()]
        found = next((f for f in files if f.is_file()), None)
        if found is None:
            if source.lower().endswith('.sbc'):
                raise Fail('no blueprint file %s' % files[0])
            return line
        short = re.sub(r'[^\w-]', '_', Path(source).stem)
        shutil.copyfile(found, storage / ('bp-%s.sbc' % short))
        return '%s %s %s%s' % (verb, name, short, rest)

    @staticmethod
    def patience(lines):
        """Real seconds to allow: the game time asked for, three times over for a slow game, and a margin.
        When LIVE_VIDEO_RECORD=1 is active, each frame writes a PNG synchronously so allow much more time."""
        asked = 0.0
        for line in lines:
            m = re.search(r'within=([\d.]+)', line) or re.match(r'\s*wait\s+([\d.]+)', line, re.I)
            asked += float(m.group(1)) if m else 60 if re.match(r'\s*until\b', line, re.I) else 0
        if os.environ.get('LIVE_VIDEO_RECORD') == '1':
            return max(60.0, 30.0 + 25.0 * asked)
        return 30 + 3 * asked

    def send(self, lines, first=1, player=0):
        """Runs lines in the game, or on a joined player's machine: [(kind, line number, text)]."""
        there = self.live.player(player) if player else self.live
        storage = there.bridge_storage()
        name = uuid.uuid4().hex[:8]
        answer = storage / ('res-%s.txt' % name)
        write_text(storage / 'cmd.tmp', '@%s\n%s%s\n' % (name, '\n' * (first - 1), '\n'.join(self.blueprint(l, storage) for l in lines)))
        replace_file(storage / 'cmd.tmp', storage / self.live.inbox)
        limit, begun, checked = self.patience(lines), time.time(), time.time()
        recording = os.environ.get('LIVE_VIDEO_RECORD') == '1'
        last_rec = self.live.recording_progress() if recording and hasattr(self.live, 'recording_progress') else None
        last_progress = begun
        while True:
            text = read_text(answer) if answer.is_file() else ''
            if text.endswith('end\n'):
                for old in storage.glob('res-*.txt'):      # not this one: the engine stops its clock when it sees it
                    if old != answer:
                        remove(old)
                return [(kind, int(n), value) for kind, n, value in (line.split('|', 2) for line in text.splitlines()[:-1])]
            if time.time() - checked > 2:
                checked = time.time()
                there.need_alive('while this ran')
                late = checked - begun > limit
                if recording and hasattr(self.live, 'recording_progress'):
                    cur_rec = self.live.recording_progress()
                    if cur_rec is not None:
                        if cur_rec != last_rec:
                            last_rec = cur_rec
                            last_progress = checked
                        # While frames keep landing in Recording/, the recorder is slow, not frozen.
                        late = checked - last_progress > max(60.0, limit if cur_rec == (0, 0.0) else 60.0)
                why = self.live.frozen(late)
                if why:
                    self.frozen = True
                    return [('err', first, 'no answer after %ds: %s' % (checked - begun, why))]
            time.sleep(.05)

    def _sync_moved_client(self, number, who, line_no):
        """Wait until server and joined client agree on position after move, or return an error message."""
        spos, _ = _parse_pos(self.send(['get %s pos' % who], line_no, 0))
        if not spos:
            return None
        cres = self.send(['until player distance:%s<2 within=5' % spos], line_no, number)
        if not any(k in ('fail', 'err') for k, _, _ in cres):
            return None
        spos2, svec = _parse_pos(self.send(['get %s pos' % who], line_no, 0))
        cpos2, cvec = _parse_pos(self.send(['get player pos'], line_no, number))
        if svec and cvec:
            dist = math.sqrt(sum((a - b) ** 2 for a, b in zip(svec, cvec)))
            if dist < 2.0:
                return None
            return 'server and %s never agreed on position after move (server at %s, %s at %s, distance %.2fm)' % (who, spos2, who, cpos2, dist)
        return 'server and %s never agreed on position after move' % who

    def run(self, lines):
        """Runs a script, across reloads and machines. A failed command stops what follows it."""
        results = []
        try:
            self._run(lines, results)
        finally:  # a key or button still held stays down after setk ends: on the player's own machine, on Windows
            for problem in screen.let_go():
                results.append(('err', self.last_line, 'could not let go: ' + problem))
        return results

    def _run(self, lines, results):
        lines = [clean(i, line) for i, line in enumerate(lines, 1)]
        if any(line.lower().split()[:1] in (['save'], ['reload'], ['upgrade']) for line in lines):
            self.live.changed.touch()
        for first, player, what in parts(lines):
            self.last_line = first
            if isinstance(what, list):
                results += self.send(what, first, player)
                if not (results and results[-1][0] == 'err') and not player and what:
                    m = MOVE_CLIENT.match(what[-1])
                    if m and hasattr(self.live, 'player'):
                        n = int(m.group(1) or 1)
                        who = 'client%s' % (n if n > 1 else '')
                        move_line = first + len(what) - 1
                        self.last_line = move_line
                        err = self._sync_moved_client(n, who, move_line)
                        if err:
                            results.append(('err', move_line, err))
            else:
                try:
                    results.append(self.outside(what.split(), first, player))
                except (Fail, ValueError) as e:
                    results.append(('err', first, str(e)))
            if results and results[-1][0] == 'err':
                break

    def outside(self, words, number, player):
        """One command that is not the bridge's."""
        refused = words[0].lower() == 'fails'
        step, words = words[refused].lower(), words[refused + 1:]
        if step == 'leave':
            if not player:
                raise Fail('leave is for a joined player: client leave')
            self.live.player(player).leave()
        elif player and step not in ('key', 'click', 'hold', 'release', 'type'):
            raise Fail('%s is not for a joined player' % step)
        elif step == 'upgrade':
            failed = [r for r in self.send(['save'], number) if r[0] == 'err']
            if failed:
                return failed[0]
            self.live.upgrade()
        elif step == 'reload':
            self.live.reload_session()
        else:
            try:
                kind, text = steps.STEPS[step](self.live.player(player) if player else self.live, *words) or ('ok', '')
            except TypeError:
                raise Fail('wrong number of words for %s: see setk do help' % step)
            if refused:
                kind, text = ('pass', '') if kind == 'fail' else ('fail', 'was not refused: ' + ' '.join([step] + words))
            return kind, number, text
        return 'ok', number, ''


def report(results, numbered, scenario=None):
    """Only answers and problems; passes and successes are counted."""
    out, passed = [], sum(kind == 'pass' for kind, _, _ in results)
    failed = [r for r in results if r[0] in ('fail', 'err')]
    for kind, number, text in results:
        if kind in ('say', 'note'):
            out.append(text)
        elif kind in ('fail', 'err'):
            prefix = 'FAIL ' + scenario if scenario else ('FAIL' if kind == 'fail' else 'ERROR')
            out.append('%s%s %s' % (prefix, ' line %d:' % number if numbered else '', text))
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
    standalone = live is None  # setk live do: main.py has already recovered
    live = live or running()
    is_live = live.command == 'live'
    if is_live:
        check_lease(live.game.state, live.ctx.root)
        if standalone:
            recover(live.game)
    with alone(live.busy, 'setk do in %s' % live.ctx.root):
        since = None
        if is_live:
            prev = check_lease(live.game.state, live.ctx.root)
            since = prev['since'] if lease_alive(prev) else time.time()
            write_lease(live.game.state, live.ctx.root, 'setk live do', kind='command', since=since)
        try:
            wanted = mode('\n'.join(lines))
            if wanted != 'offline':
                live.expect_players('\n'.join(lines))
                live.open_to_players(wanted)
            if not live.game.running():
                live.up()
            return run(live, lines)
        finally:
            if is_live:
                finish_lease(live.game, live.ctx.root, 'setk live do', since)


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
