"""Builds a live-test world from one of the player's saves (setk live world). The source is only read.

Copies the planet (.vx2) and the player, drops every grid, loads exactly the given mods (local mod
folder names, in order), turns spectator on, autosave, wildlife and encounters off, applies session settings (added when the
source world lacks them), and copies extra files in, such as a mod's config under Storage/.
"""
import os
import re
import shutil
from xml.sax.saxutils import escape

from .common import write_text

# Off, or things that no test made would turn up in it. setk.ini can turn them on again.
CHANCE = ('EnableEncounters=false', 'EnablePlanetaryEncounters=false', 'GlobalEncounterCap=0', 'CargoShipsEnabled=false', 'EnableDrones=false',
          'EnableWolfs=false', 'EnableSpiders=false', 'WeatherSystem=false')

GRID = re.compile(r'<MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_CubeGrid">(.*?)</MyObjectBuilder_EntityBase>\s*', re.S)


def read(path):
    with open(path, encoding='utf-8-sig') as f:
        return f.read()


def setting(text, key, value):
    """Sets <key> in the session settings, adding it to <Settings> when the source world lacks it."""
    pattern = re.compile(r'<%s>[^<]*</%s>|<%s\s*/>' % (key, key, key))
    tag = '<%s>%s</%s>' % (key, escape(str(value)), key)
    if pattern.search(text):
        return pattern.sub(lambda m: tag, text, count=1)
    return re.sub(r'<Settings\b[^>]*(?<!/)>', lambda m: m.group() + '\n    ' + tag, text, count=1)


def with_mods(text, mods, ids=True):
    """ids: LT.<id> mods carry their Workshop PublishedFileId (which some mods check) and IsDependency=true
    so the game does not auto-append their Workshop requirements on top of the mods listed here."""
    def item(m):
        published = re.fullmatch(r'LT\.(\d+)', m) if ids else None
        return ('    <ModItem FriendlyName="%s">\n      <Name>%s</Name>\n' % (escape(m, {'"': '&quot;'}), escape(m))
                + ('      <PublishedFileId>%s</PublishedFileId>\n' % published.group(1) if published else '')
                + '      <PublishedServiceName>Steam</PublishedServiceName>\n'
                + ('      <IsDependency>true</IsDependency>\n' if published else '')
                + '    </ModItem>\n')
    items = ''.join(item(m) for m in mods)
    return re.sub(r'<Mods>.*?</Mods>|<Mods\s*/>', lambda m: '<Mods>\n%s  </Mods>' % items, text, count=1, flags=re.S)


def set_mods(dst, mods, ids=True):
    """Makes an existing world load exactly these mods."""
    for f in ('Sandbox.sbc', 'Sandbox_config.sbc'):
        write_text(os.path.join(str(dst), f), with_mods(read(os.path.join(str(dst), f)), mods, ids))


def build(src, dst, mods=(), settings=(), copy=(), ids=True):
    """Builds the world folder dst from the save src. settings and copy are 'key=value' strings."""
    src, dst = str(src), str(dst).rstrip('/\\')
    name = os.path.basename(dst)
    if os.path.exists(dst):
        shutil.rmtree(dst)
    os.makedirs(dst)
    for f in os.listdir(src):
        if f.endswith('.vx2') or f == 'thumb.jpg':
            shutil.copy2(os.path.join(src, f), dst)

    sector, dropped = GRID.subn('', read(os.path.join(src, 'SANDBOX_0_0_0_.sbs')))
    write_text(os.path.join(dst, 'SANDBOX_0_0_0_.sbs'), sector)

    values = [('SessionName', name), ('EnableSpectator', 'true'), ('AutoSaveInMinutes', '0')]
    values += [tuple(part.strip() for part in kv.split('=', 1)) for kv in (*CHANCE, *settings)]
    for f in ('Sandbox.sbc', 'Sandbox_config.sbc'):
        text = with_mods(read(os.path.join(src, f)), mods, ids)
        for k, v in values:
            text = setting(text, k, v)
        write_text(os.path.join(dst, f), text)

    for spec in copy:
        rel, _, source = spec.partition('=')
        target = os.path.join(dst, rel)
        os.makedirs(os.path.dirname(target), exist_ok=True)
        shutil.copy2(source, target)

    return 'built %s: %d grids dropped; mods %s' % (dst, dropped, ','.join(mods) or 'none')
