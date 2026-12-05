"""setk lint: check a mod's definitions and layout without starting the game.

  setk lint [--root <mod root>] [--no-game]

ERROR (exit 1), each a thing the game gets wrong at load or later:
  * a .sbc file that is not well-formed XML (an undeclared xsi: prefix included): the file is skipped
  * the same definition id (TypeId/SubtypeId) twice in the mod: one silently replaces the other
  * a model, icon, texture or sound the definitions name that is in neither the mod nor the game
  * a component, item, ammo, magazine, weapon or gas named in a .sbc that exists in neither the mod, its dependencies nor the game
  * a texture or subpart that a model in Models/ names and that is missing too, or a model the game cannot read
  * a component Count over 65535: the game skips the whole file
  * two blocks of one grid size sharing a BlockPairName: the G-menu pairs the wrong blocks
  * a particle effect (.sbc, ParticleEffect) with missing/zero DistanceMax, non-GPU GenerationType, unknown property name, wrong Type or Const/Animated/Curve structure, <3 inner curve keys, zero Direction, bad atlas grid/Life, or a Material missing or not matching the 8192x8192 BC7 sRGB 14-mip atlas format
  * scripts outside Data/Scripts in a plain mod: never compiled
  * a session component in another than the first script folder: the game never starts it
  * the script folder changed from the published copy's: the game names every world's storage
    folder (<mod id>_<script folder>) after it, so a rename forgets every world's settings
WARN:
  * a model's LOD that is missing: the block is drawn in full detail at any distance
  * a highlight name that the model does not have: nothing lights up when a player looks at that part
  * a component descriptor's subtype that no definition (the mod's or the game's) declares
  * a Guid in code that uses ModStorage, not registered by a ModStorageComponent definition
  * a particle effect with 3 or >4 inner curve keys, unsorted curve keys, diagonal Direction (Z-flip in Emit.hlsl), non-zero Radius var (uniform scaling), non-zero RGB at alpha 0 (premultiplied color), Streaks with non-Camera Rotation reference, or 0 emission
  * no metadata.mod at the content root

The mod is the folder of the nearest setk.ini (or SETK_CONFIG, or --root). Its content root is
Content/ in an MDK2 project ([mod] project), the mod root otherwise ([mod] content overrides).
"""
import argparse
import difflib
import glob
import hashlib
import json
import os
import re
import struct
import xml.etree.ElementTree as ET
from pathlib import Path

from .common import APP, Context, inside, mdk_project, read_text, shared_state, steam_libraries, steamapps_of
from .lint_particles import lint_particles
from .mwm import Model

ASSET_EXT = ('.mwm', '.dds', '.png', '.jpg', '.tga', '.xwm', '.wav', '.sbc')
ASSET_TAGS = {'Model', 'Icon', 'ModelPath', 'Texture', 'TexturePath', 'File', 'ColorMetalTexture',
              'NormalGlossTexture', 'AddMapsTexture', 'AlphamaskTexture', 'Image', 'Thumbnail'}
ASSET_ATTRS = {'File', 'Model', 'Texture', 'Icon'}
XSI_TYPE = '{http://www.w3.org/2001/XMLSchema-instance}type'

errors, warnings = [], []


def error(where, what): errors.append('%s: %s' % (where.replace(os.sep, '/'), what))
def warn(where, what): warnings.append('%s: %s' % (where.replace(os.sep, '/'), what))


class CaseInsensitiveFs:
    """Finds a relative path as the game does on Windows: ignoring case and slash direction."""

    def __init__(self):
        self.listings = {}

    def entries(self, d):
        if d not in self.listings:
            try:
                self.listings[d] = {e.lower(): e for e in os.listdir(d)}
            except OSError:
                self.listings[d] = {}
        return self.listings[d]

    def find(self, root, relative):
        d = root
        for part in [p for p in re.split(r'[\\/]+', relative) if p and p != '.']:
            name = self.entries(d).get(part.lower())
            if name is None:
                return None
            d = os.path.join(d, name)
        return d if os.path.isfile(d) else None


def int_or(text, other):
    try:
        return int(text)
    except (TypeError, ValueError):
        return other


def local(tag):
    return tag.rsplit('}', 1)[-1]


