"""Builds a live-test world from one of the player's saves (setk live world). The source is only read.

Copies the planet (.vx2) and the player, drops every grid, loads exactly the given mods (local mod
folder names, in order), turns spectator on and autosave off, applies session settings (added when the
source world lacks them), and copies extra files in, such as a mod's config under Storage/.

A grids file defines grids(kit), returning the test grids built with kit.grid(...) and kit.block(...):
see the Kit class below and the README. Entity ids are drawn from a fixed seed, so a world is the same
every time it is built, on every system.
"""
import importlib.util
import os
import random
import re
import shutil

from .common import Fail, write_text

GRID = re.compile(r'<MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_CubeGrid">(.*?)</MyObjectBuilder_EntityBase>\s*', re.S)
CHARACTER = re.compile(r'xsi:type="MyObjectBuilder_Character">.*?<PositionAndOrientation>(.*?)</PositionAndOrientation>', re.S)
CELL = {'Large': 2.5, 'Small': 0.5}


def read(path):
    with open(path, encoding='utf-8-sig') as f:
        return f.read()


def vector(frame, name):
    m = re.search(r'<%s x="([^"]+)" y="([^"]+)" z="([^"]+)"' % name, frame)
    return tuple(float(v) for v in m.groups())


class Kit:
    """What a grids.py builds with. Positions are in the player's own frame: +X right, +Y up, +Z back
    toward the player, from an origin `ahead` metres in front of them and `above` metres up."""

    LARGE_ARMOUR = 'LargeBlockArmorBlock'
    SMALL_ARMOUR = 'SmallBlockArmorBlock'

    def __init__(self, frame, seed=65489, ahead=15.0, above=3.0):
        self.frame = frame
        self.position = vector(frame, 'Position')
        self.forward = vector(frame, 'Forward')
        self.up = vector(frame, 'Up')
        f, u = self.forward, self.up
        self.right = (f[1] * u[2] - f[2] * u[1], f[2] * u[0] - f[0] * u[2], f[0] * u[1] - f[1] * u[0])
        self.origin = tuple(p + ahead * a + above * b for p, a, b in zip(self.position, f, u))
        self._rng = random.Random(seed)
        self._ids = {}

    def id(self, key=None):
        """A fresh entity id; with a key, the same id every time that key is asked for, so one
        block can refer to another (a stator's TopBlockId) before or after it is built."""
        if key is None:
            return self._rng.getrandbits(62)
        if key not in self._ids:
            self._ids[key] = self._rng.getrandbits(62)
        return self._ids[key]

    def at(self, cell=(0, 0, 0), size='Large', lift=0.0):
        """The world position of a grid cell, counted from the origin in cells of the given size."""
        c = CELL[size]
        return tuple(o + c * cell[0] * r + (c * cell[1] + lift) * u - c * cell[2] * f
                     for o, r, u, f in zip(self.origin, self.right, self.up, self.forward))

    def offset(self, position, cells, size='Large'):
        c = CELL[size]
        return tuple(p + c * (cells[0] * r + cells[1] * u - cells[2] * f)
                     for p, r, u, f in zip(position, self.right, self.up, self.forward))

    def block(self, subtype, min=(0, 0, 0), xsi='MyObjectBuilder_CubeBlock', extra='', key=None, forward=None, up=None):
        """One block. extra is XML placed inside the block (or a function returning it, called when
        the grid is written); key names it for kit.id; forward/up orient it (Base6 names)."""
        return {'xsi': xsi, 'subtype': subtype, 'min': tuple(min), 'extra': extra, 'key': key, 'forward': forward, 'up': up}

    def grid(self, name, blocks, at, static=False, size='Large', key=None):
        """One grid at world position `at`, oriented like the player, as sector XML."""
        frame = re.sub(r'<Position x="[^"]+" y="[^"]+" z="[^"]+" />', '<Position x="%r" y="%r" z="%r" />' % tuple(at), self.frame)
        body = []
        for b in blocks:
            eid = self.id(b['key']) if b['key'] is not None else self.id()
            extra = b['extra']() if callable(b['extra']) else b['extra']
            orient = ''
            if b['forward'] or b['up']:
                orient = '\n          <BlockOrientation Forward="%s" Up="%s" />' % (b['forward'] or 'Forward', b['up'] or 'Up')
            body.append('\n        <MyObjectBuilder_CubeBlock xsi:type="%s">'
                        '\n          <SubtypeName>%s</SubtypeName>'
                        '\n          <EntityId>%d</EntityId>'
                        '\n          <Min x="%d" y="%d" z="%d" />%s%s'
                        '\n        </MyObjectBuilder_CubeBlock>' % ((b['xsi'], b['subtype'], eid) + b['min'] + (orient, extra)))
        return ('<MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_CubeGrid">'
                '\n      <SubtypeName />'
                '\n      <EntityId>%d</EntityId>'
                '\n      <PersistentFlags>CastShadows InScene</PersistentFlags>'
                '\n      <PositionAndOrientation>%s</PositionAndOrientation>'
                '\n      <GridSizeEnum>%s</GridSizeEnum>'
                '\n      <CubeBlocks>%s\n      </CubeBlocks>'
                '\n      <DisplayName>%s</DisplayName>'
                '\n      <IsStatic>%s</IsStatic>'
                '\n    </MyObjectBuilder_EntityBase>\n    ') % (
                    self.id(key if key is not None else ('grid', name)), frame, size, ''.join(body), name,
                    'true' if static else 'false')


