"""Particle effect index, search, inspection, and trimmed copying for setk effect.

All property defaults and descriptions are verified against Space Engineers'
MyParticleGPUGenerationData, MyParticleLightData, MyObjectBuilder_ParticleEffect,
MyParticleEffectDataSerializer, and GPU particle shaders (Emit/Simulation/Render.hlsl).
"""
import colorsys
import difflib
import hashlib
import json
import math
import os
import re
import xml.etree.ElementTree as ET
from pathlib import Path

from .common import Context, Fail, inside, read_text, shared_state, write_text
from .lint import CaseInsensitiveFs
from .lint_particles import ENUM_PROPS, GPU_PROPS, LIGHT_PROPS, VALUE_TAGS, lint_particles

INDEX_VERSION = 2

# Exact defaults from VRage.Render.Particles.MyParticleGPUGenerationData.InitDefault()
GPU_DEFAULTS = {
    'Array size': (16.0, 16.0, 0.0),
    'Array offset': 137,
    'Array modulo': 1,
    'Color': (1.0, 1.0, 1.0, 1.0),
    'Color intensity': 1.0,
    'Hue var': 0.0,
    'Bounciness': 0.5,
    'Rotation velocity collision multiplier': 1.0,
    'Distance scaling factor': 0.0,
    'Collision count to kill particle': 0,
    'Emitter size': (0.0, 0.0, 0.0),
    'Emitter inner size': 0.0,
    'Offset': (0.0, 0.0, 0.0),
    'Direction': (0.0, 0.0, -1.0),
    'Velocity': 1.0,
    'Velocity var': 0.0,
    'Direction inner cone': 0.0,
    'Direction cone': 0.0,
    'Acceleration': (0.0, 0.0, 0.0),
    'Acceleration factor [m/s^2]': 0.0,
    'Rotation velocity': 0.0,
    'Rotation velocity var': 0.0,
    'Rotation enabled': True,
    'Radius': 0.1,
    'Radius var': 0.0,
    'Life': 1.0,
    'Life var': 0.0,
    'Soft particle distance scale': 1.0,
    'Streak multiplier': 4.0,
    'Animation frame time': 1.0,
    'Enabled': True,
    'Particles per second': 1000.0,
    'Particles per frame': 0.0,
    'Material': 'Atlas_D_01',
    'OIT weight factor': 1.0,
    'Target coverage': 1.0,
    'Streaks': False,
    'Collide': False,
    'Use Emissivity Channel': False,
    'Use Alpha Anisotropy': False,
    'SleepState': False,
    'Light': False,
    'VolumetricLight': False,
    'Gravity': 0.0,
    'Motion inheritance': 0.0,
    'Rotation reference': 0,
    'Angle': (0.0, 0.0, 0.0),
    'Angle var': (0.0, 0.0, 0.0),
    'Thickness': 1.0,
    'Camera bias': 0.0,
    'Emissivity': 0.0,
    'Shadow alpha multiplier': 5.0,
    'Ambient light factor': 1.0,
    'Motion interpolation': True,
    'Camera Soft Radius': 0.0,
}

# Properties never read by MyParticleGPUGenerationData.FillDataComplete / FillData
UNUSED_GPU_PROPS = {'Target coverage', 'Use Emissivity Channel'}

# Exact defaults from VRage.Render.Particles.MyParticleLightData.InitDefault()
LIGHT_DEFAULTS = {
    'Position': (0.0, 0.0, 0.0),
    'Position var': (0.0, 0.0, 0.0),
    'Color': (1.0, 1.0, 1.0, 1.0),
    'Color var': 0.0,
    'Range': 2.5,
    'Range var': 0.0,
    'Intensity': 10.0,
    'Intensity var': 0.0,
    'Gravity Displacement': 0.0,
    'Falloff': 1.0,
    'Variance Timeout': 0.1,
    'Enabled': True,
}

# Verified what-it-really-does notes for `setk effect show`
GPU_NOTES = {
    'Material': 'atlas texture (default Atlas_D_01)',
    'Array size': 'atlas grid cols,rows (max 63x63)',
    'Array offset': 'first cell index, row-major from 0',
    'Array modulo': 'animation frame count (1=still)',
    'Animation frame time': 's per animation frame',
    'Enabled': 'false emits nothing',
    'Particles per second': 'rate/s (x0.25 on LOW quality)',
    'Particles per frame': 'one-time burst at looping key time (not scaled by quality)',
    'Life': 'particle lifetime (s)',
    'Life var': '+/- lifetime variation (s)',
    'Offset': 'emitter offset in local axes (m, x effect scale)',
    'Emitter size': 'spawn ellipsoid radii (m)',
    'Emitter inner size': 'hollow inner volume share 0..1 (radius=cbrt)',
    'Direction': 'cone axis in local axes (-Z forward; diagonal flips Z)',
    'Direction cone': 'full cone opening angle (deg; 360=sphere)',
    'Direction inner cone': 'empty inner cone share 0..1',
    'Camera bias': 'shift emitter toward camera (m)',
    'Velocity': 'initial speed (m/s, x effect scale)',
    'Velocity var': '+/- speed variation (m/s)',
    'Acceleration': 'constant push in local axes (m/s^2)',
    'Acceleration factor [m/s^2]': 'speed change along travel dir (m/s^2; negative brakes)',
    'Gravity': 'share of total gravity (negative rises)',
    'Motion inheritance': 'share of emitter motion followed by living particles',
    'Motion interpolation': 'false skips path spread between frames',
    'Collide': 'bounce off screen depth buffer',
    'Bounciness': 'speed kept per bounce (0..1)',
    'Collision count to kill particle': 'kill after N bounces (0=never; stops at 10)',
    'SleepState': 'true ignores Collision count to kill',
    'Rotation velocity collision multiplier': 'spin multiplier per bounce',
    'Radius': 'half-width (m) over particle life',
    'Radius var': 'NOT random: scales every particle by (1 + val)',
    'Thickness': 'height/width ratio over life',
    'Distance scaling factor': 'radius x (1 + val * camera_dist_m)',
    'Rotation velocity': 'RADIANS over whole life (not deg/s)',
    'Rotation velocity var': '+/- spin variation (radians over whole life)',
    'Rotation enabled': 'random start angle +/-180 deg (does not toggle spin)',
    'Rotation reference': '0=Camera, 1=Local, 2=LocalAndCamera (1&2 act same)',
    'Angle': 'local orientation (deg; with Rotation reference 1/2)',
    'Angle var': '+/- orientation variation (deg)',
    'Streaks': 'stretch along velocity (Rotation reference 0 only)',
    'Streak multiplier': 'streak length = speed * val * radius',
    'Color': 'premultiplied linear RGBA over life (fade to 0,0,0,0)',
    'Color intensity': 'HDR brightness multiplier over life',
    'Emissivity': 'unlit brightness added regardless of light',
    'Hue var': '+/- hue shift 0..1 (shader comment: broken)',
    'Light': 'lit by sun (with shadow) and ambient light',
    'VolumetricLight': 'lit by sun, shaded darker away from sun',
    'Ambient light factor': 'ambient strength on lit particles',
    'Shadow alpha multiplier': 'alpha multiplier in full shadow (lit)',
    'Soft particle distance scale': 'surface fade distance = val * 0.3m',
    'Camera Soft Radius': 'invisible within val m of camera, fades over +1m',
    'Use Alpha Anisotropy': 'fade when seen edge-on (Rotation reference 1/2)',
    'OIT weight factor': 'order-independent transparency weight',
    'Target coverage': 'never read by the game',
    'Use Emissivity Channel': 'never read by the game',
}

