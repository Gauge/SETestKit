"""setk decompile <Full.Type.Name> [assembly.dll]
setk decompile <Full.Type.Name>:: [assembly.dll]
setk decompile <Full.Type.Name>::<Member> [assembly.dll]

The decompiled C# of one game type, to see what the game really does (save order, script loading,
storage paths, whitelists) instead of guessing. Without an assembly, the game's assemblies are
searched for the type. Use setk search to find its full name. Output is cached in out/decompiled, by version
of the game, and printed as its path. ilspycmd is installed into .tools/ on first use (one NuGet download).

With ::<Member>, prints only that member (all overloads) with its cached file path and line numbers.
With ::, lists the type's members with one line each and their line numbers.
"""
import os
import re
import sys
from pathlib import Path

from . import update
from .common import KIT, WINDOWS, Context, Fail, heavy, kit_out, read_text, write_text

ASSEMBLIES = ('Sandbox.Game Sandbox.Common VRage.Game VRage SpaceEngineers.Game SpaceEngineers.ObjectBuilders VRage.Library '
              'VRage.Scripting VRage.Math VRage.Input VRage.Render VRage.Render11 Sandbox.Graphics VRage.Platform.Windows').split()


def assemblies(bin64):
    """First-party assembly candidates shared by search and decompile."""
    return sorted(p for p in bin64.iterdir()
                  if p.is_file() and p.suffix.lower() in ('.dll', '.exe')
                  and (p.stem.lower().startswith(('sandbox.', 'vrage.', 'spaceengineers.'))
                       or p.stem.lower() in ('vrage', 'spaceengineers')))


def _scan_csharp_braces(lines):
    """Return per-line list of (col, ch) for structural {, }, ; outside strings, comments, parens and brackets."""
    in_block = False
    in_verbatim = False
    paren = 0
    bracket = 0
    result = []
    for line in lines:
        events = []
        i, n = 0, len(line)
        in_str = False
        in_char = False
        while i < n:
            ch = line[i]
            nxt = line[i + 1] if i + 1 < n else ''
            if in_block:
                if ch == '*' and nxt == '/':
                    in_block = False
                    i += 2
                else:
                    i += 1
            elif in_verbatim:
                if ch == '"':
                    if nxt == '"':
                        i += 2
                    else:
                        in_verbatim = False
                        i += 1
                else:
                    i += 1
            elif in_str:
                if ch == '\\':
                    i += 2
                elif ch == '"':
                    in_str = False
                    i += 1
                else:
                    i += 1
            elif in_char:
                if ch == '\\':
                    i += 2
                elif ch == "'":
                    in_char = False
                    i += 1
                else:
                    i += 1
            else:
                if ch == '/' and nxt == '/':
                    break
                if ch == '/' and nxt == '*':
                    in_block = True
                    i += 2
                elif ch == '@' and nxt == '"':
                    in_verbatim = True
                    i += 2
                elif ch == '"':
                    in_str = True
                    i += 1
                elif ch == "'":
                    in_char = True
                    i += 1
                elif ch == '(':
                    paren += 1
                    i += 1
                elif ch == ')':
                    paren = max(0, paren - 1)
                    i += 1
                elif ch == '[':
                    bracket += 1
                    i += 1
                elif ch == ']':
                    bracket = max(0, bracket - 1)
                    i += 1
                elif ch in '{};' and paren == 0 and bracket == 0:
                    events.append((i, ch))
                    i += 1
                else:
                    i += 1
        result.append(events)
    return result


def _strip_attributes(header):
    """Remove leading [Attr(...)] blocks from a C# member header."""
    s = header.strip()
    while s.startswith('['):
        depth = 0
        i = 0
        while i < len(s):
            if s[i] == '[':
                depth += 1
            elif s[i] == ']':
                depth -= 1
                if depth == 0:
                    s = s[i + 1:].strip()
                    break
            i += 1
        else:
            break
    return s