def strip_ob(text):
    t = (text or '').strip()
    return t[len('MyObjectBuilder_'):] if t.startswith('MyObjectBuilder_') else t


def is_disabled(el):
    if (el.get('Enabled') or '').strip().lower() == 'false':
        return True
    for child in el:
        if local(child.tag) == 'Enabled' and (child.text or '').strip().lower() == 'false':
            return True
    return False


def definition_id(el):
    """(TypeId, SubtypeId) of a definition element, from <Id><TypeId/><SubtypeId/></Id> or <Id Type= Subtype=/>."""
    ident = None
    for child in el:
        if local(child.tag) == 'Id':
            ident = child
            break
    if ident is None:
        return None
    t = strip_ob(ident.get('Type') or ident.findtext('TypeId') or '')
    s = (ident.get('Subtype') or ident.findtext('SubtypeId') or '').strip()
    if not t and not s:
        return None
    return t, s


def definitions(root):
    """(element, id) of each definition: in <Definitions> or one of its lists. An id deeper down only refers to one."""
    for child in root:
        for el in [child] if definition_id(child) else child:
            if definition_id(el):
                yield el, definition_id(el)


def _sbc_files(root, skip_prefabs=False):
    data = inside(Path(root), 'Data')
    if not data.is_dir():
        return []
    files = sorted(glob.glob(os.path.join(glob.escape(str(data)), '**', '*.sbc'), recursive=True))
    if not skip_prefabs:
        return files
    out = []
    for path in files:
        rel = os.path.relpath(path, str(data))
        if rel.split(os.sep, 1)[0].lower() == 'prefabs':
            continue
        out.append(path)
    return out


def _is_particle_file(path):
    try:
        with open(path, 'rb') as f:
            return b'<ParticleEffects' in f.read(512)
    except OSError:
        return False


def index_definitions(root, skip_heavy=False):
    """{TypeId: set(SubtypeId)} for every definition in root/Data/**/*.sbc."""
    found = {}
    for path in _sbc_files(root, skip_prefabs=skip_heavy):
        if skip_heavy and _is_particle_file(path):
            continue
        try:
            tree = ET.parse(path)
        except (ET.ParseError, OSError):
            continue
        for _, (t, s) in definitions(tree.getroot()):
            if t:
                found.setdefault(t, set()).add(s)
    return found


def game_definitions(game_content):
    """{TypeId: set(SubtypeId)} of the game's Content/Data, cached by file count, mtime and size."""
    files = _sbc_files(game_content, skip_prefabs=True)
    max_mtime = total_size = 0
    for path in files:
        try:
            st = os.stat(path)
        except OSError:
            continue
        if st.st_mtime_ns > max_mtime:
            max_mtime = st.st_mtime_ns
        total_size += st.st_size
    stamp = [len(files), max_mtime, total_size]
    cache_dir = shared_state()[0] / 'cache'
    key = hashlib.sha256(os.path.abspath(game_content).encode('utf-8')).hexdigest()[:12]
    cache_file = cache_dir / ('lint-defs-%s.json' % key)
    try:
        cached = json.loads(read_text(cache_file))
        if cached.get('version') == 1 and cached.get('stamp') == stamp:
            return {t: set(subs) for t, subs in cached['defs'].items()}
    except (OSError, ValueError, KeyError, TypeError):
        pass
    found = index_definitions(game_content, skip_heavy=True)
    try:
        cache_dir.mkdir(parents=True, exist_ok=True)
        tmp = cache_file.with_suffix('.%d.tmp' % os.getpid())
        with open(tmp, 'w', encoding='utf-8') as f:
            json.dump({'version': 1, 'stamp': stamp, 'defs': {t: sorted(s) for t, s in found.items()}}, f)
        os.replace(tmp, cache_file)
    except OSError:
        pass
    return found