LIGHT_NOTES = {
    'Position': 'offset from effect (m)',
    'Position var': '+/- position jitter (m)',
    'Color': 'light RGB (x Intensity)',
    'Color var': '+/- color variation',
    'Range': 'light radius (m, x effect scale)',
    'Range var': '+/- range variation (m)',
    'Intensity': 'brightness multiplier',
    'Intensity var': '+/- intensity variation',
    'Gravity Displacement': 'offset along gravity (m)',
    'Falloff': 'attenuation falloff',
    'Variance Timeout': 's between random flicker updates',
    'Enabled': 'false disables light',
}

# Logical display order for `show` (texture -> emission -> motion -> shape -> color/light)
GPU_ORDER = [
    'Enabled', 'Material', 'Array size', 'Array offset', 'Array modulo', 'Animation frame time',
    'Particles per second', 'Particles per frame', 'Life', 'Life var',
    'Offset', 'Emitter size', 'Emitter inner size', 'Direction', 'Direction cone', 'Direction inner cone', 'Camera bias',
    'Velocity', 'Velocity var', 'Acceleration', 'Acceleration factor [m/s^2]', 'Gravity',
    'Motion inheritance', 'Motion interpolation',
    'Collide', 'Bounciness', 'Collision count to kill particle', 'SleepState', 'Rotation velocity collision multiplier',
    'Radius', 'Radius var', 'Thickness', 'Distance scaling factor',
    'Rotation velocity', 'Rotation velocity var', 'Rotation enabled', 'Rotation reference', 'Angle', 'Angle var',
    'Streaks', 'Streak multiplier',
    'Color', 'Color intensity', 'Emissivity', 'Hue var',
    'Light', 'VolumetricLight', 'Ambient light factor', 'Shadow alpha multiplier',
    'Soft particle distance scale', 'Camera Soft Radius', 'Use Alpha Anisotropy', 'OIT weight factor',
    'Target coverage', 'Use Emissivity Channel',
]

LIGHT_ORDER = [
    'Enabled', 'Position', 'Position var', 'Color', 'Color var',
    'Range', 'Range var', 'Intensity', 'Intensity var',
    'Gravity Displacement', 'Falloff', 'Variance Timeout',
]

ROT_REF_NAMES = {0: 'Camera', 1: 'Local', 2: 'LocalAndCamera'}

# Query synonyms for `setk effect find` (lower weight than direct matches)
SYNONYMS = {
    'ring': ('shockwave', 'circle', 'circles', 'halo', 'wave', 'portal', 'planar'),
    'shockwave': ('ring', 'wave', 'shock', 'blast', 'explosion', 'planar', 'microwave'),
    'wave': ('shockwave', 'ring', 'microwave', 'blast', 'pulse'),
    'electric': ('lightning', 'arc', 'spark', 'sparks', 'emp', 'plasma', 'welder', 'prototech', 'energy'),
    'electricity': ('lightning', 'electric', 'arc', 'spark', 'sparks', 'emp'),
    'arc': ('lightning', 'electric', 'spark', 'sparks', 'welder', 'plasma', 'ray'),
    'lightning': ('electric', 'arc', 'bolt', 'spark', 'storm', 'thunder'),
    'trail': ('streak', 'streaks', 'exhaust', 'jet', 'plume', 'smoke', 'railgun', 'missile', 'stream'),
    'smoke': ('plume', 'exhaust', 'dust', 'cloud', 'fume', 'lit'),
    'fire': ('flame', 'flames', 'burn', 'burning', 'ember', 'blaze', 'explosion', 'orange', 'glow'),
    'flame': ('fire', 'flames', 'thruster', 'jet', 'exhaust', 'burn'),
    'spark': ('sparks', 'streaks', 'electric', 'welder', 'grinder'),
    'sparks': ('spark', 'streaks', 'electric', 'welder', 'grinder'),
    'glow': ('bright', 'emissive', 'flash', 'flare', 'energy', 'light', 'plasma'),
    'bright': ('glow', 'flash', 'flare', 'emissive', 'light'),
    'beam': ('ray', 'laser', 'streak', 'streaks', 'railgun', 'energy', 'stream'),
    'laser': ('beam', 'ray', 'railgun', 'streaks', 'glow'),
    'plasma': ('energy', 'warp', 'prototech', 'railgun', 'electric', 'glow'),
    'energy': ('plasma', 'warp', 'prototech', 'railgun', 'electric', 'glow', 'ray'),
    'explosion': ('blast', 'warhead', 'destroyed', 'shockwave', 'fire', 'burst'),
    'blast': ('explosion', 'shockwave', 'warhead', 'burst'),
    'loop': ('looping', 'continuous'),
    'looping': ('loop', 'continuous'),
    'continuous': ('loop', 'stream'),
    'oneshot': ('once', 'burst'),
    'once': ('oneshot', 'burst'),
    'flat': ('planar', 'ring', 'circle'),
    'disc': ('planar', 'ring', 'circle', 'portal'),
    'dust': ('dirt', 'sand', 'soil', 'debris', 'rock', 'stone'),
    'water': ('rain', 'bubble', 'bubbles', 'splash', 'steam'),
    'ice': ('snow', 'frost', 'hail', 'cryo'),
    'blue': ('cyan',),
    'cyan': ('blue',),
    'teal': ('cyan', 'green', 'blue'),
    'aqua': ('cyan', 'blue'),
    'orange': ('yellow', 'red'),
    'red': ('orange', 'pink'),
    'purple': ('pink', 'blue'),
    'violet': ('purple', 'pink'),
    'grey': ('gray', 'white', 'dark'),
    'gray': ('grey', 'white', 'dark'),
    'white': ('grey', 'bright'),
    'dark': ('black', 'grey'),
    'black': ('dark',),
}


# --- XML helpers ---------------------------------------------------------------------------------

def _local(tag):
    return tag.rsplit('}', 1)[-1]


def _child(el, name):
    for c in el:
        if _local(c.tag) == name:
            return c
    return None


def _children(el, name):
    return [c for c in el if _local(c.tag) == name]


def _text(el, name):
    c = _child(el, name)
    return (c.text or '').strip() if c is not None else None


def _float_val(text, default=0.0):
    if text is None or text == '':
        return default
    try:
        return float(text)
    except ValueError:
        return default


def _vec3(el):
    return (
        _float_val(_text(el, 'X')),
        _float_val(_text(el, 'Y')),
        _float_val(_text(el, 'Z')),
    )


def _vec4(el):
    return (
        _float_val(_text(el, 'X')),
        _float_val(_text(el, 'Y')),
        _float_val(_text(el, 'Z')),
        _float_val(_text(el, 'W')),
    )


def _fmt_num(x):
    if abs(x) < 1e-6:
        return '0'
    if abs(x - round(x)) < 1e-5 and abs(x) < 1e7:
        return str(int(round(x)))
    return ('%.4g' % x) if abs(x) < 100 else ('%.5g' % x)


def _fmt_vec(v):
    return '(%s)' % ','.join(_fmt_num(x) for x in v)


