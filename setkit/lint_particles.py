"""Particle effect (.sbc, ParticleEffect) lint rules for setk lint."""
import difflib
import os
import struct
import xml.etree.ElementTree as ET
from pathlib import Path

from .common import inside

# Exact 55 GPU generation properties from VRage.Render.Particles.MyParticleGPUGenerationData.Start
# name -> (kind, xml_type)
GPU_PROPS = {
    'Array size': ('Const', 'Vector3'),
    'Array offset': ('Const', 'Int'),
    'Array modulo': ('Const', 'Int'),
    'Color': ('Animated2D', 'Vector4'),
    'Color intensity': ('Animated2D', 'Float'),
    'Hue var': ('Const', 'Float'),
    'Bounciness': ('Const', 'Float'),
    'Rotation velocity collision multiplier': ('Const', 'Float'),
    'Distance scaling factor': ('Const', 'Float'),
    'Collision count to kill particle': ('Const', 'Int'),
    'Emitter size': ('Animated', 'Vector3'),
    'Emitter inner size': ('Animated', 'Float'),
    'Offset': ('Const', 'Vector3'),
    'Direction': ('Const', 'Vector3'),
    'Velocity': ('Animated', 'Float'),
    'Velocity var': ('Animated', 'Float'),
    'Direction inner cone': ('Animated', 'Float'),
    'Direction cone': ('Animated', 'Float'),
    'Acceleration': ('Const', 'Vector3'),
    'Acceleration factor [m/s^2]': ('Animated2D', 'Float'),
    'Rotation velocity': ('Const', 'Float'),
    'Rotation velocity var': ('Const', 'Float'),
    'Rotation enabled': ('Const', 'Bool'),
    'Radius': ('Animated2D', 'Float'),
    'Radius var': ('Const', 'Float'),
    'Life': ('Const', 'Float'),
    'Life var': ('Const', 'Float'),
    'Soft particle distance scale': ('Const', 'Float'),
    'Streak multiplier': ('Const', 'Float'),
    'Animation frame time': ('Const', 'Float'),
    'Enabled': ('Const', 'Bool'),
    'Particles per second': ('Animated', 'Float'),
    'Particles per frame': ('Animated', 'Float'),
    'Material': ('Const', 'MyTransparentMaterial'),
    'OIT weight factor': ('Const', 'Float'),
    'Target coverage': ('Const', 'Float'),
    'Streaks': ('Const', 'Bool'),
    'Collide': ('Const', 'Bool'),
    'Use Emissivity Channel': ('Const', 'Bool'),
    'Use Alpha Anisotropy': ('Const', 'Bool'),
    'SleepState': ('Const', 'Bool'),
    'Light': ('Const', 'Bool'),
    'VolumetricLight': ('Const', 'Bool'),
    'Gravity': ('Const', 'Float'),
    'Motion inheritance': ('Const', 'Float'),
    'Rotation reference': ('Const', 'Int'),
    'Angle': ('Const', 'Vector3'),
    'Angle var': ('Const', 'Vector3'),
    'Thickness': ('Animated2D', 'Float'),
    'Camera bias': ('Const', 'Float'),
    'Emissivity': ('Animated2D', 'Float'),
    'Shadow alpha multiplier': ('Const', 'Float'),
    'Ambient light factor': ('Const', 'Float'),
    'Motion interpolation': ('Const', 'Bool'),
    'Camera Soft Radius': ('Const', 'Float'),
}

# Exact 12 light properties from VRage.Render.Particles.MyParticleLightData.Start
LIGHT_PROPS = {
    'Position': ('Animated', 'Vector3'),
    'Position var': ('Animated', 'Vector3'),
    'Color': ('Animated', 'Vector4'),
    'Color var': ('Animated', 'Float'),
    'Range': ('Animated', 'Float'),
    'Range var': ('Animated', 'Float'),
    'Intensity': ('Animated', 'Float'),
    'Intensity var': ('Animated', 'Float'),
    'Gravity Displacement': ('Const', 'Float'),
    'Falloff': ('Const', 'Float'),
    'Variance Timeout': ('Const', 'Float'),
    'Enabled': ('Const', 'Bool'),
}

# MyConstPropertyEnum is serialized as Type="Int" in vanilla and Type="Enum" by ParticleEditor
ENUM_PROPS = {'Rotation reference'}

