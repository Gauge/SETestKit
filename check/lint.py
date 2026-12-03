#!/usr/bin/env python3
"""setk lint: check a mod's definitions and layout without starting the game.

  setk lint [--root <mod root>] [--no-game]

ERROR (exit 1), each a thing the game gets wrong at load or later:
  * a .sbc file that is not well-formed XML (an undeclared xsi: prefix included): the file is skipped
  * the same definition id (TypeId/SubtypeId) twice in the mod: one silently replaces the other
  * a model, icon, texture or sound the definitions name that is in neither the mod nor the game
  * two blocks of one grid size sharing a BlockPairName: the G-menu pairs the wrong blocks
  * scripts in the wrong place: .cs directly in Data/Scripts, or outside Data/Scripts in a plain mod
  * the script folder changed from the published copy's: the game names every world's storage
    folder (<mod id>_<script folder>) after it, so a rename forgets every world's settings
WARN:
  * a component descriptor's subtype that no definition (the mod's or the game's) declares
  * a Guid in code that uses ModStorage, not registered by a ModStorageComponent definition
  * no metadata.mod at the content root

The mod is the folder of the nearest setk.ini (or SETK_CONFIG, or --root). Its content root is
Content/ in an MDK2 project ([mod] project), the mod root otherwise ([mod] content overrides).
"""
import argparse
import configparser
import glob
import os
import re
import sys
import xml.etree.ElementTree as ET

ASSET_EXT = ('.mwm', '.dds', '.png', '.jpg', '.tga', '.xwm', '.wav', '.sbc')
ASSET_TAGS = {'Model', 'Icon', 'ModelPath', 'Texture', 'TexturePath', 'File', 'ColorMetalTexture',
              'NormalGlossTexture', 'AddMapsTexture', 'AlphamaskTexture', 'Image', 'Thumbnail'}
ASSET_ATTRS = {'File', 'Model', 'Texture', 'Icon'}
XSI_TYPE = '{http://www.w3.org/2001/XMLSchema-instance}type'

errors, warnings = [], []


def error(where, what): errors.append('%s: %s' % (where, what))
def warn(where, what): warnings.append('%s: %s' % (where, what))


def read_ini(path):
    p = configparser.ConfigParser(inline_comment_prefixes=(';', '#'), strict=False, interpolation=None)
    p.optionxform = str
    try:
        p.read(path, encoding='utf-8-sig')
    except configparser.Error:
        pass
    return p


def find_config(start):
    if os.environ.get('SETK_CONFIG'):
        return os.path.abspath(os.environ['SETK_CONFIG'])
    d = os.path.abspath(start)
    while True:
        if os.path.isfile(os.path.join(d, 'setk.ini')):
            return os.path.join(d, 'setk.ini')
        parent = os.path.dirname(d)
        if parent == d:
            return None
        d = parent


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


def local(tag):
    return tag.rsplit('}', 1)[-1]


def definition_id(el):
    """(TypeId, SubtypeId) of a definition element, from <Id><TypeId/><SubtypeId/></Id> or <Id Type= Subtype=/>."""
    ident = None
    for child in el:
        if local(child.tag) == 'Id':
            ident = child
            break
    if ident is None:
        return None
    t = ident.get('Type') or ident.findtext('TypeId') or ''
    s = ident.get('Subtype') or ident.findtext('SubtypeId') or ''
    if not t and not s:
        return None
    t = t.strip()
    t = t[len('MyObjectBuilder_'):] if t.startswith('MyObjectBuilder_') else t
    return t, s.strip()


def lint_definitions(content, game_content, fs):
    defs = {}          # id -> first file
    pairs = {}         # (pair name, cube size) -> (subtype, file)
    subtypes = set()
    registered_guids = set()
    sbc_files = sorted(glob.glob(os.path.join(content, 'Data', '**', '*.sbc'), recursive=True))
    for path in sbc_files:
        rel = os.path.relpath(path, content)
        try:
            tree = ET.parse(path)
        except ET.ParseError as e:
            error(rel, 'not well-formed XML (%s); the game skips the whole file' % e)
            continue
        for el in tree.iter():
            ident = definition_id(el)
            if ident is not None and local(el.tag) != 'Id':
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
            if local(el.tag) == 'RegisteredStorageGuids' or (el.get(XSI_TYPE) or '').endswith('ModStorageComponentDefinition'):
                for g in el.iter():
                    if g.text and re.fullmatch(r'\s*[0-9a-fA-F-]{36}\s*', g.text):
                        registered_guids.add(g.text.strip().lower())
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
    return sbc_files, subtypes, registered_guids