def _eq_val(a, b, tol=1e-4):
    if isinstance(a, bool) or isinstance(b, bool):
        return bool(a) == bool(b)
    if isinstance(a, str) or isinstance(b, str):
        return str(a) == str(b)
    if isinstance(a, tuple) and isinstance(b, tuple):
        return len(a) == len(b) and all(abs(x - y) <= tol for x, y in zip(a, b))
    if isinstance(a, (int, float)) and isinstance(b, (int, float)):
        return abs(float(a) - float(b)) <= tol
    return a == b


def _is_zero_default(default):
    if isinstance(default, tuple):
        return all(abs(x) <= 1e-6 for x in default)
    if isinstance(default, (int, float)) and not isinstance(default, bool):
        return abs(default) <= 1e-6
    return False


def _read_typed_value(parent, xml_type):
    vtag = VALUE_TAGS.get(xml_type)
    if not vtag:
        return None, False
    node = _child(parent, vtag)
    if node is None:
        return None, False
    if xml_type == 'Float':
        return _float_val(node.text), True
    if xml_type in ('Int', 'Enum'):
        return int(round(_float_val(node.text))), True
    if xml_type == 'Bool':
        return (node.text or '').strip().lower() == 'true', True
    if xml_type == 'Vector3':
        return _vec3(node), True
    if xml_type == 'Vector4':
        return _vec4(node), True
    if xml_type == 'MyTransparentMaterial':
        return (node.text or '').strip(), True
    return None, False


def parse_property(prop, schema):
    """Parse one <Property> element according to schema.
    Returns dict: {name, kind, xml_type, value, malformed}."""
    name = prop.get('Name') or ''
    if name not in schema:
        return {'name': name, 'kind': prop.get('AnimationType') or 'Const',
                'xml_type': prop.get('Type') or '', 'value': None, 'malformed': True}
    kind, xml_type = schema[name]
    ptype = prop.get('Type') or ''
    valid_types = (xml_type, 'Enum') if name in ENUM_PROPS else (xml_type,)
    keys_el = _child(prop, 'Keys')

    if kind == 'Const':
        if keys_el is not None or ptype not in valid_types:
            return {'name': name, 'kind': kind, 'xml_type': xml_type, 'value': None, 'malformed': True}
        val, ok = _read_typed_value(prop, xml_type)
        return {'name': name, 'kind': kind, 'xml_type': xml_type, 'value': val, 'malformed': not ok}

    if kind == 'Animated':
        if keys_el is None or ptype not in valid_types:
            return {'name': name, 'kind': kind, 'xml_type': xml_type, 'value': None, 'malformed': True}
        keys = []
        for k in _children(keys_el, 'Key'):
            t = _float_val(_text(k, 'Time'))
            val, ok = _read_typed_value(k, xml_type)
            if not ok:
                return {'name': name, 'kind': kind, 'xml_type': xml_type, 'value': None, 'malformed': True}
            keys.append((t, val))
        return {'name': name, 'kind': kind, 'xml_type': xml_type, 'value': keys, 'malformed': False}

    # Animated2D
    if keys_el is None or ptype not in valid_types:
        return {'name': name, 'kind': kind, 'xml_type': xml_type, 'value': None, 'malformed': True}
    outer = []
    for ok_el in _children(keys_el, 'Key'):
        ot = _float_val(_text(ok_el, 'Time'))
        v2d = _child(ok_el, 'Value2D')
        if v2d is None:
            return {'name': name, 'kind': kind, 'xml_type': xml_type, 'value': None, 'malformed': True}
        iks_el = _child(v2d, 'Keys')
        inner = []
        if iks_el is not None:
            for ik in _children(iks_el, 'Key'):
                it = _float_val(_text(ik, 'Time'))
                val, ok = _read_typed_value(ik, xml_type)
                if not ok:
                    return {'name': name, 'kind': kind, 'xml_type': xml_type, 'value': None, 'malformed': True}
                inner.append((it, val))
        outer.append((ot, inner))
    return {'name': name, 'kind': kind, 'xml_type': xml_type, 'value': outer, 'malformed': False}


def is_default_property(parsed, defaults):
    """True iff the parsed property produces the exact same runtime behavior as the game default."""
    if parsed['malformed']:
        return False
    name = parsed['name']
    if name not in defaults:
        return False
    default = defaults[name]
    kind = parsed['kind']
    val = parsed['value']

    if kind == 'Const':
        if name == 'Array size' and isinstance(val, tuple) and len(val) == 3:
            # Z component of Array size is unused by FillDataComplete
            return abs(val[0] - default[0]) <= 1e-4 and abs(val[1] - default[1]) <= 1e-4
        return _eq_val(val, default)

    if kind == 'Animated':
        # Empty <Keys /> evaluates to 0 in MyAnimatedProperty.GetInterpolatedValue
        if not val:
            return _is_zero_default(default)
        return all(_eq_val(v, default) for _, v in val)

    # Animated2D: default has 1 outer key with 4 inner keys all equal to default
    if not val:
        return False
    for _, inner in val:
        if len(inner) != 4:
            return False
        if not all(_eq_val(v, default) for _, v in inner):
            return False
    return True


# --- Effect discovery & indexing -----------------------------------------------------------------

def _game_particle_files(game_content):
    if not game_content:
        return []
    data = Path(game_content) / 'Data'
    files = []
    if data.is_dir():
        files.extend(sorted(data.glob('*Particle*.sbc')))
        pdir = data / 'Particles'
        if pdir.is_dir():
            files.extend(sorted(pdir.glob('*.sbc')))
    seen = set()
    out = []
    for f in files:
        key = os.path.normcase(os.path.abspath(str(f)))
        if key not in seen and f.is_file():
            seen.add(key)
            out.append(f)
    return out


def _mod_particle_files(ctx):
    if not ctx or not ctx.config:
        return []
    _, content = ctx.scripts_and_content()
    data = inside(content, 'Data')
    if not data.is_dir():
        return []
    out = []
    for p in sorted(data.rglob('*.sbc')):
        try:
            with open(p, 'rb') as f:
                if b'<ParticleEffect' in f.read():
                    out.append(p)
        except OSError:
            continue
    return out


def _effect_subtype(pe):
    ident = _child(pe, 'Id')
    if ident is None:
        return ''
    return (ident.get('Subtype') or _text(ident, 'SubtypeId') or '').strip()


def _split_words(text):
    """Splits Snake_Case and CamelCase names into lowercase words."""
    return [w.lower() for w in re.findall(r'[A-Z]+(?=[A-Z][a-z]|\b)|[A-Z]?[a-z]+|\d+', text or '')]


def _classify_color(rgba):
    """Maps a premultiplied linear RGBA tuple to a perceptual colour name, or None if transparent."""
    r, g, b, a = rgba
    if a < 0.02 and max(r, g, b) < 0.02:
        return None
    if a > 0.05:
        ur, ug, ub = r / a, g / a, b / a
    else:
        ur, ug, ub = r, g, b
    peak = max(ur, ug, ub)
    if peak < 0.04:
        return 'dark'
    if peak > 1.0:
        ur, ug, ub = ur / peak, ug / peak, ub / peak
        v_eff = 1.0
    else:
        v_eff = peak
    # Gamma lift slightly so linear RGB matches sRGB perception
    sr = min(1.0, max(0.0, ur) ** (1.0 / 2.2))
    sg = min(1.0, max(0.0, ug) ** (1.0 / 2.2))
    sb = min(1.0, max(0.0, ub) ** (1.0 / 2.2))
    h, s, v = colorsys.rgb_to_hsv(sr, sg, sb)
    h_deg = h * 360.0
    if v < 0.16:
        return 'dark'
    if s < 0.16:
        if v > 0.72:
            return 'white'
        if v > 0.30:
            return 'grey'
        return 'dark'
    if h_deg < 16 or h_deg >= 340:
        return 'red'
    if h_deg < 44:
        return 'brown' if v_eff < 0.25 else 'orange'
    if h_deg < 70:
        return 'yellow'
    if h_deg < 162:
        return 'green'
    if h_deg < 204:
        return 'cyan'
    if h_deg < 258:
        return 'blue'
    if h_deg < 298:
        return 'purple'
    return 'pink'


