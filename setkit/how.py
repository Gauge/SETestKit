"""setk how <words> [--all]  how to test a game feature, or use a part of this kit
setk how                    everything it knows about, by name
setk how <area/scenario>    one of the kit's scenarios

Prints what to know, and a scenario that does it: copy its commands.
Long sections are capped at 15 lines; pass --all to print the whole section.
"""
import importlib
import re

from .common import KIT, read_text

FEATURES, REFERENCE = KIT / 'docs/features.txt', KIT / 'docs/reference.md'
SCENARIOS = KIT / 'tests/features'
COMMANDS = 'check lint mutate new init sim live decompile search workshop publish doctor update version'.split()
SHOWN = 3
MAX_LINES = 15
STOP = {'a', 'an', 'the', 'and', 'or', 'of', 'to', 'in', 'for', 'on', 'with', 'how', 'do', 'i', 'is', 'my'}


def features():
    """[(names, [scenario], note)] from docs/features.txt."""
    rows = [line.split('|') for line in read_text(FEATURES).splitlines() if line.strip() and not line.startswith('#')]
    return [(names.strip(), scenarios.split(), note.strip()) for names, scenarios, note in rows]


def reference():
    """[(names, text)]: the sections of docs/reference.md, and what each command says about itself."""
    parts = re.split(r'^## (.+)\n', read_text(REFERENCE), flags=re.M)[1:]
    found = [(name.replace(' |', ','), text.strip()) for name, text in zip(parts[::2], parts[1::2])]
    return found + [('setk ' + name, importlib.import_module('setkit.' + name).__doc__.strip()) for name in COMMANDS] + [('setk test', importlib.import_module('setkit.tests').__doc__.strip())]


def _stem(word):
    w = word.lower()
    if len(w) > 4 and w.endswith('ies'):
        return w[:-3] + 'y'
    if len(w) > 4 and w.endswith('ing'):
        return w[:-3]
    if len(w) > 4 and w.endswith('ed'):
        return w[:-2]
    if len(w) > 3 and w.endswith('es') and not w.endswith(('ses', 'xes', 'zes', 'ches', 'shes')):
        return w[:-1]
    if len(w) > 3 and w.endswith('s') and not w.endswith('ss'):
        return w[:-1]
    return w


def _word_re(word):
    w = word.lower()
    if len(w) > 4 and w.endswith('ies'):
        return re.escape(w[:-3]) + '(?:y|ies)'
    stem = _stem(word)
    if len(stem) > 3 and stem.endswith('e'):
        return re.escape(stem[:-1]) + '(?:e|ing|ed)'
    return re.escape(stem)


def _norm_phrase(text):
    words = [w for w in re.split(r'[\s,]+', text.strip()) if w]
    return ' '.join(_stem(w) for w in _query_words(words))


def _query_words(words):
    kept = [w for w in words if w.lower() not in STOP]
    return kept or words


def score(words, names, text, allow_partial=False):
    """Score how well a row matches words. Name/command matches outrank body matches; exact phrases outrank scattered words."""
    words = _query_words(words)
    aliases = [a.strip() for a in names.lower().split(',')]
    norm_aliases = [_norm_phrase(a) for a in aliases]
    norm_aliases_no_setk = [a[5:] if a.startswith('setk ') else a for a in norm_aliases]
    phrase = _norm_phrase(' '.join(words))
    raw_phrase = ' '.join(words).lower()

    total = 0
    matched = 0
    if len(words) > 1:
        if phrase == norm_aliases[0] or phrase == norm_aliases_no_setk[0]:
            total += 200
        elif phrase in norm_aliases[1:] or phrase in norm_aliases_no_setk[1:]:
            total += 150
        elif any(phrase in a for a in norm_aliases):
            total += 120
        elif re.search(r'\b' + re.escape(raw_phrase) + r'\b', text, re.I):
            total += 30

    for word in words:
        pat = _word_re(word)
        exact_pat = r'^(?:setk )?%s(s|es|ed|ing)?$' % pat
        if re.match(exact_pat, aliases[0], re.I):
            total += 60
            matched += 1
        elif any(re.match(exact_pat, a, re.I) for a in aliases[1:]):
            total += 45
            matched += 1
        elif re.search(r'\b' + pat, aliases[0], re.I):
            total += 35
            matched += 1
        elif any(re.search(r'\b' + pat, a, re.I) for a in aliases[1:]):
            total += 25
            matched += 1
        elif re.search(r'\b' + pat, text, re.I):
            total += 3
            matched += 1
        elif not allow_partial:
            return 0

    if not matched:
        return 0
    if len(words) > 1 and matched == len(words):
        total += 20
    return total


