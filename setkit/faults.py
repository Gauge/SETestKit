"""What went wrong in a game log: each distinct problem once, counted, with the mod's own stack frames.

A log entry is a timestamped line and the lines under it. It is a fault when it reports a compile error, a
crash, a definition file the game rejected, or an exception that passed through code which is not the game's.
The game's own frames say where an exception surfaced, rarely whose fault it is, so they are only shown when
there is nothing else.
"""
import re

ENTRY = re.compile(r'^\d{4}-\d\d-\d\d (\d\d:\d\d:\d\d)\.\d+ - Thread: *\d+ -> *')
FRAME = re.compile(r'^\s*at ([\w.<>`+\[\],]+)\(')
GAME = re.compile(r'^(Sandbox|VRage\w*|SpaceEngineers|System|Microsoft|Havok|HarmonyLib|SharpDX|ParallelTasks|SETestKit\.Testing|ProtoBuf|Steam\w*|Pulsar|'
                  r'DynamicClass|Epic|EOS|RecastDetour|KeenSoftwareHouse|Bepu\w+|Mono|MonoMod|Torch|NLog)\b')
PATTERNS = (r'Compilation of .* failed|error CS\d+|-> +Exception: System\.|MyInitializer\.OnCrash|Script.*has thrown'
            r'|ModCrashedException|Exception in render!|-> +Torch \w+ .* \[exception\]$')     # a Torch plugin's NLog line with an exception (Torch.cs)
REJECTED = re.compile(r'MOD_(?:CRITICAL_)?ERROR: (.*)')
WIDTH = 240


def entries(text):
    """(time, lines) of every log entry."""
    found = None
    for line in text.splitlines():
        m = ENTRY.match(line)
        if m:
            if found:
                yield found
            found = (m.group(1), [line])
        elif found:
            found[1].append(line)
    if found:
        yield found


def whole(found):
    """The entries, with a definition error as one: the game logs its mod, file and text as three."""
    found = iter(found)
    for time, lines in found:
        m = REJECTED.search(lines[0])
        if m:
            file = re.split(r'[\\/]|in file: ', next(found, (0, ['?']))[1][0])[-1]
            lines = next(found, (0, ['?']))[1]
            said = ENTRY.sub('', lines[0]).strip() + (' ' + lines[1] if lines[0].endswith(':') and len(lines) > 1 else '')
            said = re.sub(r'^.*[\\/](?=[^\\/]+\.cs\()', '', said)    # a compile error names its file itself
            mod = m.group(1).strip() or 'the game'
            lines = ['MOD_ERROR: %s: %s' % (mod if file == 'Unknown' else '%s of %s' % (file, mod), said)] + lines[1:]
        yield time, lines


def find(text, own=''):
    """[(message, frames, count, time of the first)], in the order they first happened."""
    pattern = re.compile('^MOD_ERROR: |' + PATTERNS + ('|' + own if own else ''))
    found = {}
    for time, lines in whole(entries(text)):
        frames = [m.group(1) for m in map(FRAME.match, lines) if m]
        mine = [f for f in frames if not GAME.match(f)]
        hit = next((line for line in lines if pattern.search(line)), None)
        if hit is None and not mine:
            continue
        # The exception's own line says more than the entry's when the entry only announces it.
        thrown = None if lines[0].startswith('MOD_ERROR: ') else next(
            (line for line in lines if re.search(r'\w+Exception\b', line) and not FRAME.match(line)), None)
        message = ENTRY.sub('', thrown or hit or lines[0]).strip()[:WIDTH]
        frames = (mine or frames)[:4]
        key = (re.sub(r'\d+', '#', message), tuple(frames))
        if key in found:
            found[key][2] += 1
        else:
            found[key] = [message, frames, 1, time]
    # Every crash ends in OnCrash, every compile error in a line for the whole mod: worth a line only when nothing says why.
    said_where = any('.cs(' in f[0] for f in found.values())
    rest = [f for f in found.values() if f[0] != 'MyInitializer.OnCrash' and not (said_where and re.search('Compilation of .* failed', f[0]))]
    return [tuple(f) for f in rest or found.values()]


def from_mod(found):
    """Whether any fault came from a mod's code or definitions rather than the game or kit."""
    return any('MOD_ERROR: ' in msg or any(not GAME.match(f) and not f.startswith('SETestKitBridge.') for f in frames)
               for msg, frames, _, _ in found)


def describe(found, limit=8, command='live'):
    """Lines to print: the message, how often, and the call path innermost first."""
    out = []
    for message, frames, count, _ in found[:limit]:
        out.append(message + (' (x%d)' % count if count > 1 else ''))
        if frames:
            out.append('  at ' + ' < '.join(frames))
    if len(found) > limit:
        out.append('+%d more (setk %s errors %d)' % (len(found) - limit, command, len(found)))
    return out
