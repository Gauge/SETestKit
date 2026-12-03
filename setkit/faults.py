"""What went wrong in a game log: each distinct problem once, counted, with the mod's own stack frames.

A log entry is a timestamped line and the lines under it. It is a fault when it reports a compile error, a
crash, or an exception that passed through code which is not the game's. The game's own frames say where an
exception surfaced, rarely whose fault it is, so they are only shown when there is nothing else.
"""
import re

ENTRY = re.compile(r'^\d{4}-\d\d-\d\d (\d\d:\d\d:\d\d)\.\d+ - Thread: *\d+ -> *')
FRAME = re.compile(r'^\s*at ([\w.<>`+\[\],]+)\(')
GAME = re.compile(r'^(Sandbox|VRage\w*|SpaceEngineers|System|Microsoft|Havok|HarmonyLib|SharpDX|ParallelTasks|ProtoBuf|Steam\w*|Pulsar|'
                  r'DynamicClass|Epic|EOS|RecastDetour|KeenSoftwareHouse)\b')
PATTERNS = (r'Compilation of .* failed|error CS\d+|-> +Exception: System\.|MyInitializer\.OnCrash|Script.*has thrown|MOD_ERROR'
            r'|ModCrashedException|Exception in render!')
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


def find(text, own=''):
    """[(message, frames, count, time of the first)], in the order they first happened."""
    pattern = re.compile(PATTERNS + ('|' + own if own else ''))
    found = {}
    for time, lines in entries(text):
        frames = [m.group(1) for m in map(FRAME.match, lines) if m]
        mine = [f for f in frames if not GAME.match(f)]
        hit = next((line for line in lines if pattern.search(line)), None)
        if hit is None and not mine:
            continue
        # The exception's own line says more than the entry's when the entry only announces it.
        thrown = next((line for line in lines if re.search(r'\w+Exception\b', line) and not FRAME.match(line)), None)
        message = ENTRY.sub('', thrown or hit or lines[0]).strip()[:WIDTH]
        frames = (mine or frames)[:4]
        key = (re.sub(r'\d+', '#', message), tuple(frames))
        if key in found:
            found[key][2] += 1
        else:
            found[key] = [message, frames, 1, time]
    # Every crash ends in OnCrash: worth a line only when nothing says why.
    rest = [f for f in found.values() if f[0] != 'MyInitializer.OnCrash']
    return [tuple(f) for f in rest or found.values()]


def describe(found, limit=8):
    """Lines to print: the message, how often, and the call path innermost first."""
    out = []
    for message, frames, count, _ in found[:limit]:
        out.append(message + (' (x%d)' % count if count > 1 else ''))
        if frames:
            out.append('  at ' + ' < '.join(frames))
    if len(found) > limit:
        out.append('+%d more (setk live errors %d)' % (len(found) - limit, len(found)))
    return out
