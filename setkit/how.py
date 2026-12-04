"""setk how <words>    how to test a game feature, or use a part of this kit
setk how            everything it knows about, by name
setk how <area/scenario>    one of the kit's scenarios

Prints what to know, and a scenario that does it: copy its commands.
"""
import importlib
import re

from .common import KIT, read_text

FEATURES, REFERENCE = KIT / 'docs/features.txt', KIT / 'docs/reference.md'
SCENARIOS = KIT / 'tests/features'
COMMANDS = 'check lint mutate new init sim live decompile search workshop publish doctor update version'.split()
SHOWN = 3


def features():
    """[(names, [scenario], note)] from docs/features.txt."""
    rows = [line.split('|') for line in read_text(FEATURES).splitlines() if line.strip() and not line.startswith('#')]
    return [(names.strip(), scenarios.split(), note.strip()) for names, scenarios, note in rows]


def reference():
    """[(names, text)]: the sections of docs/reference.md, and what each command says about itself."""
    parts = re.split(r'^## (.+)\n', read_text(REFERENCE), flags=re.M)[1:]
    found = [(name.replace(' |', ','), text.strip()) for name, text in zip(parts[::2], parts[1::2])]
    return found + [('setk ' + name, importlib.import_module('setkit.' + name).__doc__.strip()) for name in COMMANDS] + [('setk test', importlib.import_module('setkit.tests').__doc__.strip())]


def score(words, names, text):
    """0 when a word is missing; more when the words are in the name, most when they are the name."""
    aliases = [a.strip() for a in names.lower().split(',')]
    phrase = ' '.join(words).lower()
    if len(words) > 1 and phrase in aliases:
        return 99 if phrase == aliases[0] else 50
    total = 0
    for word in words:
        # the plural finds the singular, and the other way round
        stem = re.escape(word[:-1] if len(word) > 3 and word.endswith('s') else word)
        if re.search(r'(^|, |setk )%s(s|es)?(,|$)' % stem, names, re.I):
            total += 12 if re.fullmatch(r'(?:setk )?%s(s|es)?' % stem, aliases[0], re.I) else 9
        elif re.search(r'\b' + stem, names, re.I):
            total += 6 if re.search(r'\b' + stem, aliases[0], re.I) else 4
        elif re.search(r'\b' + stem, text, re.I):
            total += 1
        else:
            return 0
    return total


def ranked(words, rows):
    scored = [(score(words, row[0], ' '.join(map(str, row[1:]))), row) for row in rows]
    return [(s, row) for s, row in sorted(scored, key=lambda r: -r[0]) if s]


def show_scenario(name):
    print('\n'.join('    ' + line for line in read_text(SCENARIOS / (name + '.txt')).splitlines() if line.strip()))


def show_feature(names, scenarios, note, whole):
    print('%s%s' % (names.upper(), '\n  ' + note if note else ''))
    if whole and scenarios:
        show_scenario(scenarios[0])
        scenarios = scenarios[1:]
    for name in scenarios:
        print('  setk how ' + name)


def main(argv):
    words = [w for w in re.split(r'[\s,]+', ' '.join(argv)) if w]
    if len(words) == 1 and '/' in words[0] and (SCENARIOS / (words[0] + '.txt')).is_file():
        show_scenario(words[0])
        return 0
    if not words:
        print('PARTS OF THE KIT  ' + '; '.join(names.split(',')[0] for names, _ in reference()))
        print('GAME FEATURES     ' + '; '.join(dict.fromkeys(', '.join(names.split(', ')[:2]) for names, _, _ in features())))
        return 0
    parts, games = ranked(words, reference()), ranked(words, features())
    best = max([s for s, _ in parts + games] or [0])
    if not best:
        if len(words) > 1:  # no entry has them all
            return max(main([w]) for w in words)
        print("nothing about '%s': setk how lists what there is, setk do help %s finds commands, setk search %s finds game code"
              % (words[0], words[0], words[0]))
        return 1
    # A word only mentioned in passing matters when nothing is named after it.
    cutoff = 4 * len(words) if best >= 4 * len(words) else 1
    parts = [row for s, row in parts if s >= cutoff and s * 2 >= best][:1]
    games = [row for s, row in games if s >= cutoff and (best < 50 or s * 2 > best)]
    for names, text in parts:
        print('%s\n%s' % (names.upper(), '\n'.join('  ' + line for line in text.splitlines())))
    for i, row in enumerate(games[:SHOWN]):
        show_feature(*row, whole=i == 0 and not parts)
    if len(games) > SHOWN:
        print('also: ' + '; '.join(row[0] for row in games[SHOWN:SHOWN + 10]))
    return 0