def _summarize_effect(pe, source, file_path):
    """Extracts searchable facts from a <ParticleEffect> XML element."""
    name = _effect_subtype(pe)
    loop = (_text(pe, 'Loop') or 'false').lower() == 'true'
    dmin = _float_val(_text(pe, 'DurationMin'))
    dmax = _float_val(_text(pe, 'DurationMax'))
    duration = dmax if dmax > dmin else dmin
    dist_max = _float_val(_text(pe, 'DistanceMax'))

    gens_el = _child(pe, 'ParticleGenerations')
    lights_el = _child(pe, 'ParticleLights')
    gens = _children(gens_el, 'ParticleGeneration') if gens_el is not None else []
    lights = _children(lights_el, 'ParticleLight') if lights_el is not None else []

    enabled_gens = 0
    enabled_lights = 0
    max_extent = 0.0
    max_life = 0.0
    color_weights = {}
    bright = False
    lit = False
    shapes = set()
    emitter_names = []
    atlases = []

    for lt in lights:
        props_el = _child(lt, 'Properties')
        lt_on = True
        if props_el is not None:
            for p in _children(props_el, 'Property'):
                if p.get('Name') == 'Enabled' and (_text(p, 'ValueBool') or '').lower() == 'false':
                    lt_on = False
        if lt_on:
            enabled_lights += 1
    if enabled_lights:
        shapes.add('light')

    for g in gens:
        if (_text(g, 'GenerationType') or 'CPU') != 'GPU':
            continue
        props_el = _child(g, 'Properties')
        pmap = {}
        if props_el is not None:
            for p in _children(props_el, 'Property'):
                pname = p.get('Name') or ''
                if pname in GPU_PROPS:
                    pmap[pname] = parse_property(p, GPU_PROPS)

        def _const(pname):
            pr = pmap.get(pname)
            if pr and not pr['malformed']:
                return pr['value']
            return GPU_DEFAULTS[pname]

        def _anim_max(pname):
            pr = pmap.get(pname)
            if not pr or pr['malformed']:
                d = GPU_DEFAULTS[pname]
                return max(abs(x) for x in d) if isinstance(d, tuple) else abs(d)
            if not pr['value']:
                return 0.0
            vals = []
            for _, v in pr['value']:
                vals.append(max(abs(x) for x in v) if isinstance(v, tuple) else abs(v))
            return max(vals) if vals else 0.0

        def _curve_vals(pname):
            pr = pmap.get(pname)
            if not pr or pr['malformed']:
                return [GPU_DEFAULTS[pname]]
            out = []
            for _, inner in pr['value']:
                for _, v in inner:
                    out.append(v)
            return out or [GPU_DEFAULTS[pname]]

        if not _const('Enabled'):
            continue
        enabled_gens += 1

        gname = (g.get('Name') or '').strip()
        if gname and gname not in ('ParticleGeneration GPU', 'ParticleGeneration') and gname not in emitter_names:
            emitter_names.append(gname)

        mat = _const('Material')
        asize = _const('Array size')
        aoff = _const('Array offset')
        amod = _const('Array modulo')
        atlas_entry = '%s:%dx%d:%d' % (mat, int(asize[0]), int(asize[1]), int(aoff))
        if atlas_entry not in atlases:
            atlases.append(atlas_entry)
        if amod > 1:
            shapes.add('anim')

        life = max(0.0, float(_const('Life')))
        max_life = max(max_life, life)
        rad_vals = _curve_vals('Radius')
        rad_max = max((abs(v) for v in rad_vals), default=0.1) * max(0.0, 1.0 + float(_const('Radius var')))
        vel_max = _anim_max('Velocity')
        esize_max = _anim_max('Emitter size')
        off_v = _const('Offset')
        off_max = math.sqrt(off_v[0] ** 2 + off_v[1] ** 2 + off_v[2] ** 2)
        extent = rad_max * 2.0 + esize_max * 2.0 + off_max + min(vel_max * min(life, 1.5), 14.0)
        max_extent = max(max_extent, extent)

        rot_ref = int(_const('Rotation reference'))
        streaks = bool(_const('Streaks'))
        if rot_ref in (1, 2):
            shapes.add('planar')
        if streaks and rot_ref == 0:
            shapes.add('streaks')

        pps = _anim_max('Particles per second')
        ppf = _anim_max('Particles per frame')
        cone = _anim_max('Direction cone')
        if ppf > 0:
            shapes.add('burst')
        if pps > 0 and cone <= 45.0 and vel_max >= 1.5:
            shapes.add('stream')
        if (cone >= 180.0 or esize_max >= 1.0) and vel_max < 3.0 and (pps > 0 or ppf > 0):
            shapes.add('cloud')
        if _const('Collide'):
            shapes.add('collide')
        grav = float(_const('Gravity'))
        acc = _const('Acceleration')
        if grav > 0.05:
            shapes.add('falling')
        elif grav < -0.05 or acc[1] > 0.5:
            shapes.add('rising')

        if _const('Light') or _const('VolumetricLight'):
            lit = True
        ci_max = max((float(v) for v in _curve_vals('Color intensity')), default=1.0)
        em_max = max((float(v) for v in _curve_vals('Emissivity')), default=0.0)
        if ci_max > 2.0 or em_max > 0.4:
            bright = True

        weight = max(0.1, rad_max) * (1.5 if ci_max > 2.0 or em_max > 0.4 else 1.0)
        for rgba in _curve_vals('Color'):
            cname = _classify_color(rgba)
            if cname:
                color_weights[cname] = color_weights.get(cname, 0.0) + weight * max(0.1, rgba[3])

    top_colors = [c for c, _ in sorted(color_weights.items(), key=lambda kv: -kv[1])[:3]]
    if max_extent < 0.5:
        size_tag = 'tiny'
    elif max_extent < 2.0:
        size_tag = 'small'
    elif max_extent < 8.0:
        size_tag = 'medium'
    elif max_extent < 25.0:
        size_tag = 'large'
    else:
        size_tag = 'huge'

    return {
        'name': name,
        'source': source,
        'file': str(file_path),
        'emitters': enabled_gens,
        'lights': enabled_lights,
        'loop': loop,
        'duration': round(duration, 2),
        'max_life': round(max_life, 2),
        'distance_max': round(dist_max, 1),
        'extent': round(max_extent, 2),
        'size_tag': size_tag,
        'colors': top_colors,
        'bright': bright,
        'lit': lit,
        'shapes': sorted(shapes),
        'emitter_names': emitter_names,
        'atlases': atlases,
    }