VALUE_TAGS = {
    'Float': 'ValueFloat',
    'Int': 'ValueInt',
    'Enum': 'ValueInt',
    'Bool': 'ValueBool',
    'Vector3': 'ValueVector3',
    'Vector4': 'ValueVector4',
    'MyTransparentMaterial': 'ValueString',
}

# Game particle atlas DDS header: (width, height, mipmaps, fourcc, dxgi_format)
DEFAULT_ATLAS_SPEC = (8192, 8192, 14, b'DX10', 99)
# The game loads a non-sRGB texture as its sRGB twin (MyResourceUtils.MakeSrgb): BC7_UNORM -> BC7_UNORM_SRGB
SRGB_TWIN = {98: 99}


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


def _float(el, name, default=None):
    t = _text(el, name)
    if t is None or t == '':
        return default
    try:
        return float(t)
    except ValueError:
        return default


def _vec3(el):
    return (_float(el, 'X', 0.0), _float(el, 'Y', 0.0), _float(el, 'Z', 0.0))


def _vec4(el):
    return (_float(el, 'X', 0.0), _float(el, 'Y', 0.0), _float(el, 'Z', 0.0), _float(el, 'W', 0.0))


def _fmt_num(x):
    return '%g' % x


def _closest_prop(name, valid):
    by_lower = {k.lower(): k for k in valid}
    ci = by_lower.get(name.lower())
    if ci:
        return ci
    matches = difflib.get_close_matches(name, list(valid), n=1, cutoff=0.6)
    if matches:
        return matches[0]
    matches = difflib.get_close_matches(name.lower(), list(by_lower), n=1, cutoff=0.6)
    return by_lower[matches[0]] if matches else None


def _dds_header(path):
    """Read (width, height, mipmaps, fourcc, dxgi_format) from a DDS file header, or None on error."""
    try:
        with open(path, 'rb') as f:
            b = f.read(148)
    except OSError:
        return None
    if len(b) < 128 or b[:4] != b'DDS ':
        return 'not-dds'
    h, w = struct.unpack_from('<II', b, 12)
    mips = struct.unpack_from('<I', b, 28)[0]
    fourcc = b[84:88]
    dxgi = struct.unpack_from('<I', b, 128)[0] if fourcc == b'DX10' and len(b) >= 148 else None
    return (w, h, mips, fourcc, dxgi)


def _as_loaded(info):
    """The DDS header as the game sees it once loaded: non-sRGB formats become their sRGB twin."""
    if not isinstance(info, tuple):
        return info
    w, h, mips, fourcc, dxgi = info
    return (w, h, mips, fourcc, SRGB_TWIN.get(dxgi, dxgi))


def _describe_dds(info):
    if info == 'not-dds':
        return 'not a valid DDS file'
    w, h, mips, fourcc, dxgi = info
    if fourcc == b'DX10' and dxgi is not None:
        fmt = 'BC7_UNORM_SRGB (DXGI 99)' if dxgi == 99 else 'DXGI %d' % dxgi
    else:
        fmt = fourcc.decode('ascii', 'replace').strip('\x00') or 'uncompressed'
    return '%dx%d, %s, %d mips' % (w, h, fmt, mips)


def _collect_transparent_materials(roots, mod_trees):
    """Map TransparentMaterial subtype -> (texture_path, origin_root_or_None)."""
    mats = {}

    def add_tree(root_el, base_dir):
        for child in root_el:
            if _local(child.tag) != 'TransparentMaterials':
                continue
            for tm in _children(child, 'TransparentMaterial'):
                ident = _child(tm, 'Id')
                if ident is None:
                    continue
                sub = (ident.get('Subtype') or _text(ident, 'SubtypeId') or '').strip()
                tex = _text(tm, 'Texture') or ''
                if sub:
                    mats[sub] = (tex, base_dir)

    for base_dir in roots:
        data = inside(Path(base_dir), 'Data')
        if not data.is_dir():
            continue
        for dirpath, _, filenames in os.walk(str(data)):
            for fn in sorted(filenames):
                if not fn.lower().endswith('.sbc'):
                    continue
                p = os.path.join(dirpath, fn)
                try:
                    with open(p, 'rb') as f:
                        if b'<TransparentMaterial' not in f.read():
                            continue
                    add_tree(ET.parse(p).getroot(), base_dir)
                except (ET.ParseError, OSError):
                    continue

    for _, root_el, base_dir in mod_trees:
        add_tree(root_el, base_dir)
    return mats


def _particle_effects(root):
    for child in root:
        if _local(child.tag) == 'ParticleEffects':
            for pe in _children(child, 'ParticleEffect'):
                yield pe


