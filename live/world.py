#!/usr/bin/env python3
"""Builds a live-test world from one of the player's saves. The source is only read.

  world.py build --src <world dir> --dst <world dir> [--mods a,b] [--grids grids.py]
                 [--set Key=Value ...] [--copy relative/dest=/abs/source ...] [--seed N]

Copies the planet (.vx2) and the player, drops every grid, loads exactly --mods (local mod folder
names, in order), turns spectator on and autosave off, and applies --set to the session settings
(added when the source world lacks them). --copy places files inside the new world, such as a mod's
config under Storage/<mod>_<script folder>/.

--grids names a Python file defining grids(kit), returning the test grids as a list of XML strings
built with kit.grid(...) and kit.block(...): see the Kit class below and the README. Entity ids are
drawn from a fixed seed, so a world is the same every time it is built.
"""
import argparse
import importlib.util
import os
import random
import re
import shutil
import sys

GRID = re.compile(r'<MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_CubeGrid">(.*?)</MyObjectBuilder_EntityBase>\s*', re.S)
CHARACTER = re.compile(r'xsi:type="MyObjectBuilder_Character">.*?<PositionAndOrientation>(.*?)</PositionAndOrientation>', re.S)
CELL = {'Large': 2.5, 'Small': 0.5}


def read(path):
    return open(path, encoding='utf-8-sig').read()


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
        sys.exit('%s has no grids(kit) function' % path)
    return module.grids


def setting(text, key, value):
    """Sets <key> in the session settings, adding it to <Settings> when the source world lacks it."""
    pattern = re.compile(r'<%s>[^<]*</%s>|<%s\s*/>' % (key, key, key))
    tag = '<%s>%s</%s>' % (key, value, key)
    if pattern.search(text):
        return pattern.sub(tag, text, count=1)
    if '<Settings>' in text:
        return text.replace('<Settings>', '<Settings>\n    ' + tag, 1)
    return text


def build(args):
    src, dst = args.src, args.dst
    name = os.path.basename(dst.rstrip('/'))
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
    if args.grids:
        m = CHARACTER.search(sector)
        if m is None:
            sys.exit('the source world has no character to place the test grids beside')
        kit = Kit(m.group(1), seed=args.seed)
        made = load_grids(args.grids)(kit)
        made = [made] if isinstance(made, str) else list(made)
        added = re.findall(r'<DisplayName>([^<]*)</DisplayName>', ''.join(made))
        anchor = '<MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_Character">'
        sector = sector.replace(anchor, ''.join(made) + anchor, 1)
    open(os.path.join(dst, 'SANDBOX_0_0_0_.sbs'), 'w', encoding='utf-8').write(sector)

    mods = [m for m in (args.mods or '').split(',') if m]
    items = ''.join('    <ModItem FriendlyName="%s">\n      <Name>%s</Name>\n      <PublishedServiceName>Steam</PublishedServiceName>\n    </ModItem>\n' % (m, m) for m in mods)
    settings = [('SessionName', name), ('EnableSpectator', 'true'), ('AutoSaveInMinutes', '0')]
    for kv in args.set or []:
        k, _, v = kv.partition('=')
        settings.append((k.strip(), v.strip()))
    for f in ('Sandbox.sbc', 'Sandbox_config.sbc'):
        text = read(os.path.join(src, f))
        text = re.sub(r'<Mods>.*?</Mods>|<Mods\s*/>', '<Mods>\n%s  </Mods>' % items, text, count=1, flags=re.S)
        for k, v in settings:
            text = setting(text, k, v)
        open(os.path.join(dst, f), 'w', encoding='utf-8').write(text)

    for spec in args.copy or []:
        rel, _, source = spec.partition('=')
        target = os.path.join(dst, rel)
        os.makedirs(os.path.dirname(target), exist_ok=True)
        shutil.copy2(source, target)

    print('built %s: %d grids dropped, %s added; mods %s' % (
        dst, dropped, ', '.join(added) or 'none', ','.join(mods) or 'none'))


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(dest='cmd', required=True)
    b = sub.add_parser('build')
    b.add_argument('--src', required=True)
    b.add_argument('--dst', required=True)
    b.add_argument('--mods', default='')
    b.add_argument('--grids')
    b.add_argument('--set', action='append')
    b.add_argument('--copy', action='append')
    b.add_argument('--seed', type=int, default=65489)
    args = p.parse_args()
    if args.cmd == 'build':
        build(args)


if __name__ == '__main__':
    main()