def _member_names_and_sig(raw_lines, raw_events, type_short):
    """Extract (names_list, one_line_signature) from a member's source lines."""
    # Collect header lines up to first structural { or ; (outside attributes/parens) or =>
    header_parts = []
    for line, evs in zip(raw_lines, raw_events):
        s = line.strip()
        if not s or s.startswith('//'):
            continue
        header_parts.append(s)
        if evs or '=>' in s:
            break
    header = _strip_attributes(' '.join(header_parts))
    # Cut off body / initializer for signature display
    sig = re.split(r'\s*(?:\{|=>)', header, maxsplit=1)[0].strip()
    sig = re.sub(r'\s+', ' ', sig)
    if len(sig) > 120:
        sig = sig[:117] + '...'

    # Determine member name(s) from header before {, =>, ;
    head = re.split(r'(?:\{|=>|;)', header, maxsplit=1)[0].strip()
    # Nested type
    m = re.search(r'\b(?:class|struct|interface|enum|delegate)\s+([A-Za-z_][\w<>]*)', head)
    if m:
        raw_name = m.group(1)
        clean = raw_name.split('<', 1)[0]
        return [raw_name, clean], sig

    # Method / constructor / operator / finalizer (has '(' before any '=')
    before_eq = head.split('=', 1)[0]
    if '(' in before_eq:
        before_paren = before_eq.split('(', 1)[0].strip()
        # Strip generic method type parameters <T, U> at end
        before_paren = re.sub(r'<[^<>]*>$', '', before_paren).strip()
        m_op = re.search(r'\boperator\s+(.+)$', before_paren)
        if m_op:
            return ['operator ' + m_op.group(1).strip()], sig
        m_id = re.search(r'([~A-Za-z_][\w.]*)$', before_paren)
        if m_id:
            full = m_id.group(1)
            short = full.rsplit('.', 1)[-1]
            names = [full]
            if short != full:
                names.append(short)
            if short == type_short:
                names.append('.ctor')
                if 'static ' in before_paren:
                    names.append('.cctor')
            return names, sig

    # Indexer: this[...]
    if re.search(r'\bthis\s*\[', before_eq):
        return ['this', 'Item'], sig

    # Property / event / field
    # For fields with multiple declarators or single declarator, take identifier before = or end
    m_id = re.search(r'([A-Za-z_][\w.]*)\s*$', before_eq.strip())
    if m_id:
        full = m_id.group(1)
        short = full.rsplit('.', 1)[-1]
        return ([full, short] if short != full else [full]), sig
    return [], sig


def parse_members(source, type_name):
    """Parse top-level members of the primary type in an ILSpy-decompiled C# file.
    Returns list of dicts: {names, sig, start, end, text} (1-based inclusive line numbers).
    """
    lines = source.splitlines()
    events = _scan_csharp_braces(lines)
    type_short = type_name.rsplit('.', 1)[-1].rsplit('+', 1)[-1].split('`', 1)[0]

    # Find the opening '{' of the target type body.
    # For file-scoped `namespace Foo;`, the outer type opens at depth 0 -> body depth 1.
    # For block-scoped `namespace Foo { ... }`, the outer type opens at depth 1 -> body depth 2.
    # For nested types (A+B), find the innermost class/struct/interface/enum declaration matching type_short.
    depth = 0
    body_depth = None
    body_start_line = None
    body_end_line = None
    saw_type = False
    is_enum = False
    for idx, line in enumerate(lines):
        if body_depth is None:
            if not saw_type:
                m_type = re.search(r'\b(class|struct|interface|enum)\s+' + re.escape(type_short) + r'\b', line)
                if m_type:
                    saw_type = True
                    is_enum = m_type.group(1) == 'enum'
            for _, ch in events[idx]:
                if ch == '{':
                    depth += 1
                    if saw_type and body_depth is None:
                        body_depth = depth
                        body_start_line = idx + 1
                elif ch == '}':
                    depth -= 1
        else:
            for _, ch in events[idx]:
                if ch == '{':
                    depth += 1
                elif ch == '}':
                    depth -= 1
                    if depth < body_depth:
                        body_end_line = idx
                        break
            if body_end_line is not None:
                break

    if body_depth is None:
        return []
    if body_end_line is None:
        body_end_line = len(lines)

    if is_enum:
        members = []
        for idx in range(body_start_line, body_end_line):
            stripped = lines[idx].strip()
            if not stripped or stripped.startswith(('//', '[')):
                continue
            m_val = re.match(r'^([A-Za-z_]\w*)', stripped)
            if m_val:
                members.append({
                    'names': [m_val.group(1)],
                    'sig': stripped.rstrip(','),
                    'start': idx + 1,
                    'end': idx + 1,
                    'text': lines[idx],
                })
        return members

    # Walk lines inside [body_start_line, body_end_line) tracking member boundaries at body_depth.
    members = []
    cur_start = None
    depth = body_depth
    for idx in range(body_start_line, body_end_line):
        line = lines[idx]
        stripped = line.strip()
        if cur_start is None:
            if not stripped or stripped.startswith('//'):
                continue
            cur_start = idx
        ended = False
        for _, ch in events[idx]:
            if ch == '{':
                depth += 1
            elif ch == '}':
                depth -= 1
                if depth == body_depth:
                    ended = True
            elif ch == ';' and depth == body_depth:
                ended = True
        if ended and cur_start is not None:
            chunk = lines[cur_start:idx + 1]
            names, sig = _member_names_and_sig(chunk, events[cur_start:idx + 1], type_short)
            if names:
                members.append({
                    'names': names,
                    'sig': sig,
                    'start': cur_start + 1,
                    'end': idx + 1,
                    'text': '\n'.join(chunk),
                })
            cur_start = None
    return members