def _index_game_effects(game_content):
    files = _game_particle_files(game_content)
    if not files:
        return []
    max_mtime = total_size = 0
    for f in files:
        try:
            st = f.stat()
            max_mtime = max(max_mtime, st.st_mtime_ns)
            total_size += st.st_size
        except OSError:
            continue
    stamp = [len(files), max_mtime, total_size]
    cache_dir = shared_state()[0] / 'cache'
    key = hashlib.sha256(os.path.abspath(str(game_content)).encode('utf-8')).hexdigest()[:12]
    cache_file = cache_dir / ('effect-index-%s.json' % key)
    try:
        cached = json.loads(read_text(cache_file))
        if cached.get('version') == INDEX_VERSION and cached.get('stamp') == stamp:
            return cached['effects']
    except (OSError, ValueError, KeyError, TypeError):
        pass

    effects = []
    for f in files:
        try:
            root = ET.parse(f).getroot()
        except (ET.ParseError, OSError):
            continue
        for child in root:
            if _local(child.tag) == 'ParticleEffects':
                for pe in _children(child, 'ParticleEffect'):
                    info = _summarize_effect(pe, 'game', f)
                    if info['name']:
                        effects.append(info)
    try:
        cache_dir.mkdir(parents=True, exist_ok=True)
        tmp = cache_file.with_suffix('.%d.tmp' % os.getpid())
        with open(tmp, 'w', encoding='utf-8') as out:
            json.dump({'version': INDEX_VERSION, 'stamp': stamp, 'effects': effects}, out)
        os.replace(tmp, cache_file)
    except OSError:
        pass
    return effects


def _index_mod_effects(ctx):
    effects = []
    for f in _mod_particle_files(ctx):
        try:
            root = ET.parse(f).getroot()
        except (ET.ParseError, OSError):
            continue
        for child in root:
            if _local(child.tag) == 'ParticleEffects':
                for pe in _children(child, 'ParticleEffect'):
                    info = _summarize_effect(pe, 'mod', f)
                    if info['name']:
                        effects.append(info)
    return effects


def load_effect_index(ctx, include_game=True, include_mod=True):
    """Returns list of effect summary dicts (mod overrides flagged if same name as game)."""
    game_list = _index_game_effects(ctx.game_content) if include_game and ctx.game_content else []
    mod_list = _index_mod_effects(ctx) if include_mod else []
    game_names = {e['name'].lower() for e in game_list}
    by_key = {}
    for e in game_list:
        by_key[e['name'].lower()] = e
    for e in mod_list:
        e = dict(e)
        if e['name'].lower() in game_names:
            e['overrides_game'] = True
        by_key[e['name'].lower()] = e
    return list(by_key.values())


def load_effect_element(ctx, name):
    """Loads the raw <ParticleEffect> ET.Element for `name` (mod first, then game).
    Returns (element, source, file_path) or (None, None, None)."""
    target = name.lower()
    sources = [('mod', f) for f in _mod_particle_files(ctx)] + [('game', f) for f in _game_particle_files(ctx.game_content)]

    # Fast targeted extraction first (same trick as effect.py so 27 MB Particles_B.sbc loads in ms)
    pat = re.compile(
        r'<ParticleEffect\b[^>]*>.*?(?:Subtype=["\']%s["\']|<SubtypeId>\s*%s\s*</SubtypeId>).*?</ParticleEffect>'
        % (re.escape(name), re.escape(name)),
        re.I | re.S,
    )
    for src, path in sources:
        try:
            text = read_text(path)
        except OSError:
            continue
        low = text.lower()
        idx = low.find(target)
        while idx != -1:
            start = text.rfind('<ParticleEffect', 0, idx)
            end = text.find('</ParticleEffect>', idx)
            if start != -1 and end != -1:
                cand = text[start:end + len('</ParticleEffect>')]
                if pat.search(cand):
                    try:
                        cleaned = re.sub(r'\s+xsi:\w+="[^"]*"', '', cand)
                        el = ET.fromstring(cleaned)
                        if _effect_subtype(el).lower() == target:
                            return el, src, path
                    except ET.ParseError:
                        pass
            idx = low.find(target, idx + len(target))
    return None, None, None


def _suggest_effects(ctx, name):
    idx = load_effect_index(ctx)
    names = [e['name'] for e in idx]
    by_lower = {n.lower(): n for n in names}
    matches = difflib.get_close_matches(name.lower(), list(by_lower), n=5, cutoff=0.45)
    out = [by_lower[m] for m in matches]
    if not out:
        sub = [n for n in names if name.lower() in n.lower()]
        out = sub[:5]
    return out


# --- setk effect find ----------------------------------------------------------------------------

def _score_effect(eff, query_tokens):
    name_low = eff['name'].lower()
    name_words = set(_split_words(eff['name']))
    emitter_str = ' '.join(eff['emitter_names']).lower()
    emitter_words = set(_split_words(emitter_str))
    colors = set(eff['colors'])
    shapes = set(eff['shapes'])
    atlas_tokens = set()
    for a in eff['atlases']:
        parts = a.lower().split(':')
        if parts:
            atlas_tokens.add(parts[0])
            if len(parts) >= 3:
                atlas_tokens.add('%s:%s' % (parts[0], parts[2]))
                atlas_tokens.add(parts[2])
    meta = set(shapes) | {eff['size_tag']}
    if eff['loop']:
        meta.add('loop')
        meta.add('looping')
    else:
        meta.add('once')
        meta.add('oneshot')
    if eff['bright']:
        meta.add('glow')
        meta.add('bright')
    if eff['lit']:
        meta.add('lit')

    total = 0.0
    matched = 0
    full_query = '_'.join(query_tokens)
    if name_low == full_query or name_low == ' '.join(query_tokens):
        total += 40.0

    for q in query_tokens:
        s = 0.0
        if q in name_words:
            s = max(s, 13.0)
        elif q in name_low:
            s = max(s, 9.0)
        if q in emitter_words:
            s = max(s, 10.0)
        elif q in emitter_str:
            s = max(s, 6.0)
        if q in colors:
            # Boost primary color slightly over tertiary color
            rank = eff['colors'].index(q)
            s = max(s, 9.0 - rank * 1.5)
        if q in meta:
            s = max(s, 7.0)
        if q in atlas_tokens:
            s = max(s, 11.0)

        if s == 0.0:
            for syn in SYNONYMS.get(q, ()):
                if syn in name_words:
                    s = max(s, 5.5)
                elif syn in emitter_words:
                    s = max(s, 5.0)
                elif syn in colors:
                    s = max(s, 4.5)
                elif syn in meta:
                    s = max(s, 4.0)
                elif syn in name_low or syn in emitter_str:
                    s = max(s, 3.0)

        if s > 0.0:
            matched += 1
            total += s

    if matched == 0:
        return 0.0
    # Strong preference for matching more (or all) of the user's words
    if len(query_tokens) > 1:
        total += 12.0 * (matched / float(len(query_tokens)))
        if matched == len(query_tokens):
            total += 10.0
    if eff['source'] == 'mod':
        total += 0.5
    return total


def describe_effect(eff):
    """Compact human-readable description dict (looks, size, duration) for reference boards."""
    col = '/'.join(eff['colors'][:2]) if eff.get('colors') else 'neutral'
    if eff.get('bright'):
        col += ' glow'
    elif eff.get('lit'):
        col += ' lit'
    tags = ', '.join(eff['shapes'][:4]) if eff.get('shapes') else 'billboard'
    counts = '%d emitter%s' % (eff['emitters'], '' if eff['emitters'] == 1 else 's')
    if eff.get('lights'):
        counts += ', %d light%s' % (eff['lights'], '' if eff['lights'] == 1 else 's')
    looks = '%s; %s (%s)' % (col, tags, counts)
    if eff.get('loop'):
        dur = ('%gs loop' % eff['duration']) if eff.get('duration', 0) > 0 else 'loop'
    else:
        dur = ('%gs once' % eff['duration']) if eff.get('duration', 0) > 0 else ('~%gs once' % eff.get('max_life', 0))
    ext = eff.get('extent', 0)
    size = '~%gm' % (round(ext, 1) if ext < 10 else round(ext))
    if eff.get('size_tag'):
        size += ' (%s)' % eff['size_tag']
    return {'looks': looks, 'size': size, 'duration': dur}