def game_subtypes(game_content):
    found = set()
    for path in glob.glob(os.path.join(game_content, 'Data', '**', '*.sbc'), recursive=True):
        try:
            text = open(path, encoding='utf-8-sig', errors='replace').read()
        except OSError:
            continue
        found.update(m.strip() for m in re.findall(r'<SubtypeId>([^<]*)</SubtypeId>', text))
        found.update(re.findall(r'<Id\s+Type="[^"]*"\s+Subtype="([^"]*)"', text))
    return found


DESCRIPTOR = re.compile(r'\[\s*MyEntityComponentDescriptor\s*\(\s*typeof\s*\(\s*([\w.]+)\s*\)\s*,\s*(?:true|false)\s*((?:,\s*"[^"]*"\s*)*)\)', re.S)


def lint_scripts(root, content, scripts, mdk, sbc_subtypes, registered_guids, game_content):
    skip = re.compile(r'[\\/](bin|obj|out|tests?|tools|\.git)[\\/]')
    cs = sorted(f for f in glob.glob(os.path.join(scripts, '**', '*.cs'), recursive=True)
                if not skip.search('/' + os.path.relpath(f, scripts)))
    if not mdk:
        for path in glob.glob(os.path.join(scripts, '*.cs')):
            error(os.path.relpath(path, root), 'directly in Data/Scripts: the game compiles only Data/Scripts/<folder>/, so it is ignored')
        data = os.path.join(content, 'Data')
        for path in glob.glob(os.path.join(data, '**', '*.cs'), recursive=True):
            if not os.path.abspath(path).startswith(os.path.abspath(scripts) + os.sep):
                error(os.path.relpath(path, root), 'outside Data/Scripts: never compiled')
    wanted = {}
    guids = {}
    for path in cs:
        rel = os.path.relpath(path, root)
        text = open(path, encoding='utf-8-sig', errors='replace').read()
        for m in DESCRIPTOR.finditer(text):
            for s in re.findall(r'"([^"]*)"', m.group(2)):
                wanted.setdefault(s, rel)
        if re.search(r'\bModStorage|\.Storage\b|MyModStorageComponent', text):
            for g in re.findall(r'new\s+Guid\s*\(\s*"([0-9a-fA-F-]{36})"\s*\)', text):
                guids.setdefault(g.lower(), rel)
    unknown = [s for s in wanted if s not in sbc_subtypes]
    if unknown and game_content:
        vanilla = game_subtypes(game_content)
        unknown = [s for s in unknown if s not in vanilla]
    for s in unknown:
        warn(wanted[s], 'component descriptor names subtype "%s", which no definition %s declares: the component never attaches'
             % (s, 'in the mod or the game' if game_content else 'in the mod'))
    for g, rel in guids.items():
        if g not in registered_guids:
            warn(rel, 'Guid %s is used in a file that touches ModStorage but no ModStorageComponent definition registers it '
                      '(unregistered keys are not saved)' % g)
    return cs