def dependency_roots(ctx):
    """Content roots of other mods declared in setk.ini ([mods] extra and workshop) that exist on disk."""
    roots, seen = [], set()

    def add(path):
        if path and path.is_dir():
            key = os.path.normcase(os.path.abspath(str(path)))
            if key not in seen and inside(path, 'Data').is_dir():
                seen.add(key)
                roots.append(str(path))

    for entry in ctx.cfg_list('mods', 'extra'):
        name, _, path = entry.partition('=')
        p = ctx.path(path.strip() or name.strip())
        if not p or not p.is_dir():
            continue
        if inside(p, 'Data').is_dir():
            add(p)
        elif (p / 'setk.ini').is_file() or mdk_project(str(p)):
            dep = Context(str(p), detect_output=False)
            proj = dep.cfg('mod', 'project') or ('' if dep.config else mdk_project(str(p)))
            add(dep.scripts_and_content(proj)[1])
        else:
            add(inside(p, 'Content'))

    workshop_ids = [i for i in re.split(r'[\s,]+', ctx.cfg('mods', 'workshop')) if i]
    if workshop_ids:
        libs, lib_seen = [], set()
        for apps in ([steamapps_of(ctx.bin64)] if ctx.bin64 else []) + list(steam_libraries()):
            k = os.path.normcase(str(apps))
            if k not in lib_seen:
                lib_seen.add(k)
                libs.append(apps)
        for item in workshop_ids:
            for apps in libs:
                folder = apps / 'workshop' / 'content' / APP / item
                if folder.is_dir():
                    add(folder)
                    break
    return roots


def closest_names(type_id, subtype, known):
    """Up to three existing names close to type_id/subtype."""
    suggestions = []
    for other_type, subs in sorted(known.items()):
        if other_type != type_id and subtype in subs:
            suggestions.append('%s/%s' % (other_type, subtype))
    pool = sorted(known.get(type_id, ()))
    if pool:
        by_lower = {s.lower(): s for s in pool}
        exact_ci = by_lower.get(subtype.lower())
        if exact_ci and exact_ci not in suggestions:
            suggestions.append(exact_ci)
        for m in difflib.get_close_matches(subtype, pool, n=3, cutoff=0.6):
            if m not in suggestions:
                suggestions.append(m)
        if len(suggestions) < 3:
            for m in difflib.get_close_matches(subtype.lower(), list(by_lower), n=3, cutoff=0.6):
                real = by_lower[m]
                if real not in suggestions:
                    suggestions.append(real)
        if not suggestions:
            sub = [s for s in pool if subtype.lower() in s.lower() or s.lower() in subtype.lower()]
            suggestions.extend(sub[:3])
    elif not suggestions:
        for cand in difflib.get_close_matches(type_id, sorted(known), n=2, cutoff=0.6):
            suggestions.append('%s/%s' % (cand, subtype) if subtype in known[cand] else cand)
    return suggestions[:3]


def _ref_pairs(el):
    """Yield (type_id, subtype_id) references inside one enabled definition element."""
    def walk(node, parent_tag):
        t = local(node.tag)
        if parent_tag == 'Components' and t == 'Component' and node.get('Subtype'):
            yield 'Component', node.get('Subtype').strip()
        elif t == 'CriticalComponent' and node.get('Subtype'):
            yield 'Component', node.get('Subtype').strip()
        elif parent_tag == 'AmmoMagazines' and t == 'AmmoMagazine' and node.get('Subtype'):
            yield 'AmmoMagazine', node.get('Subtype').strip()
        elif t == 'AmmoDefinitionId':
            ti = strip_ob(node.get('Type') or node.get('TypeId') or node.findtext('TypeId') or 'AmmoDefinition')
            si = (node.get('Subtype') or node.get('SubtypeId') or node.findtext('SubtypeId') or '').strip()
            yield ti, si
        elif t == 'WeaponDefinitionId':
            ti = strip_ob(node.get('Type') or node.get('TypeId') or node.findtext('TypeId') or 'WeaponDefinition')
            si = (node.get('Subtype') or node.get('SubtypeId') or node.findtext('SubtypeId') or '').strip()
            yield ti, si
        elif (parent_tag in ('Prerequisites', 'Results') and t == 'Item') or (parent_tag == 'Blueprint' and t == 'Result'):
            ti = strip_ob(node.get('TypeId') or node.get('Type') or node.findtext('TypeId') or '')
            si = (node.get('SubtypeId') or node.get('Subtype') or node.findtext('SubtypeId') or '').strip()
            yield ti, si
        elif t in ('DeconstructId', 'StoredGasId', 'FuelId', 'PhysicalItemId'):
            ti = strip_ob(node.get('TypeId') or node.get('Type') or node.findtext('TypeId') or '')
            si = (node.get('SubtypeId') or node.get('Subtype') or node.findtext('SubtypeId') or '').strip()
            yield ti, si
        elif parent_tag in ('FuelInfo', 'GasInfo', 'ProducedGas') and t == 'Id':
            ti = strip_ob(node.get('Type') or node.get('TypeId') or node.findtext('TypeId') or '')
            si = (node.get('Subtype') or node.get('SubtypeId') or node.findtext('SubtypeId') or '').strip()
            yield ti, si
        for child in node:
            yield from walk(child, t)

    yield from walk(el, '')