def format_find_line(eff, query_tokens=()):
    src = 'mod*' if eff.get('overrides_game') else eff['source']
    counts = '%de' % eff['emitters'] + (' %dl' % eff['lights'] if eff['lights'] else '')
    if eff['loop']:
        dur = ('%gs loop' % eff['duration']) if eff['duration'] > 0 else 'loop'
    else:
        dur = ('%gs once' % eff['duration']) if eff['duration'] > 0 else ('~%gs once' % eff['max_life'])
    size = '~%gm' % (round(eff['extent'], 1) if eff['extent'] < 10 else round(eff['extent']))
    col = '/'.join(eff['colors'][:2]) if eff['colors'] else 'neutral'
    if eff['bright']:
        col += ' glow'
    elif eff['lit']:
        col += ' lit'
    tags = ','.join(eff['shapes'][:4]) or 'billboard'
    enames = list(eff['emitter_names'])
    if query_tokens and enames:
        qset = set(query_tokens)
        synset = {s for q in qset for s in SYNONYMS.get(q, ())}
        def _ematch(gn):
            gl = gn.lower()
            if any(q in gl for q in qset):
                return 0
            if any(s in gl for s in synset):
                return 1
            return 2
        enames.sort(key=_ematch)
    en = ', '.join(enames[:4])
    tail = ('  [%s]' % en) if en else ''
    return '%-38s %-4s %-6s %-10s %-6s %-18s %-24s%s' % (
        eff['name'], src, counts, dur, size, col, tags, tail
    )


def find_effects(ctx, query_words, limit=15, mod_only=False, game_only=False):
    """Returns ranked list of matching effect summary dicts."""
    tokens = []
    for w in query_words:
        for part in re.split(r'[\s,/]+', w.strip()):
            if part:
                tokens.append(part.lower())
    effects = load_effect_index(ctx, include_game=not mod_only, include_mod=not game_only)
    if not tokens:
        effects.sort(key=lambda e: (0 if e['source'] == 'mod' else 1, e['name'].lower()))
        return effects[:limit] if limit else effects

    scored = []
    for e in effects:
        sc = _score_effect(e, tokens)
        if sc > 0.0:
            scored.append((sc, e))
    scored.sort(key=lambda item: (-item[0], 0 if item[1]['source'] == 'mod' else 1, item[1]['name'].lower()))
    results = [e for _, e in scored]
    return results[:limit] if limit else results


def cmd_find(argv):
    limit = 15
    mod_only = False
    game_only = False
    words = []
    i = 0
    while i < len(argv):
        a = argv[i]
        if a == '--all':
            limit = 0
            i += 1
        elif a == '--mod':
            mod_only = True
            i += 1
        elif a == '--game':
            game_only = True
            i += 1
        elif a in ('--limit', '-n'):
            if i + 1 >= len(argv):
                raise Fail('missing value for %s' % a)
            try:
                limit = max(0, int(argv[i + 1]))
            except ValueError:
                raise Fail('%s must be an integer' % a)
            i += 2
        elif a.startswith('-'):
            raise Fail('unknown option %s (see setk effect help)' % a)
        else:
            words.append(a)
            i += 1

    ctx = Context()
    if not ctx.game_content and not ctx.config:
        ctx.need_game()
    all_matches = find_effects(ctx, words, limit=0, mod_only=mod_only, game_only=game_only)
    if not all_matches:
        print('no matching effects%s' % ((' for: ' + ' '.join(words)) if words else ''))
        return 0
    tokens = [part.lower() for w in words for part in re.split(r'[\s,/]+', w.strip()) if part]
    shown = all_matches[:limit] if limit else all_matches
    for e in shown:
        print(format_find_line(e, tokens))
    if limit and len(all_matches) > limit:
        print('... %d more (use --limit %d or --all)' % (len(all_matches) - limit, len(all_matches)))
    return 0


# --- setk effect show ----------------------------------------------------------------------------

def _fmt_prop_value(parsed):
    if parsed['malformed']:
        return '<malformed in .sbc>'
    kind = parsed['kind']
    val = parsed['value']
    name = parsed['name']

    if kind == 'Const':
        if name == 'Rotation reference':
            return '%d (%s)' % (val, ROT_REF_NAMES.get(val, '?'))
        if isinstance(val, bool):
            return 'true' if val else 'false'
        if isinstance(val, tuple):
            return _fmt_vec(val)
        if isinstance(val, (int, float)):
            return _fmt_num(val)
        return str(val)

    if kind == 'Animated':
        if not val:
            return '0 (empty <Keys/>)'
        if len(val) == 1 and abs(val[0][0]) < 1e-5:
            v = val[0][1]
            return _fmt_vec(v) if isinstance(v, tuple) else _fmt_num(v)
        parts = []
        for t, v in val:
            vs = _fmt_vec(v) if isinstance(v, tuple) else _fmt_num(v)
            parts.append('%ss:%s' % (_fmt_num(t), vs))
        return ' -> '.join(parts)

    # Animated2D
    def _fmt_inner(inner):
        if not inner:
            return '[] (0 keys!)'
        v0 = inner[0][1]
        if len(inner) == 4 and all(_eq_val(v, v0) for _, v in inner):
            vs = _fmt_vec(v0) if isinstance(v0, tuple) else _fmt_num(v0)
            return '%s (const)' % vs
        parts = []
        for t, v in inner:
            vs = _fmt_vec(v) if isinstance(v, tuple) else _fmt_num(v)
            parts.append('%s:%s' % (_fmt_num(t), vs))
        s = ' -> '.join(parts)
        if len(inner) != 4:
            s += '  [! %d keys; GPU expects 4]' % len(inner)
        return s

    if not val:
        return '[] (empty!)'
    if len(val) == 1 and abs(val[0][0]) < 1e-5:
        return _fmt_inner(val[0][1])
    return '; '.join('@%ss: [%s]' % (_fmt_num(ot), _fmt_inner(inner)) for ot, inner in val)