def decompile_type(kind, assembly_arg=None):
    """Ensure the decompiled .cs file for `kind` exists in out/decompiled and return its Path."""
    bin64 = Path(Context().need_game().bin64)
    dest = kit_out() / 'decompiled' / update.game(bin64) / (re.sub(r'[^\w.+-]', '_', kind) + '.cs')
    if not dest.is_file():
        tools_dir = KIT / '.tools' if os.access(KIT, os.W_OK) else kit_out() / 'tools'
        tool = tools_dir / ('ilspycmd.exe' if WINDOWS else 'ilspycmd')
        if not tool.is_file():
            print('installing ilspycmd into %s' % tool.parent, file=sys.stderr)
            code, output = heavy(['dotnet', 'tool', 'install', 'ilspycmd', '--tool-path', tool.parent])
            if code and 'Format version is higher than supported' in output:
                # ilspycmd 10+ uses the .NET 10 tool format; fall back to the last .NET 8/9 release on .NET 9 SDKs.
                code, output = heavy(['dotnet', 'tool', 'install', 'ilspycmd', '--version', '9.1.0.7988', '--tool-path', tool.parent])
            if code:
                raise Fail('could not install ilspycmd\n%s' % output)
        if assembly_arg:
            candidates = [Path(assembly_arg) if Path(assembly_arg).is_file() else bin64 / assembly_arg]
        else:
            candidates = list(dict.fromkeys([bin64 / (a + '.dll') for a in ASSEMBLIES] + assemblies(bin64)))
        for dll in candidates:
            # ilspycmd targets an older .NET; let it run on whatever runtime is installed
            code, source = heavy([tool, '-t', kind, dll], env={'DOTNET_ROLL_FORWARD': 'Major'}) if dll.is_file() else (1, '')
            if not code and re.search(r'\b(class|struct|interface|enum|delegate) ', source):
                print('found in %s' % dll.name, file=sys.stderr)
                write_text(dest, source)
                break
        else:
            raise Fail('%s not found in %s' % (kind, candidates[0] if assembly_arg else 'the usual game assemblies; name the dll'))
    return dest


def main(argv):
    if not argv or argv[0].startswith('-'):
        print(__doc__)
        return 2
    target = argv[0]
    assembly_arg = argv[1] if len(argv) > 1 else None

    if '::' not in target:
        print(decompile_type(target, assembly_arg))
        return 0

    kind, member = target.split('::', 1)
    if not kind:
        raise Fail('missing type name before ::')
    dest = decompile_type(kind, assembly_arg)
    source = read_text(dest)
    members = parse_members(source, kind)

    if not member:
        # List members with one line each (skip compiler-generated <> helpers)
        shown = [m for m in members if '<>' not in m['names'][0]]
        print(dest)
        for m in shown:
            print('L%-5d %s' % (m['start'], m['sig']))
        print('%d members in %s' % (len(shown), kind))
        return 0

    # Match member (exact first, then case-insensitive)
    found = [m for m in members if member in m['names']]
    if not found:
        low = member.lower()
        found = [m for m in members if any(n.lower() == low for n in m['names'])]
    if not found:
        raise Fail("no member '%s' in %s (use setk decompile %s:: to list members)" % (member, kind, kind))

    for i, m in enumerate(found):
        if i:
            print()
        loc = '%s:%d' % (dest, m['start']) if m['start'] == m['end'] else '%s:%d-%d' % (dest, m['start'], m['end'])
        print('// ' + loc)
        print(m['text'])
    return 0