def lint_references(trees, known, where):
    """Flag references to components, items, ammo, magazines, weapons or gases that do not exist."""
    seen = set()
    for rel, root in trees:
        for el, ident in definitions(root):
            if is_disabled(el):
                continue
            owner = ident[1] or ident[0] or local(el.tag)
            for ti, si in _ref_pairs(el):
                if not ti or not si or si in known.get(ti, ()):
                    continue
                key = (rel, owner, ti, si)
                if key in seen:
                    continue
                seen.add(key)
                near = closest_names(ti, si, known)
                hint = '; close to it: ' + ', '.join(near) if near else ''
                error(rel, "%s: unknown %s '%s' (not in %s)%s" % (owner, ti, si, where, hint))


def lint_definitions(content, game_content, fs, dep_roots=()):
    defs = {}          # id -> first file
    pairs = {}         # (pair name, cube size) -> (subtype, file)
    mod_defs = {}      # TypeId -> set(SubtypeId)
    subtypes = set()
    registered_guids = set()
    trees = []
    sbc_files = _sbc_files(content)
    for path in sbc_files:
        rel = os.path.relpath(path, content)
        try:
            tree = ET.parse(path)
        except ET.ParseError as e:
            error(rel, 'not well-formed XML (%s); the game skips the whole file' % e)
            continue
        root = tree.getroot()
        trees.append((rel, root))
        ident = None
        for el, ident in definitions(root):
            if ident[0]:
                mod_defs.setdefault(ident[0], set()).add(ident[1])
            subtypes.add(ident[1])
            # a block, its entity container and its component may share an id: key by kind too
            key = (local(el.tag),) + ident
            if key in defs and ident[1]:
                error(rel, '%s %s/%s is also in %s; one silently replaces the other' % (key + (defs[key],)))
            defs.setdefault(key, rel)
            pair = el.findtext('BlockPairName')
            size = el.findtext('CubeSize')
            if pair and size:
                key = (pair.strip(), size.strip())
                if key in pairs and pairs[key][0] != ident[1]:
                    error(rel, '%s and %s (%s) both have BlockPairName %s' % (ident[1], pairs[key][0], pairs[key][1], key[0]))
                pairs.setdefault(key, (ident[1], rel))
        for el in tree.iter():
            if local(el.tag) == 'RegisteredStorageGuids' or (el.get(XSI_TYPE) or '').endswith('ModStorageComponentDefinition'):
                for g in el.iter():
                    if g.text and re.fullmatch(r'\s*[0-9a-fA-F-]{36}\s*', g.text):
                        registered_guids.add(g.text.strip().lower())
            if local(el.tag) == 'Component' and el.get('Subtype') and not 0 <= int_or(el.get('Count'), 0) <= 65535:
                error(rel, 'component %s: Count="%s" is not 0 to 65535; the game skips the whole file' % (el.get('Subtype'), el.get('Count')))
            values = []
            if local(el.tag) in ASSET_TAGS and el.text:
                values.append(el.text.strip())
            values += [v.strip() for k, v in el.attrib.items() if k in ASSET_ATTRS]
            for v in values:
                if not v.lower().endswith(ASSET_EXT) or v.lower().endswith('.sbc'):
                    continue
                if fs.find(content, v) or (game_content and fs.find(game_content, v)):
                    continue
                where = 'the mod' + (' or the game' if game_content else ' (game not checked: --no-game or no binarypath)')
                error(rel, '%s <%s> %s is not in %s' % (ident[1] if ident else local(el.tag), local(el.tag), v, where))
    known = None
    if game_content and trees:
        known = {t: set(s) for t, s in game_definitions(game_content).items()}
        for dep in dep_roots:
            for t, s in index_definitions(dep).items():
                known.setdefault(t, set()).update(s)
        for t, s in mod_defs.items():
            known.setdefault(t, set()).update(s)
        where = 'the mod, its dependencies or the game' if dep_roots else 'the mod or the game'
        lint_references(trees, known, where)
    if trees:
        lint_particles(trees, content, game_content, fs, dep_roots, error, warn)
    return sbc_files, subtypes, registered_guids, known