def format_effect_show(pe, source, file_path, show_disabled=False):
    """Formats a concise, readable summary of all non-default settings in `pe`."""
    lines = []
    name = _effect_subtype(pe)
    lines.append('Effect: %s (%s: %s)' % (name, source, Path(file_path).name))

    loop = (_text(pe, 'Loop') or 'false').lower() == 'true'
    dmin = _float_val(_text(pe, 'DurationMin'))
    dmax = _float_val(_text(pe, 'DurationMax'))
    dist = _float_val(_text(pe, 'DistanceMax'))
    prio = _float_val(_text(pe, 'Priority'), 1.0)
    enabled = (_text(pe, 'Enabled') or 'true').lower() != 'false'

    meta = []
    if dmax > dmin:
        meta.append('Duration=%s..%ss' % (_fmt_num(dmin), _fmt_num(dmax)))
    elif dmin > 0:
        meta.append('Duration=%ss' % _fmt_num(dmin))
    else:
        meta.append('Duration=0 (never ends by itself)')
    meta.append('Loop=%s' % ('true' if loop else 'false'))
    meta.append('DistanceMax=%sm' % _fmt_num(dist))
    if abs(prio - 1.0) > 1e-4:
        meta.append('Priority=%s' % _fmt_num(prio))
    if not enabled:
        meta.append('Enabled=false')
    lines.append('  ' + '  '.join(meta))
    lines.append('  Sprites: setk effect sprites %s' % name)

    gens_el = _child(pe, 'ParticleGenerations')
    gens = _children(gens_el, 'ParticleGeneration') if gens_el is not None else []
    for idx, g in enumerate(gens, 1):
        gname = g.get('Name') or ('Emitter_%d' % idx)
        gtype = _text(g, 'GenerationType') or 'CPU'
        props_el = _child(g, 'Properties')
        parsed_map = {}
        unknowns = []
        if props_el is not None:
            for p in _children(props_el, 'Property'):
                pn = p.get('Name') or ''
                if pn in GPU_PROPS:
                    parsed_map[pn] = parse_property(p, GPU_PROPS)
                else:
                    unknowns.append(pn)

        en_p = parsed_map.get('Enabled')
        disabled = bool(en_p and not en_p['malformed'] and en_p['value'] is False)
        tag = '' if gtype == 'GPU' else (' [%s - skipped!]' % gtype)
        if disabled:
            tag += ' [disabled]'
        lines.append('Emitter %d: %s%s' % (idx, gname, tag))
        if disabled and not show_disabled:
            lines.append('  (disabled; pass --all to inspect)')
            continue

        shown = 0
        for pname in GPU_ORDER:
            pr = parsed_map.get(pname)
            if pr is None:
                continue
            if is_default_property(pr, GPU_DEFAULTS):
                continue
            val_s = _fmt_prop_value(pr)
            note = GPU_NOTES.get(pname, '')
            lines.append('  %s = %s  # %s' % (pname, val_s, note))
            shown += 1
        for u in unknowns:
            lines.append('  %s = <unknown property; silently ignored>' % u)
            shown += 1
        if shown == 0:
            lines.append('  (all properties at defaults)')

    lights_el = _child(pe, 'ParticleLights')
    lights = _children(lights_el, 'ParticleLight') if lights_el is not None else []
    for idx, lt in enumerate(lights, 1):
        lname = lt.get('Name') or ('Light_%d' % idx)
        props_el = _child(lt, 'Properties')
        parsed_map = {}
        if props_el is not None:
            for p in _children(props_el, 'Property'):
                pn = p.get('Name') or ''
                if pn in LIGHT_PROPS:
                    parsed_map[pn] = parse_property(p, LIGHT_PROPS)
        en_p = parsed_map.get('Enabled')
        disabled = bool(en_p and not en_p['malformed'] and en_p['value'] is False)
        lines.append('Light %d: %s%s' % (idx, lname, ' [disabled]' if disabled else ''))
        if disabled and not show_disabled:
            lines.append('  (disabled; pass --all to inspect)')
            continue
        shown = 0
        for pname in LIGHT_ORDER:
            pr = parsed_map.get(pname)
            if pr is None:
                continue
            if is_default_property(pr, LIGHT_DEFAULTS):
                continue
            val_s = _fmt_prop_value(pr)
            note = LIGHT_NOTES.get(pname, '')
            lines.append('  %s = %s  # %s' % (pname, val_s, note))
            shown += 1
        if shown == 0:
            lines.append('  (all properties at defaults)')

    return '\n'.join(lines)


def cmd_show(argv):
    show_disabled = False
    name = None
    for a in argv:
        if a == '--all':
            show_disabled = True
        elif a.startswith('-'):
            raise Fail('unknown option %s (see setk effect help)' % a)
        elif name is None:
            name = a
        else:
            raise Fail('unexpected argument %s' % a)
    if not name:
        raise Fail('usage: setk effect show <effect> [--all]')
    ctx = Context()
    if not ctx.game_content and not ctx.config:
        ctx.need_game()
    pe, src, path = load_effect_element(ctx, name)
    if pe is None:
        near = _suggest_effects(ctx, name)
        hint = ' (close: %s)' % ', '.join(near) if near else ''
        raise Fail("particle effect '%s' not found%s" % (name, hint))
    print(format_effect_show(pe, src, path, show_disabled=show_disabled))
    return 0


# --- setk effect copy ----------------------------------------------------------------------------

def _xml_escape(text):
    return (text.replace('&', '&amp;').replace('<', '&lt;')
            .replace('>', '&gt;').replace('"', '&quot;'))


def _serialize_element(el, indent='          '):
    """Cleanly formats an XML element subtree with consistent indentation."""
    def _rec(node, pad):
        tag = _local(node.tag)
        attrs = ''.join(' %s="%s"' % (k, _xml_escape(v)) for k, v in node.attrib.items() if '}' not in k)
        children = list(node)
        text = (node.text or '').strip()
        if not children:
            if text:
                return '%s<%s%s>%s</%s>' % (pad, tag, attrs, _xml_escape(text), tag)
            return '%s<%s%s />' % (pad, tag, attrs)
        # Compact single-line vector or simple key
        if tag in ('ValueVector3', 'ValueVector4') and all(not list(c) for c in children):
            inner = ''.join('<%s>%s</%s>' % (_local(c.tag), _xml_escape((c.text or '').strip()), _local(c.tag)) for c in children)
            return '%s<%s%s>%s</%s>' % (pad, tag, attrs, inner, tag)
        if tag == 'Key' and len(children) == 2 and all(_local(c.tag) != 'Value2D' for c in children):
            inner = ''.join(_rec(c, '').strip() for c in children)
            return '%s<%s%s>%s</%s>' % (pad, tag, attrs, inner, tag)
        if tag == 'Property' and len(children) == 1 and _local(children[0].tag) != 'Keys':
            inner = _rec(children[0], '').strip()
            return '%s<%s%s>%s</%s>' % (pad, tag, attrs, inner, tag)
        body = '\n'.join(_rec(c, pad + '  ') for c in children)
        return '%s<%s%s>\n%s\n%s</%s>' % (pad, tag, attrs, body, pad, tag)

    return _rec(el, indent)