def _effect_name(pe):
    ident = _child(pe, 'Id')
    if ident is None:
        return '?'
    return (ident.get('Subtype') or _text(ident, 'SubtypeId') or '?').strip()


def _lint_property_structure(rel, prefix, prop, schema, error, warn):
    """Validate property Name, Type, Const/Animated/Animated2D structure, Value tags, and 2D curves.
    Returns (pname, exp_kind) or (None, None) if unknown/malformed."""
    pname = prop.get('Name') or ''
    if pname not in schema:
        near = _closest_prop(pname, schema)
        fix = "write '%s'" % near if near else 'check exact spelling and case'
        error(rel, "%s: unknown property '%s'; silently ignored and default kept — %s" % (prefix, pname, fix))
        return None, None

    exp_kind, exp_type = schema[pname]
    ptype = prop.get('Type') or ''
    valid_types = (exp_type, 'Enum') if pname in ENUM_PROPS else (exp_type,)
    val_tag = VALUE_TAGS[exp_type]
    keys_el = _child(prop, 'Keys')

    if exp_kind == 'Const':
        if keys_el is not None:
            error(rel, '%s/%s: Const property has <Keys>; silently ignored and default kept — write AnimationType="Const" with <%s>'
                  % (prefix, pname, val_tag))
            return pname, exp_kind
        if ptype not in valid_types:
            got = "Type='%s'" % ptype if ptype else 'missing Type'
            error(rel, '%s/%s: %s (expected "%s"); throws InvalidCastException and skips loading the mod — write Type="%s"'
                  % (prefix, pname, got, exp_type, exp_type))
            return pname, exp_kind
        if _child(prop, val_tag) is None:
            error(rel, '%s/%s: missing <%s>; the game reads the type default — write <%s>'
                  % (prefix, pname, val_tag, val_tag))
        return pname, exp_kind

    if exp_kind == 'Animated':
        if keys_el is None:
            error(rel, '%s/%s: written without <Keys>; the game reads 0 — use AnimationType="Animated" with <Keys><Key><Time>0</Time><%s>...</Key></Keys>'
                  % (prefix, pname, val_tag))
            return pname, exp_kind
        if ptype not in valid_types:
            got = "Type='%s'" % ptype if ptype else 'missing Type'
            error(rel, '%s/%s: %s (expected "%s"); throws InvalidCastException and skips loading the mod — write Type="%s"'
                  % (prefix, pname, got, exp_type, exp_type))
            return pname, exp_kind
        for key in _children(keys_el, 'Key'):
            if _child(key, val_tag) is None:
                error(rel, '%s/%s: <Key> is missing <%s>; the game reads 0 — write <%s>'
                      % (prefix, pname, val_tag, val_tag))
                break
        return pname, exp_kind

    # Animated2D
    if keys_el is None:
        error(rel, '%s/%s: written without <Keys>; silently ignored and default kept — use AnimationType="Animated2D" with <Keys><Key><Time>0</Time><Value2D><Keys>...</Keys></Value2D></Key></Keys>'
              % (prefix, pname))
        return pname, exp_kind
    if ptype not in valid_types:
        got = "Type='%s'" % ptype if ptype else 'missing Type'
        error(rel, '%s/%s: %s (expected "%s"); throws InvalidCastException and skips loading the mod — write Type="%s"'
              % (prefix, pname, got, exp_type, exp_type))
        return pname, exp_kind

    outer_keys = _children(keys_el, 'Key')
    if not outer_keys:
        error(rel, '%s/%s: <Keys> is empty; GPU curve reads all 0s — add a <Key> with <Value2D> containing 4 inner keys'
              % (prefix, pname))
        return pname, exp_kind

    reported_curve_issue = False
    reported_unsorted = False
    reported_val_tag = False
    for ok in outer_keys:
        v2d = _child(ok, 'Value2D')
        if v2d is None:
            error(rel, '%s/%s: <Key> is missing <Value2D>; throws NullReferenceException and skips loading the mod — wrap the 4 inner keys in <Value2D><Keys>...</Keys></Value2D>'
                  % (prefix, pname))
            return pname, exp_kind
        iks_el = _child(v2d, 'Keys')
        iks = _children(iks_el, 'Key') if iks_el is not None else []
        n = len(iks)
        if not reported_curve_issue:
            if n <= 2:
                what = 'invisible or collapses to 0' if n < 2 else 'slots 3-4 become 0 so the curve collapses'
                error(rel, '%s/%s: curve has %d inner key%s; GPU reads 4 slots (%s) — write 4 keys from Time 0 to 1'
                      % (prefix, pname, n, '' if n == 1 else 's', what))
                reported_curve_issue = True
            elif n == 3:
                warn(rel, '%s/%s: curve has 3 inner keys; GPU pads the 4th slot with 0 — add a 4th key at Time 1'
                     % (prefix, pname))
                reported_curve_issue = True
            elif n > 4:
                warn(rel, '%s/%s: curve has %d inner keys; GPU only reads the first 4 and ignores the rest — reduce to 4 keys'
                     % (prefix, pname, n))
                reported_curve_issue = True
        times = [_float(k, 'Time', 0.0) for k in iks]
        if not reported_unsorted and times != sorted(times):
            warn(rel, '%s/%s: inner curve keys are not in time order; GPU interpolates them in file order — sort keys by Time from 0 to 1'
                 % (prefix, pname))
            reported_unsorted = True
        if not reported_val_tag:
            for k in iks:
                if _child(k, val_tag) is None:
                    error(rel, '%s/%s: inner <Key> is missing <%s>; the game reads 0 — write <%s>'
                          % (prefix, pname, val_tag, val_tag))
                    reported_val_tag = True
                    break
    return pname, exp_kind