def lint_models(content, game_content, fs):
    """What the models in Models/ name: the definitions say nothing about it, and the game says it only in its log, if at all."""
    folder = fs.entries(content).get('models')
    models = {}
    for path in sorted(glob.glob(os.path.join(glob.escape(os.path.join(content, folder)), '**', '*.[mM][wW][mM]'), recursive=True)) if folder else []:
        rel = os.path.relpath(path, content)
        try:
            models[rel] = Model(path)
        except (ValueError, struct.error, OSError) as e:
            error(rel, 'the game cannot read this model (%s)' % e)

    def there(name):
        return fs.find(content, name) or (game_content and fs.find(game_content, name))

    where = 'the mod or the game' if game_content else 'the mod'
    lods = {os.path.normcase(there(l) or '') for m in models.values() for l in m.lods}
    textures = {}
    for rel, model in models.items():
        gone = [l for l in model.lods if not there(l)]
        if gone:
            beside = os.path.dirname(rel).replace(os.sep, '\\').lower() + '\\'
            warn(rel, 'its LOD %s not in %s: drawn in full detail at any distance'
                 % (', '.join(l[len(beside):] if l.replace('/', '\\').lower().startswith(beside) else l for l in gone), where))
        if game_content:
            for texture in model.textures:
                if not there(texture):
                    textures.setdefault(texture.lower(), (texture, []))[1].append(rel)
        if os.path.normcase(os.path.join(content, rel)) in lods:
            continue        # the game uses the dummies of the main model only
        for dummy, data in model.dummies.items():
            if 'subpart_' in dummy and data.get('file') and not there(os.path.join(os.path.dirname(rel), data['file'] + '.mwm')):
                error(rel, 'subpart %s: %s.mwm is not beside it' % (dummy, data['file'].strip()))
            names = [n for n in data.get('highlight', '').split(';') if n and not n.startswith('subblock_')]
            lost = [n for n in names if n not in (model.dummies if n.startswith('subpart_') else model.sections)]
            if lost:
                warn(rel, 'highlight of %s: the model has no %s, so nothing of it lights up' % (dummy, ', '.join(lost).strip()))
    for texture, users in textures.values():
        error(users[0], 'texture %s is not in %s%s' % (texture, where, ' (and %d more models)' % (len(users) - 1) if len(users) > 1 else ''))
    return models


def game_subtypes(game_content):
    return {s for subs in game_definitions(game_content).values() for s in subs}


DESCRIPTOR = re.compile(r'\[\s*MyEntityComponentDescriptor\s*\(\s*typeof\s*\(\s*([\w.]+)\s*\)\s*,\s*(?:true|false)\s*((?:,\s*"[^"]*"\s*)*)\)', re.S)