def lint_storage_folder(root, mdk, project, scripts, workshop_id, bin64):
    """The published copy's script folder must equal the one this repository produces."""
    if mdk:
        mine = {os.path.splitext(os.path.basename(project))[0]}
    else:
        mine = {d for d in os.listdir(scripts) if os.path.isdir(os.path.join(scripts, d))} if os.path.isdir(scripts) else set()
    if not workshop_id or not bin64:
        return
    steamapps = os.path.abspath(os.path.join(bin64, '..', '..', '..'))
    cache = os.path.join(steamapps, 'workshop', 'content', '244850', workshop_id)
    published_scripts = os.path.join(cache, 'Data', 'Scripts')
    if not os.path.isdir(published_scripts):
        return
    published = {d for d in os.listdir(published_scripts) if os.path.isdir(os.path.join(published_scripts, d))}
    for gone in sorted(published - mine):
        error('setk.ini', 'the published copy (%s) has Data/Scripts/%s but this mod builds %s: every world\'s storage '
                          'folder <mod id>_%s would be orphaned (settings forgotten)%s'
              % (workshop_id, gone, ', '.join(sorted(mine)) or 'none', gone,
                 '; name the MDK2 project %s.csproj' % gone if mdk and len(published) == 1 else ''))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('--root', help='the mod root (default: the folder of the nearest setk.ini)')
    ap.add_argument('--no-game', action='store_true', help='do not look in the game\'s Content for assets and subtypes')
    args = ap.parse_args()

    if args.root:
        root = os.path.abspath(args.root)
        config = os.path.join(root, 'setk.ini') if os.path.isfile(os.path.join(root, 'setk.ini')) else None
    else:
        config = find_config(os.getcwd())
        if not config:
            sys.exit('setk: no setk.ini here or above (setk init writes one; --root names a mod)')
        root = os.path.dirname(config)
    ini = read_ini(config) if config else configparser.ConfigParser()

    def cfg(section, key, default=''):
        return ini.get(section, key, fallback=default).strip() or default

    def path(v):
        return v if os.path.isabs(v) else os.path.join(root, v)

    project = cfg('mod', 'project')
    if not project and not config:
        found = [f for f in glob.glob(os.path.join(root, '*.csproj')) + glob.glob(os.path.join(root, '*', '*.csproj'))
                 if 'Mal.Mdk2' in open(f, encoding='utf-8-sig', errors='replace').read()]
        project = os.path.relpath(found[0], root) if found else ''
    mdk = bool(project)
    if mdk:
        # MDK2: the project folder's Source/ (or the project folder itself) and its Content/
        pdir = os.path.relpath(os.path.dirname(path(project)), root)
        default_scripts = os.path.join(pdir, 'Source') if os.path.isdir(path(os.path.join(pdir, 'Source'))) else pdir
        content = path(cfg('mod', 'content', os.path.join(pdir, 'Content')))
        scripts = path(cfg('mod', 'scripts', default_scripts))
    else:
        content = path(cfg('mod', 'content', '.'))
        scripts = path(cfg('mod', 'scripts', os.path.join(os.path.relpath(content, root), 'Data', 'Scripts')))
    content, scripts = os.path.normpath(content), os.path.normpath(scripts)

    kit = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    bin64 = os.environ.get('SETK_BIN64', '')
    for ini_path in (os.path.join(root, 'mdk.local.ini'), os.path.join(kit, 'local.ini')):
        if not bin64 and os.path.isfile(ini_path):
            bin64 = read_ini(ini_path).get('mdk', 'binarypath', fallback='').strip()
    game_content = None
    if not args.no_game and bin64 and os.path.isdir(os.path.join(bin64, '..', 'Content')):
        game_content = os.path.abspath(os.path.join(bin64, '..', 'Content'))

    fs = CaseInsensitiveFs()
    sbc, subtypes, guids = lint_definitions(content, game_content, fs)
    cs = lint_scripts(root, content, scripts, mdk, subtypes, guids, game_content)
    lint_storage_folder(root, mdk, project, scripts, cfg('mod', 'workshop'), bin64)
    if not os.path.isfile(os.path.join(content, 'metadata.mod')):
        warn(os.path.relpath(content, root) if content != root else '.', 'no metadata.mod (the game writes one on publish; commit it)')

    for w in warnings:
        print('WARN  ' + w)
    for e in errors:
        print('ERROR ' + e)
    print('%s: %d definition files, %d scripts, %d errors, %d warnings%s' % (
        'FAIL' if errors else 'PASS', len(sbc), len(cs), len(errors), len(warnings),
        '' if game_content else ' (game content not checked)'))
    sys.exit(1 if errors else 0)


if __name__ == '__main__':
    main()