def lint_particles(trees, content, game_content, fs, dep_roots, error, warn):
    """Check ParticleEffect definitions for silent mistakes that make effects invisible or wrong."""
    # Only scan TransparentMaterials when the mod actually defines particle effects.
    effect_trees = []
    for rel, root in trees:
        effects = list(_particle_effects(root))
        if effects:
            effect_trees.append((rel, effects))
    if not effect_trees:
        return

    mat_roots = ([game_content] if game_content else []) + list(dep_roots)
    materials = _collect_transparent_materials(mat_roots, [(rel, root, content) for rel, root in trees])
    atlas_spec = DEFAULT_ATLAS_SPEC
    if game_content:
        atlas_tex = materials.get('Atlas_D_01', ('', None))[0]
        atlas_path = fs.find(game_content, atlas_tex) if atlas_tex else None
        if atlas_path:
            hdr = _dds_header(atlas_path)
            if isinstance(hdr, tuple):
                atlas_spec = hdr

    checked_mats = set()

    for rel, effects in effect_trees:
        for pe in effects:
            ename = _effect_name(pe)
            enabled_txt = _text(pe, 'Enabled')
            if enabled_txt is not None and enabled_txt.lower() == 'false':
                continue

            dm_el = _child(pe, 'DistanceMax')
            if dm_el is None:
                error(rel, '%s: missing <DistanceMax>; defaults to 0 so emitters stop on frame 1 (invisible) — add e.g. <DistanceMax>500</DistanceMax>' % ename)
            else:
                dm = _float(pe, 'DistanceMax', 0.0)
                if dm <= 0:
                    error(rel, '%s: DistanceMax is %s; emitters stop beyond it (invisible) — set <DistanceMax> to a positive distance in metres'
                          % (ename, _fmt_num(dm)))

            gens_el = _child(pe, 'ParticleGenerations')
            if gens_el is not None:
                for gen in _children(gens_el, 'ParticleGeneration'):
                    gname = gen.get('Name') or '?'
                    prefix = '%s/%s' % (ename, gname)
                    gtype = _text(gen, 'GenerationType')
                    if gtype is None:
                        error(rel, '%s: missing <GenerationType>; defaults to unsupported CPU and is skipped — add <GenerationType>GPU</GenerationType>' % prefix)
                        continue
                    if gtype != 'GPU':
                        error(rel, "%s: GenerationType '%s' is skipped (case-sensitive; CPU particles are not supported) — write <GenerationType>GPU</GenerationType>"
                              % (prefix, gtype))
                        continue

                    props_el = _child(gen, 'Properties')
                    if props_el is None:
                        continue

                    gen_enabled = True
                    direction = None
                    cone_max = 0.0
                    array_size = (16, 16)
                    array_offset = 137
                    array_modulo = 1
                    anim_frame_time = 1.0
                    life = 1.0
                    radius_var = 0.0
                    streaks = False
                    rot_ref = 0
                    pps_max = 1000.0
                    ppf_max = 0.0
                    bad_alpha_fade = False
                    mat_name = None

                    for prop in _children(props_el, 'Property'):
                        pname, _ = _lint_property_structure(rel, prefix, prop, GPU_PROPS, error, warn)
                        if pname is None:
                            continue

                        if pname == 'Enabled':
                            if (_text(prop, 'ValueBool') or '').lower() == 'false':
                                gen_enabled = False
                        elif pname == 'Direction':
                            v3 = _child(prop, 'ValueVector3')
                            if v3 is not None:
                                direction = _vec3(v3)
                        elif pname == 'Direction cone':
                            ks = _child(prop, 'Keys')
                            if ks is not None:
                                vals = [_float(k, 'ValueFloat', 0.0) for k in _children(ks, 'Key')]
                                cone_max = max(vals) if vals else 0.0
                        elif pname == 'Array size':
                            v3 = _child(prop, 'ValueVector3')
                            if v3 is not None:
                                x, y, _ = _vec3(v3)
                                array_size = (int(x), int(y))
                        elif pname == 'Array offset':
                            v = _float(prop, 'ValueInt')
                            if v is not None:
                                array_offset = int(v)
                        elif pname == 'Array modulo':
                            v = _float(prop, 'ValueInt')
                            if v is not None:
                                array_modulo = int(v)
                        elif pname == 'Animation frame time':
                            v = _float(prop, 'ValueFloat')
                            if v is not None:
                                anim_frame_time = v
                        elif pname == 'Life':
                            v = _float(prop, 'ValueFloat')
                            if v is not None:
                                life = v
                        elif pname == 'Radius var':
                            v = _float(prop, 'ValueFloat')
                            if v is not None:
                                radius_var = v
                        elif pname == 'Streaks':
                            streaks = (_text(prop, 'ValueBool') or '').lower() == 'true'
                        elif pname == 'Rotation reference':
                            v = _float(prop, 'ValueInt')
                            if v is not None:
                                rot_ref = int(v)
                        elif pname == 'Particles per second':
                            ks = _child(prop, 'Keys')
                            if ks is not None:
                                vals = [_float(k, 'ValueFloat', 0.0) for k in _children(ks, 'Key')]
                                pps_max = max(vals) if vals else 0.0
                        elif pname == 'Particles per frame':
                            ks = _child(prop, 'Keys')
                            if ks is not None:
                                vals = [_float(k, 'ValueFloat', 0.0) for k in _children(ks, 'Key')]
                                ppf_max = max(vals) if vals else 0.0
                        elif pname == 'Material':
                            mat_name = _text(prop, 'ValueString')
                        elif pname == 'Color':
                            ks = _child(prop, 'Keys')
                            if ks is not None:
                                for ok in _children(ks, 'Key'):
                                    v2d = _child(ok, 'Value2D')
                                    iks_el = _child(v2d, 'Keys') if v2d is not None else None
                                    if iks_el is None:
                                        continue
                                    for ik in _children(iks_el, 'Key'):
                                        v4 = _child(ik, 'ValueVector4')
                                        if v4 is not None:
                                            r, g, b, a = _vec4(v4)
                                            if a <= 0.001 and max(r, g, b) > 0.05:
                                                bad_alpha_fade = True

                    if not gen_enabled:
                        continue

                    if direction is not None:
                        dx, dy, dz = direction
                        if dx == 0 and dy == 0 and dz == 0:
                            error(rel, '%s/Direction: (0,0,0) normalizes to NaN on GPU so particles vanish — set a non-zero axis such as (0,0,-1)' % prefix)
                        elif dz != 0 and (dx != 0 or dy != 0) and cone_max < 359.0:
                            warn(rel, '%s/Direction: diagonal (%s,%s,%s) flips Z in Emit.hlsl (shoots toward (%s,%s,%s)) — negate Z or use an axis-aligned Direction'
                                 % (prefix, _fmt_num(dx), _fmt_num(dy), _fmt_num(dz), _fmt_num(dx), _fmt_num(dy), _fmt_num(-dz)))

                    ax, ay = array_size
                    if ax < 1 or ay < 1 or ax > 63 or ay > 63:
                        error(rel, '%s/Array size: (%d,%d) is out of 1..63 (6-bit GPU atlas grid) — set X and Y between 1 and 63' % (prefix, ax, ay))
                    if array_offset < 0 or array_offset > 4095:
                        error(rel, '%s/Array offset: %d is out of 0..4095 (12-bit GPU atlas index) — set between 0 and 4095' % (prefix, array_offset))
                    elif 1 <= ax <= 63 and 1 <= ay <= 63 and array_offset >= ax * ay:
                        error(rel, '%s/Array offset: %d is outside the %dx%d atlas grid (%d cells) — set Array offset below %d'
                              % (prefix, array_offset, ax, ay, ax * ay, ax * ay))
                    if array_modulo < 0:
                        error(rel, '%s/Array modulo: %d is negative — set to 1 for a still cell or the frame count' % (prefix, array_modulo))
                    if array_modulo > 1 and anim_frame_time <= 0:
                        error(rel, '%s/Animation frame time: %s divides by zero in animated UV lookup — set to a positive time in seconds'
                              % (prefix, _fmt_num(anim_frame_time)))

                    if life <= 0:
                        error(rel, '%s/Life: %s kills particles on birth (invisible) — set <ValueFloat> to a positive duration in seconds'
                              % (prefix, _fmt_num(life)))

                    if radius_var <= -1.0:
                        error(rel, '%s/Radius var: %s makes radius*(1+var) <= 0 (invisible) — set Radius var to 0 and adjust Radius'
                              % (prefix, _fmt_num(radius_var)))
                    elif abs(radius_var) > 1e-6:
                        warn(rel, '%s/Radius var: %s is not random variation (scales every particle uniformly by %sx) — fold into Radius and set Radius var to 0'
                             % (prefix, _fmt_num(radius_var), _fmt_num(1.0 + radius_var)))

                    if bad_alpha_fade:
                        warn(rel, '%s/Color: key has alpha 0 with non-zero RGB (premultiplied color stays bright and pops out) — fade RGB to (0,0,0,0) with alpha' % prefix)

                    if streaks and rot_ref != 0:
                        warn(rel, '%s/Streaks: ignored when Rotation reference is %d (only works with 0 Camera) — set Rotation reference to 0 or Streaks to false'
                             % (prefix, rot_ref))

                    if pps_max <= 0 and ppf_max <= 0:
                        warn(rel, '%s: emits 0 particles (Particles per second and Particles per frame are both 0) — set a positive rate/burst or disable the generation' % prefix)

                    if mat_name:
                        _lint_material(rel, prefix, mat_name, materials, atlas_spec, content, game_content, dep_roots, fs, checked_mats, error, warn)

            lights_el = _child(pe, 'ParticleLights')
            if lights_el is not None:
                for lt in _children(lights_el, 'ParticleLight'):
                    lname = lt.get('Name') or '?'
                    prefix = '%s/%s' % (ename, lname)
                    props_el = _child(lt, 'Properties')
                    if props_el is None:
                        continue
                    for prop in _children(props_el, 'Property'):
                        _lint_property_structure(rel, prefix, prop, LIGHT_PROPS, error, warn)