def trim_effect_xml(pe, new_name):
    """Builds a trimmed, well-formed .sbc string for `pe` renamed to `new_name`.
    Preserves exact playback behavior while dropping default and unused properties.
    Returns (xml_text, stats_dict)."""
    lines = [
        '<?xml version="1.0" encoding="utf-8"?>',
        '<Definitions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">',
        '  <ParticleEffects>',
        '    <ParticleEffect>',
        '      <Id Type="MyObjectBuilder_ParticleEffect" Subtype="%s" />' % _xml_escape(new_name),
    ]

    loop = (_text(pe, 'Loop') or 'false').lower() == 'true'
    dmin = _float_val(_text(pe, 'DurationMin'))
    dmax = _float_val(_text(pe, 'DurationMax'))
    dist = _float_val(_text(pe, 'DistanceMax'))
    prio = _float_val(_text(pe, 'Priority'), 1.0)
    enabled = (_text(pe, 'Enabled') or 'true').lower() != 'false'

    if loop:
        lines.append('      <Loop>true</Loop>')
    if abs(dmin) > 1e-6:
        lines.append('      <DurationMin>%s</DurationMin>' % _fmt_num(dmin))
    if abs(dmax) > 1e-6:
        lines.append('      <DurationMax>%s</DurationMax>' % _fmt_num(dmax))
    # DistanceMax defaults to 0 in XML, so ALWAYS write it
    lines.append('      <DistanceMax>%s</DistanceMax>' % _fmt_num(dist))
    if abs(prio - 1.0) > 1e-4:
        lines.append('      <Priority>%s</Priority>' % _fmt_num(prio))
    if not enabled:
        lines.append('      <Enabled>false</Enabled>')

    total_props = 0
    kept_props = 0
    kept_gens = 0
    kept_lights = 0

    gens_el = _child(pe, 'ParticleGenerations')
    gens = _children(gens_el, 'ParticleGeneration') if gens_el is not None else []
    if gens:
        lines.append('      <ParticleGenerations>')
        for g in gens:
            gname = g.get('Name') or 'Emitter'
            gtype = _text(g, 'GenerationType') or 'CPU'
            props_el = _child(g, 'Properties')
            props = _children(props_el, 'Property') if props_el is not None else []
            kept_els = []
            for p in props:
                total_props += 1
                pname = p.get('Name') or ''
                if pname in UNUSED_GPU_PROPS:
                    continue
                if pname in GPU_PROPS:
                    pr = parse_property(p, GPU_PROPS)
                    if is_default_property(pr, GPU_DEFAULTS):
                        continue
                kept_els.append(p)
            kept_props += len(kept_els)
            kept_gens += 1
            lines.append('        <ParticleGeneration Name="%s">' % _xml_escape(gname))
            lines.append('          <GenerationType>%s</GenerationType>' % _xml_escape(gtype))
            if kept_els:
                lines.append('          <Properties>')
                for p in kept_els:
                    lines.append(_serialize_element(p, '            '))
                lines.append('          </Properties>')
            else:
                lines.append('          <Properties />')
            lines.append('        </ParticleGeneration>')
        lines.append('      </ParticleGenerations>')

    lights_el = _child(pe, 'ParticleLights')
    lights = _children(lights_el, 'ParticleLight') if lights_el is not None else []
    if lights:
        lines.append('      <ParticleLights>')
        for lt in lights:
            lname = lt.get('Name') or 'Light'
            props_el = _child(lt, 'Properties')
            props = _children(props_el, 'Property') if props_el is not None else []
            kept_els = []
            for p in props:
                total_props += 1
                pname = p.get('Name') or ''
                if pname in LIGHT_PROPS:
                    pr = parse_property(p, LIGHT_PROPS)
                    if is_default_property(pr, LIGHT_DEFAULTS):
                        continue
                kept_els.append(p)
            kept_props += len(kept_els)
            kept_lights += 1
            lines.append('        <ParticleLight Name="%s">' % _xml_escape(lname))
            if kept_els:
                lines.append('          <Properties>')
                for p in kept_els:
                    lines.append(_serialize_element(p, '            '))
                lines.append('          </Properties>')
            else:
                lines.append('          <Properties />')
            lines.append('        </ParticleLight>')
        lines.append('      </ParticleLights>')

    lines.extend([
        '    </ParticleEffect>',
        '  </ParticleEffects>',
        '</Definitions>',
        '',
    ])
    return '\n'.join(lines), {
        'emitters': kept_gens,
        'lights': kept_lights,
        'total_props': total_props,
        'kept_props': kept_props,
    }


def lint_effect_xml(xml_text, rel_name, content_dir, game_content):
    """Runs lint_particles on a single serialized effect XML string. Returns (errors, warnings)."""
    root = ET.fromstring(xml_text)
    errs, warns = [], []
    lint_particles(
        [(rel_name, root)],
        str(content_dir),
        str(game_content) if game_content else None,
        CaseInsensitiveFs(),
        [],
        lambda w, m: errs.append(m),
        lambda w, m: warns.append(m),
    )
    return errs, warns


def copy_effect(ctx, src_name, new_name, out_path=None):
    """Copies and trims `src_name` into the mod's Data folder as `new_name`.
    Refuses to overwrite any file or reuse a game/mod effect name.
    Returns (dest_path, stats, lint_errors, lint_warnings)."""
    if not new_name or not re.fullmatch(r'[A-Za-z0-9_.-]+', new_name):
        raise Fail("invalid new effect name '%s' (use letters, digits, _, -, .)" % new_name)

    # Never reuse a name the game has (replaces the vanilla effect for every player)
    game_effects = _index_game_effects(ctx.game_content) if ctx.game_content else []
    game_names = {e['name'].lower(): e['name'] for e in game_effects}
    if new_name.lower() in game_names:
        raise Fail("'%s' is already a game effect (reusing it would replace '%s' for every player) — pick a unique name for your mod"
                   % (new_name, game_names[new_name.lower()]))

    # Never duplicate an existing mod effect
    mod_effects = _index_mod_effects(ctx)
    mod_names = {e['name'].lower(): e for e in mod_effects}
    if new_name.lower() in mod_names:
        raise Fail("'%s' already exists in the mod (%s) — pick a new name" % (new_name, mod_names[new_name.lower()]['file']))

    pe, src, _ = load_effect_element(ctx, src_name)
    if pe is None:
        near = _suggest_effects(ctx, src_name)
        hint = ' (close: %s)' % ', '.join(near) if near else ''
        raise Fail("particle effect '%s' not found%s" % (src_name, hint))

    _, content = ctx.scripts_and_content()
    if out_path:
        dest = Path(out_path)
    else:
        dest = inside(content, 'Data') / ('Particles_%s.sbc' % new_name)

    if dest.exists():
        raise Fail('refusing to overwrite existing file: %s' % dest)

    xml_text, stats = trim_effect_xml(pe, new_name)
    write_text(dest, xml_text)

    try:
        rel = os.path.relpath(str(dest), str(content))
    except ValueError:
        rel = dest.name
    errs, warns = lint_effect_xml(xml_text, rel, content, ctx.game_content)
    return dest, stats, errs, warns


def cmd_copy(argv):
    out_path = None
    root = None
    pos = []
    i = 0
    while i < len(argv):
        a = argv[i]
        if a in ('--out', '--root'):
            if i + 1 >= len(argv):
                raise Fail('missing value for %s' % a)
            if a == '--out':
                out_path = argv[i + 1]
            else:
                root = argv[i + 1]
            i += 2
        elif a.startswith('-'):
            raise Fail('unknown option %s (see setk effect help)' % a)
        else:
            pos.append(a)
            i += 1
    if len(pos) != 2:
        raise Fail('usage: setk effect copy <effect> <new name> [--out <file.sbc>] [--root <mod root>]')

    ctx = Context(root)
    if not root:
        ctx.need_mod()
    src_name, new_name = pos
    dest, stats, errs, warns = copy_effect(ctx, src_name, new_name, out_path=out_path)
    print('copied %s -> %s (%d emitters, %d lights; trimmed %d -> %d properties)' % (
        src_name, dest, stats['emitters'], stats['lights'], stats['total_props'], stats['kept_props']))
    if errs:
        print("original '%s' has %d lint error%s:" % (src_name, len(errs), '' if len(errs) == 1 else 's'))
        for e in errs:
            print('  ERROR ' + e)
    if warns:
        print("original '%s' has %d lint warning%s (run setk lint for details)" % (
            src_name, len(warns), '' if len(warns) == 1 else 's'))
    return 0