def lint_scripts(root, content, scripts, assemblies, sbc_subtypes, registered_guids, game_content, known_defs=None):
    skip = re.compile(r'[\\/](bin|obj|out|tests?|tools|\.git)[\\/]')
    cs = sorted(f for f in glob.glob(os.path.join(glob.escape(scripts), '**', '*.cs'), recursive=True)
                if not skip.search('/' + os.path.relpath(f, scripts)))
    if assemblies is not None:
        for name, files in assemblies[1:]:
            for path in files:
                if re.search(r'(?m)^\s*\[.*\bMySessionComponentDescriptor\b', read_text(path)):
                    error(os.path.relpath(path, root), 'its session component never starts: the game starts only those in Data/Scripts/%s, the first it compiles' % assemblies[0][0])
        data = glob.escape(str(inside(Path(content), 'Data')))
        for path in glob.glob(os.path.join(data, '**', '*.cs'), recursive=True):
            if not os.path.normcase(os.path.abspath(path)).startswith(os.path.normcase(os.path.abspath(scripts)) + os.sep):
                error(os.path.relpath(path, root), 'outside Data/Scripts: never compiled')
    wanted = {}
    guids = {}
    for path in cs:
        rel = os.path.relpath(path, root)
        text = read_text(path)
        for m in DESCRIPTOR.finditer(text):
            for s in re.findall(r'"([^"]*)"', m.group(2)):
                wanted.setdefault(s, rel)
        if re.search(r'\bModStorage|\.Storage\b|MyModStorageComponent', text):
            for g in re.findall(r'new\s+Guid\s*\(\s*"([0-9a-fA-F-]{36})"\s*\)', text):
                guids.setdefault(g.lower(), rel)
    unknown = [s for s in wanted if s not in sbc_subtypes]
    if unknown and game_content:
        vanilla = {s for subs in known_defs.values() for s in subs} if known_defs is not None else game_subtypes(game_content)
        unknown = [s for s in unknown if s not in vanilla]
    for s in unknown:
        warn(wanted[s], 'component descriptor names subtype "%s", which no definition %s declares: the component never attaches'
             % (s, 'in the mod or the game' if game_content else 'in the mod'))
    for g, rel in guids.items():
        if g not in registered_guids:
            warn(rel, 'Guid %s is used in a file that touches ModStorage but no ModStorageComponent definition registers it '
                      '(unregistered keys are not saved)' % g)
    return cs


def lint_storage_folder(mdk, project, scripts, workshop_id, bin64):
    """The published copy's script folder must equal the one this repository produces."""
    if mdk:
        mine = {os.path.splitext(os.path.basename(project))[0]}
    else:
        mine = {d for d in os.listdir(scripts) if os.path.isdir(os.path.join(scripts, d))} if os.path.isdir(scripts) else set()
    if not workshop_id or not bin64:
        return
    steamapps = os.path.abspath(os.path.join(bin64, '..', '..', '..'))
    cache = os.path.join(steamapps, 'workshop', 'content', '244850', workshop_id)
    published_scripts = str(inside(Path(cache), 'Data', 'Scripts'))
    if not os.path.isdir(published_scripts):
        return
    published = {d for d in os.listdir(published_scripts) if os.path.isdir(os.path.join(published_scripts, d))}
    for gone in sorted(published - mine):
        error('setk.ini', 'the published copy (%s) has Data/Scripts/%s but this mod builds %s: every world\'s storage '
                          'folder <mod id>_%s would be orphaned (settings forgotten)%s'
              % (workshop_id, gone, ', '.join(sorted(mine)) or 'none', gone,
                 '; name the MDK2 project %s.csproj' % gone if mdk and len(published) == 1 else ''))


def main(argv):
    ap = argparse.ArgumentParser(prog='setk lint', description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('--root', help='the mod root (default: the folder of the nearest setk.ini)')
    ap.add_argument('--no-game', action='store_true', help="do not look in the game's Content for assets and subtypes")
    args = ap.parse_args(argv)
    del errors[:], warnings[:]

    ctx = Context(args.root)
    if not args.root:
        ctx.need_mod()
    root = str(ctx.root)
    project = ctx.cfg('mod', 'project') or ('' if ctx.config else mdk_project(root))
    scripts, content = (os.path.normpath(str(p)) for p in ctx.scripts_and_content(project))
    game_content = None if args.no_game else ctx.game_content

    fs = CaseInsensitiveFs()
    deps = dependency_roots(ctx) if game_content else []
    sbc, subtypes, guids, known = lint_definitions(content, game_content, fs, deps)
    models = lint_models(content, game_content, fs)
    cs = lint_scripts(root, content, scripts, None if project else ctx.assemblies(), subtypes, guids, game_content, known)
    lint_storage_folder(bool(project), project, scripts, ctx.cfg('mod', 'workshop'), ctx.bin64)
    if not os.path.isfile(os.path.join(content, 'metadata.mod')):
        warn(os.path.relpath(content, root), 'no metadata.mod (the game writes one on publish; commit it)')

    for w in warnings:
        print('WARN  ' + w)
    for e in errors:
        print('ERROR ' + e)
    print('%s: %d definition files, %d models, %d scripts, %d errors, %d warnings%s' % (
        'FAIL' if errors else 'PASS', len(sbc), len(models), len(cs), len(errors), len(warnings),
        '' if game_content else ' (game content not checked)'))
    return 1 if errors else 0