def ranked(words, rows, allow_partial=False):
    scored = [(score(words, row[0], ' '.join(map(str, row[1:])), allow_partial=allow_partial), row) for row in rows]
    return [(s, row) for s, row in sorted(scored, key=lambda r: -r[0]) if s]


def _section_command(names):
    primary = names.split(',')[0].strip()
    if primary.startswith('setk '):
        primary = primary[5:]
    return 'setk how %s --all' % primary


def _points_to(note, printed_parts):
    if not note or not printed_parts:
        return False
    targets = [t.rstrip('.') for t in re.findall(r'\bsetk how ([\w.-]+)', note)]
    for target in targets:
        for part_names, _ in printed_parts:
            if score([target], part_names, '') >= 25:
                return True
    return False


def show_section(names, text, show_all=False):
    lines = text.splitlines()
    if not show_all and len(lines) > MAX_LINES + 1:
        shown = lines[:MAX_LINES]
        while shown and not shown[-1].strip():
            shown.pop()
        rest = len(lines) - len(shown)
        body = '\n'.join('  ' + line for line in shown)
        print('%s\n%s\n  ... (%d more lines: %s)' % (names.upper(), body, rest, _section_command(names)))
    else:
        print('%s\n%s' % (names.upper(), '\n'.join('  ' + line for line in lines)))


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
    show_all = '--all' in argv
    args = [a for a in argv if a != '--all']
    words = [w for w in re.split(r'[\s,]+', ' '.join(args)) if w]
    if len(words) == 1 and '/' in words[0] and (SCENARIOS / (words[0] + '.txt')).is_file():
        show_scenario(words[0])
        return 0
    if not words:
        print('PARTS OF THE KIT  ' + '; '.join(names.split(',')[0] for names, _ in reference()))
        print('GAME FEATURES     ' + '; '.join(dict.fromkeys(', '.join(names.split(', ')[:2]) for names, _, _ in features())))
        return 0
    refs, feats = reference(), features()
    parts, games = ranked(words, refs), ranked(words, feats)
    if not parts and not games and len(_query_words(words)) > 1:
        parts, games = ranked(words, refs, allow_partial=True), ranked(words, feats, allow_partial=True)
    best = max([s for s, _ in parts + games] or [0])
    if not best:
        q = ' '.join(words)
        w0 = _query_words(words)[0]
        print("nothing about '%s': setk how lists what there is, setk do help %s finds commands, setk search %s finds game code"
              % (q, w0, w0))
        return 1
    # A word only mentioned in passing matters when nothing is named after it.
    name_floor = 25
    cutoff = name_floor if best >= name_floor else 1
    parts = [row for s, row in parts if s >= cutoff and s * 2 >= best][:1]
    games = [row for s, row in games if s >= cutoff and (best < 150 or s * 2 > best) and not _points_to(row[2], parts)]
    for names, text in parts:
        show_section(names, text, show_all=show_all)
    for i, row in enumerate(games[:SHOWN]):
        show_feature(*row, whole=i == 0 and not parts)
    if len(games) > SHOWN:
        print('also: ' + '; '.join(row[0] for row in games[SHOWN:SHOWN + 10]))
    return 0