def _lint_material(rel, prefix, mat_name, materials, atlas_spec, content, game_content, dep_roots, fs, checked_mats, error, warn):
    if mat_name not in materials:
        if game_content:
            error(rel, "%s/Material: unknown TransparentMaterial '%s'; falls back to FAKE.dds (solid magenta placeholder) — use a game atlas (e.g. Atlas_D_01) or declare it in TransparentMaterials"
                  % (prefix, mat_name))
        return

    tex, origin = materials[mat_name]
    if not tex:
        error(rel, "%s/Material: TransparentMaterial '%s' has no <Texture>; crashes the particle renderer — set <Texture> to an atlas .dds"
              % (prefix, mat_name))
        return

    # Report each material's texture format problem once per file+material
    key = (rel, mat_name)
    if key in checked_mats:
        return
    checked_mats.add(key)

    if origin == content and tex.lower().endswith('.dds') and not tex.endswith('.dds'):
        warn(rel, "%s/Material: '%s' texture %s has uppercase extension; the game expects lower-case .dds — rename extension to .dds"
             % (prefix, mat_name, tex))

    found = fs.find(content, tex)
    if not found:
        for dep in dep_roots:
            found = fs.find(dep, tex)
            if found:
                break
    if not found and game_content:
        found = fs.find(game_content, tex)
    if not found:
        return  # missing file is already reported by lint_definitions

    hdr = _dds_header(found)
    if hdr is not None and _as_loaded(hdr) != _as_loaded(atlas_spec):
        error(rel, "%s/Material: '%s' texture %s is %s, not %s; renders solid magenta placeholder — use a game atlas (Atlas_D_01..G_01) or export matching the atlas format"
              % (prefix, mat_name, tex, _describe_dds(hdr), _describe_dds(atlas_spec)))