def load_grids(path):
    spec = importlib.util.spec_from_file_location('setk_grids', path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    if not hasattr(module, 'grids'):
        raise Fail('%s has no grids(kit) function' % path)
    return module.grids


def setting(text, key, value):
    """Sets <key> in the session settings, adding it to <Settings> when the source world lacks it."""
    pattern = re.compile(r'<%s>[^<]*</%s>|<%s\s*/>' % (key, key, key))
    tag = '<%s>%s</%s>' % (key, value, key)
    if pattern.search(text):
        return pattern.sub(lambda m: tag, text, count=1)
    if '<Settings>' in text:
        return text.replace('<Settings>', '<Settings>\n    ' + tag, 1)
    return text


def with_mods(text, mods):
    items = ''.join('    <ModItem FriendlyName="%s">\n      <Name>%s</Name>\n      <PublishedServiceName>Steam</PublishedServiceName>\n    </ModItem>\n' % (m, m) for m in mods)
    return re.sub(r'<Mods>.*?</Mods>|<Mods\s*/>', lambda m: '<Mods>\n%s  </Mods>' % items, text, count=1, flags=re.S)


def set_mods(dst, mods):
    """Makes an existing world load exactly these mods."""
    for f in ('Sandbox.sbc', 'Sandbox_config.sbc'):
        write_text(os.path.join(str(dst), f), with_mods(read(os.path.join(str(dst), f)), mods))


def build(src, dst, mods=(), grids=None, settings=(), copy=(), seed=65489):
    """Builds the world folder dst from the save src. settings and copy are 'key=value' strings."""
    src, dst = str(src), str(dst).rstrip('/\\')
    name = os.path.basename(dst)
    if os.path.exists(dst):
        shutil.rmtree(dst)
    os.makedirs(dst)
    for f in os.listdir(src):
        if f.endswith('.vx2') or f == 'thumb.jpg':
            shutil.copy2(os.path.join(src, f), dst)

    sector = read(os.path.join(src, 'SANDBOX_0_0_0_.sbs'))
    dropped = len(GRID.findall(sector))
    sector = GRID.sub('', sector)
    added = []
    if grids:
        m = CHARACTER.search(sector)
        if m is None:
            raise Fail('the source world has no character to place the test grids beside')
        made = load_grids(str(grids))(Kit(m.group(1), seed=seed))
        made = [made] if isinstance(made, str) else list(made)
        added = re.findall(r'<DisplayName>([^<]*)</DisplayName>', ''.join(made))
        anchor = '<MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_Character">'
        sector = sector.replace(anchor, ''.join(made) + anchor, 1)
    write_text(os.path.join(dst, 'SANDBOX_0_0_0_.sbs'), sector)

    values = [('SessionName', name), ('EnableSpectator', 'true'), ('AutoSaveInMinutes', '0')]
    values += [tuple(part.strip() for part in kv.split('=', 1)) for kv in settings]
    for f in ('Sandbox.sbc', 'Sandbox_config.sbc'):
        text = with_mods(read(os.path.join(src, f)), mods)
        for k, v in values:
            text = setting(text, k, v)
        write_text(os.path.join(dst, f), text)

    for spec in copy:
        rel, _, source = spec.partition('=')
        target = os.path.join(dst, rel)
        os.makedirs(os.path.dirname(target), exist_ok=True)
        shutil.copy2(source, target)

    return 'built %s: %d grids dropped, %s added; mods %s' % (dst, dropped, ', '.join(added) or 'none', ','.join(mods) or 'none')
