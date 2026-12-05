"""Pure standard-library generator for Space Engineers SHIELD distortion assets (.mwm, .dds, .sbc)."""
import io
import math
import os
import random
import struct
from pathlib import Path

from .common import Context, Fail, write_text

SHAPES = ('ring', 'disc', 'sphere', 'shards', 'spiral')
PATTERNS = ('flat', 'ripple', 'swirl', 'cracks', 'haze')


# ---------- DDS writer (DX10 R8G8B8A8_UNORM + 2x2 box-filter mipmaps) ----------

def _downsample_rgba(w, h, data):
    nw, nh = max(1, w // 2), max(1, h // 2)
    out = bytearray(nw * nh * 4)
    for y in range(nh):
        y0 = y * 2
        y1 = min(h - 1, y0 + 1)
        for x in range(nw):
            x0 = x * 2
            x1 = min(w - 1, x0 + 1)
            i00 = (y0 * w + x0) * 4
            i10 = (y0 * w + x1) * 4
            i01 = (y1 * w + x0) * 4
            i11 = (y1 * w + x1) * 4
            dst = (y * nw + x) * 4
            out[dst] = (data[i00] + data[i10] + data[i01] + data[i11]) >> 2
            out[dst + 1] = (data[i00 + 1] + data[i10 + 1] + data[i01 + 1] + data[i11 + 1]) >> 2
            out[dst + 2] = (data[i00 + 2] + data[i10 + 2] + data[i01 + 2] + data[i11 + 2]) >> 2
            out[dst + 3] = (data[i00 + 3] + data[i10 + 3] + data[i01 + 3] + data[i11 + 3]) >> 2
    return nw, nh, out


def write_dds_rgba(path, w, h, rgba):
    """Writes a power-of-two RGBA8 bytearray as a mipmapped DX10 DDS texture."""
    if w < 1 or h < 1 or (w & (w - 1)) or (h & (h - 1)):
        raise Fail('texture size must be a power of two, got %dx%d' % (w, h))
    if len(rgba) != w * h * 4:
        raise Fail('expected %d RGBA bytes, got %d' % (w * h * 4, len(rgba)))
    mips = [bytes(rgba)]
    cw, ch, cur = w, h, rgba
    while cw > 1 or ch > 1:
        cw, ch, cur = _downsample_rgba(cw, ch, cur)
        mips.append(bytes(cur))

    header = struct.pack(
        '<4s7I11I2I4s5I5I',
        b'DDS ',
        124,
        0x1 | 0x2 | 0x4 | 0x8 | 0x1000 | 0x20000,
        h, w, w * 4, 1, len(mips),
        *([0] * 11),
        32, 0x4, b'DX10', 0, 0, 0, 0, 0,
        0x8 | 0x1000 | 0x400000, 0, 0, 0, 0,
    )
    dx10 = struct.pack('<5I', 28, 3, 0, 1, 0)  # DXGI_FORMAT_R8G8B8A8_UNORM, TEXTURE2D
    Path(path).parent.mkdir(parents=True, exist_ok=True)
    with open(path, 'wb') as f:
        f.write(header)
        f.write(dx10)
        for m in mips:
            f.write(m)


def _u8(v):
    return max(0, min(255, int(round(v))))


def _norm_rgba(nx, ny, nz, a=255):
    inv = 1.0 / (math.sqrt(nx * nx + ny * ny + nz * nz) or 1.0)
    return (
        _u8((nx * inv * 0.5 + 0.5) * 255.0),
        _u8((ny * inv * 0.5 + 0.5) * 255.0),
        _u8((nz * inv * 0.5 + 0.5) * 255.0),
        a,
    )


def make_black_alpha(size=128):
    buf = bytearray(size * size * 4)
    for i in range(3, len(buf), 4):
        buf[i] = 255
    return buf


def make_normal_map(pattern, size=128):
    """Generates a tileable (or radially faded for swirl) tangent-space normal map RGBA8 bytearray."""
    if pattern not in PATTERNS:
        raise Fail('unknown pattern %r (use: %s)' % (pattern, ', '.join(PATTERNS)))
    buf = bytearray(size * size * 4)
    two_pi = 2.0 * math.pi

    if pattern == 'flat':
        for i in range(0, len(buf), 4):
            buf[i], buf[i + 1], buf[i + 2], buf[i + 3] = 128, 128, 255, 255
        return buf

    if pattern == 'ripple':
        for y in range(size):
            v = (y / size) * two_pi
            for x in range(size):
                u = (x / size) * two_pi
                dh_du = (
                    0.55 * 3.0 * math.cos(3.0 * u + 0.6 * math.sin(2.0 * v))
                    + 0.35 * 1.5 * math.sin(3.0 * u) * math.cos(5.0 * v - 0.5 * math.cos(3.0 * u))
                    - 0.25 * 4.0 * math.sin(4.0 * u + 4.0 * v)
                ) * 0.42
                dh_dv = (
                    0.55 * 1.2 * math.cos(2.0 * v) * math.cos(3.0 * u + 0.6 * math.sin(2.0 * v))
                    + 0.35 * 5.0 * math.cos(5.0 * v - 0.5 * math.cos(3.0 * u))
                    - 0.25 * 4.0 * math.sin(4.0 * u + 4.0 * v)
                ) * 0.42
                idx = (y * size + x) * 4
                buf[idx:idx + 4] = bytes(_norm_rgba(-dh_du, -dh_dv, 1.0))
        return buf

    if pattern == 'swirl':
        for y in range(size):
            dy = (y + 0.5) / size - 0.5
            for x in range(size):
                dx = (x + 0.5) / size - 0.5
                dist = math.sqrt(dx * dx + dy * dy)
                idx = (y * size + x) * 4
                if dist < 1e-5 or dist >= 0.48:
                    buf[idx:idx + 4] = bytes((128, 128, 255, 255))
                else:
                    env = math.sin(min(1.0, dist / 0.48) * math.pi)
                    ang = math.atan2(dy, dx)
                    arms = 0.65 + 0.35 * math.sin(3.0 * ang + dist * 22.0)
                    tx, ty = -dy / dist, dx / dist
                    rx, ry = dx / dist, dy / dist
                    s = 1.6 * env * arms
                    buf[idx:idx + 4] = bytes(_norm_rgba((tx * 0.85 + rx * 0.35) * s, (ty * 0.85 + ry * 0.35) * s, 1.0))
        return buf

    if pattern == 'cracks':
        rng = random.Random(42)
        pts = [(rng.random(), rng.random()) for _ in range(32)]
        cnorms = [(rng.uniform(-0.85, 0.85), rng.uniform(-0.85, 0.85)) for _ in range(32)]
        for y in range(size):
            fy = y / size
            for x in range(size):
                fx = x / size
                best_d2, best_id = 1e9, 0
                for cid, (px, py) in enumerate(pts):
                    dx, dy = fx - px, fy - py
                    if dx > 0.5:
                        dx -= 1.0
                    elif dx < -0.5:
                        dx += 1.0
                    if dy > 0.5:
                        dy -= 1.0
                    elif dy < -0.5:
                        dy += 1.0
                    d2 = dx * dx + dy * dy
                    if d2 < best_d2:
                        best_d2, best_id = d2, cid
                snx, sny = cnorms[best_id]
                snz = math.sqrt(max(0.08, 1.0 - snx * snx - sny * sny))
                idx = (y * size + x) * 4
                buf[idx:idx + 4] = bytes(_norm_rgba(snx, sny, snz))
        return buf

    # pattern == 'haze'
    for y in range(size):
        v = (y / size) * two_pi
        for x in range(size):
            u = (x / size) * two_pi
            nx = 0.45 * math.sin(6.0 * u + 2.0 * v) + 0.35 * math.cos(10.0 * u - 3.0 * v) + 0.25 * math.sin(14.0 * u + 5.0 * v)
            ny = 0.55 * math.cos(5.0 * u + 7.0 * v) + 0.35 * math.sin(9.0 * u - 6.0 * v) + 0.20 * math.cos(13.0 * u + 11.0 * v)
            idx = (y * size + x) * 4
            buf[idx:idx + 4] = bytes(_norm_rgba(nx * 0.9, ny * 0.9, 1.0))
    return buf


# ---------- MWM writer (Version 01157001, SHIELD technique) ----------

def _write_7bit_str(buf, s):
    b = s.encode('utf-8')
    n = len(b)
    while n >= 0x80:
        buf.write(bytes([(n & 0x7F) | 0x80]))
        n >>= 7
    buf.write(bytes([n]))
    buf.write(b)


def _pack_normal_b4(nx, ny, nz):
    l = math.sqrt(nx * nx + ny * ny + nz * nz) or 1.0
    nx, ny, nz = nx / l, ny / l, nz / l
    x = max(0, min(32767, int(0.5 * (nx + 1.0) * 32767.0)))
    y = max(0, min(32767, int(0.5 * (ny + 1.0) * 32767.0)))
    return (x | ((1 if nz > 0.0 else 0) << 15)) | (y << 16)


def _pack_tangent_b4(tx, ty, tz, w=1.0):
    l = math.sqrt(tx * tx + ty * ty + tz * tz) or 1.0
    tx, ty, tz = tx / l, ty / l, tz / l
    x = max(0, min(32767, int(0.5 * (tx + 1.0) * 32767.0)))
    y = max(0, min(32767, int(0.5 * (ty + 1.0) * 32767.0)))
    return (x | ((1 if tz > 0.0 else 0) << 15)) | ((y | ((1 if w > 0.0 else 0) << 15)) << 16)


def write_mwm(path, vertices, normals, uvs, tangents, indices, material_name, technique='SHIELD'):
    xs = [v[0] for v in vertices]
    ys = [v[1] for v in vertices]
    zs = [v[2] for v in vertices]
    bmin = (min(xs), min(ys), min(zs))
    bmax = (max(xs), max(ys), max(zs))
    cx, cy, cz = 0.5 * (bmin[0] + bmax[0]), 0.5 * (bmin[1] + bmax[1]), 0.5 * (bmin[2] + bmax[2])
    rad = max(math.sqrt((v[0] - cx) ** 2 + (v[1] - cy) ** 2 + (v[2] - cz) ** 2) for v in vertices)
    bb_size = (bmax[0] - bmin[0], bmax[1] - bmin[1], bmax[2] - bmin[2])

    tags = []

    def add_tag(name, payload):
        b = io.BytesIO()
        _write_7bit_str(b, name)
        b.write(payload)
        tags.append((name, b.getvalue()))

    add_tag('Dummies', struct.pack('<i', 0))

    b = io.BytesIO()
    b.write(struct.pack('<i', len(vertices)))
    for x, y, z in vertices:
        b.write(struct.pack('<4e', x, y, z, 1.0))
    add_tag('Vertices', b.getvalue())

    b = io.BytesIO()
    b.write(struct.pack('<i', len(normals)))
    for nx, ny, nz in normals:
        b.write(struct.pack('<I', _pack_normal_b4(nx, ny, nz)))
    add_tag('Normals', b.getvalue())

    b = io.BytesIO()
    b.write(struct.pack('<i', len(uvs)))
    for u, v in uvs:
        b.write(struct.pack('<2e', u, v))
    add_tag('TexCoords0', b.getvalue())

    b = io.BytesIO()
    b.write(struct.pack('<i', len(normals)))
    for (nx, ny, nz), (tx, ty, tz) in zip(normals, tangents):
        b.write(struct.pack('<I', _pack_normal_b4(ny * tz - nz * ty, nz * tx - nx * tz, nx * ty - ny * tx)))
    add_tag('Binormals', b.getvalue())

    b = io.BytesIO()
    b.write(struct.pack('<i', len(tangents)))
    for tx, ty, tz in tangents:
        b.write(struct.pack('<I', _pack_tangent_b4(tx, ty, tz, 1.0)))
    add_tag('Tangents', b.getvalue())

    add_tag('TexCoords1', struct.pack('<i', 0))
    add_tag('RescaleFactor', struct.pack('<f', 1.0))
    add_tag('UseChannelTextures', struct.pack('<?', False))
    add_tag('BoundingBox', struct.pack('<6f', *bmin, *bmax))
    add_tag('BoundingSphere', struct.pack('<4f', cx, cy, cz, rad))
    add_tag('SwapWindingOrder', struct.pack('<?', False))

    b = io.BytesIO()
    b.write(struct.pack('<i', 1))
    b.write(struct.pack('<i', 0))
    b.write(struct.pack('<i', len(indices)))
    for idx in indices:
        b.write(struct.pack('<i', idx))
    b.write(struct.pack('<?', True))
    _write_7bit_str(b, material_name)
    b.write(struct.pack('<i', 0))  # textures come from TransparentMaterialDefinition
    b.write(struct.pack('<i', 0))
    _write_7bit_str(b, technique)
    add_tag('MeshParts', b.getvalue())

    add_tag('Sections', struct.pack('<i', 0))
    add_tag('ModelInfo', struct.pack('<2i3f', len(indices) // 3, len(vertices), *bb_size))
    add_tag('BlendIndices', struct.pack('<i', 0))
    add_tag('BlendWeights', struct.pack('<i', 0))
    add_tag('Animations', struct.pack('<2i', 0, 0))
    add_tag('Bones', struct.pack('<i', 0))
    add_tag('BoneMapping', struct.pack('<i', 0))
    add_tag('HavokCollisionGeometry', struct.pack('<i', 0))
    add_tag('PatternScale', struct.pack('<f', 1.0))
    add_tag('LODs', struct.pack('<i', 0))
    add_tag('FBXHash', struct.pack('<4I', 0, 0, 0, 0))

    hdr = io.BytesIO()
    _write_7bit_str(hdr, 'Debug')
    hdr.write(struct.pack('<i', 1))
    _write_7bit_str(hdr, 'Version:01157001')
    hdr_bytes = hdr.getvalue()

    idx_dummy = io.BytesIO()
    idx_dummy.write(struct.pack('<i', len(tags)))
    for name, _ in tags:
        _write_7bit_str(idx_dummy, name)
        idx_dummy.write(struct.pack('<i', 0))
    data_start = len(hdr_bytes) + len(idx_dummy.getvalue())

    idx_buf = io.BytesIO()
    idx_buf.write(struct.pack('<i', len(tags)))
    off = data_start
    for name, blob in tags:
        _write_7bit_str(idx_buf, name)
        idx_buf.write(struct.pack('<i', off))
        off += len(blob)

    Path(path).parent.mkdir(parents=True, exist_ok=True)
    with open(path, 'wb') as f:
        f.write(hdr_bytes)
        f.write(idx_buf.getvalue())
        for _, blob in tags:
            f.write(blob)


# ---------- Geometry builders ----------

def make_ring(inner_r=0.75, outer_r=1.0, seg_u=64, seg_r=8):
    """Flat annular ring in XY plane (+Z normal) with radial wave-crest vertex normals."""
    verts, norms, uvs, tangs, idxs = [], [], [], [], []
    for ir in range(seg_r + 1):
        t = ir / seg_r
        r = inner_r + (outer_r - inner_r) * t
        tilt = math.sin((t - 0.5) * math.pi) * 0.85
        for iu in range(seg_u + 1):
            u = iu / seg_u
            theta = u * 2.0 * math.pi
            ct, st = math.cos(theta), math.sin(theta)
            verts.append((r * ct, r * st, 0.0))
            norms.append((ct * tilt, st * tilt, math.sqrt(max(0.15, 1.0 - tilt * tilt))))
            uvs.append((u * 4.0, t))
            tangs.append((-st, ct, 0.0))
    stride = seg_u + 1
    for ir in range(seg_r):
        for iu in range(seg_u):
            a = ir * stride + iu
            b = (ir + 1) * stride + iu
            idxs.extend([a, b, a + 1, b, b + 1, a + 1])
    return verts, norms, uvs, tangs, idxs


def make_disc(seg_u=64, seg_r=8, radius=1.0):
    """Flat circular disc in XY plane (+Z normal) with planar UVs (0..1)."""
    verts, norms, uvs, tangs, idxs = [], [], [], [], []
    for ir in range(seg_r + 1):
        r = (ir / seg_r) * radius
        for iu in range(seg_u + 1):
            theta = (iu / seg_u) * 2.0 * math.pi
            x, y = r * math.cos(theta), r * math.sin(theta)
            verts.append((x, y, 0.0))
            norms.append((0.0, 0.0, 1.0))
            uvs.append((0.5 + 0.5 * x / radius, 0.5 + 0.5 * y / radius))
            tangs.append((1.0, 0.0, 0.0))
    stride = seg_u + 1
    for ir in range(seg_r):
        for iu in range(seg_u):
            a = ir * stride + iu
            b = (ir + 1) * stride + iu
            idxs.extend([a, b, a + 1, b, b + 1, a + 1])
    return verts, norms, uvs, tangs, idxs


def make_sphere(stacks=24, slices=40, radius=1.0):
    verts, norms, uvs, tangs, idxs = [], [], [], [], []
    for i in range(stacks + 1):
        v = i / stacks
        phi = v * math.pi
        sp, cp = math.sin(phi), math.cos(phi)
        for j in range(slices + 1):
            u = j / slices
            theta = u * 2.0 * math.pi
            st, ct = math.sin(theta), math.cos(theta)
            nx, ny, nz = sp * ct, cp, sp * st
            verts.append((nx * radius, ny * radius, nz * radius))
            norms.append((nx, ny, nz))
            uvs.append((u, v))
            tangs.append((-st, 0.0, ct))
    stride = slices + 1
    for i in range(stacks):
        for j in range(slices):
            a = i * stride + j
            b = (i + 1) * stride + j
            idxs.extend([a, b, a + 1, b, b + 1, a + 1])
    return verts, norms, uvs, tangs, idxs


def make_shards(num_shards=56, radius=1.0):
    """Shattered shell of flat polygonal shards, each with its own tilted flat normal."""
    rng = random.Random(1337)
    verts, norms, uvs, tangs, idxs = [], [], [], [], []
    golden = math.pi * (3.0 - math.sqrt(5.0))
    for i in range(num_shards):
        y = 1.0 - (i / float(num_shards - 1)) * 2.0
        r_xz = math.sqrt(max(0.0, 1.0 - y * y))
        theta = golden * i
        ox, oy, oz = math.cos(theta) * r_xz, y, math.sin(theta) * r_xz
        rad = radius * (0.82 + 0.32 * rng.random())
        cx, cy, cz = ox * rad, oy * rad, oz * rad
        ux, uy, uz = (0.0, 1.0, 0.0) if abs(oy) < 0.9 else (1.0, 0.0, 0.0)
        # tx = normalize(up x out)
        tx, ty, tz = uy * oz - uz * oy, uz * ox - ux * oz, ux * oy - uy * ox
        tl = math.sqrt(tx * tx + ty * ty + tz * tz) or 1.0
        tx, ty, tz = tx / tl, ty / tl, tz / tl
        # ty_vec = out x tx
        vx, vy, vz = oy * tz - oz * ty, oz * tx - ox * tz, ox * ty - oy * tx

        ax, ay = rng.uniform(-0.55, 0.55), rng.uniform(-0.55, 0.55)
        snx, sny, snz = ox + tx * ax + vx * ay, oy + ty * ax + vy * ay, oz + tz * ax + vz * ay
        sl = math.sqrt(snx * snx + sny * sny + snz * snz) or 1.0
        sn = (snx / sl, sny / sl, snz / sl)

        sides = rng.randint(3, 5)
        base_ang = rng.uniform(0.0, 2.0 * math.pi)
        shard_r = rng.uniform(0.18, 0.34) * radius
        base_idx = len(verts)
        verts.append((cx, cy, cz))
        norms.append(sn)
        uvs.append((0.5, 0.5))
        tangs.append((tx, ty, tz))
        for s in range(sides):
            ang = base_ang + (s / sides) * 2.0 * math.pi + rng.uniform(-0.2, 0.2)
            rr = shard_r * rng.uniform(0.7, 1.2)
            ca, sa = math.cos(ang) * rr, math.sin(ang) * rr
            verts.append((cx + tx * ca + vx * sa, cy + ty * ca + vy * sa, cz + tz * ca + vz * sa))
            norms.append(sn)
            uvs.append((0.5 + 0.5 * math.cos(ang), 0.5 + 0.5 * math.sin(ang)))
            tangs.append((tx, ty, tz))
        for s in range(sides):
            idxs.extend([base_idx, base_idx + 1 + s, base_idx + 1 + ((s + 1) % sides)])
    return verts, norms, uvs, tangs, idxs


def make_spiral(turns=2.5, height=2.0, major_r=0.62, tube_r=0.17, seg_u=96, seg_v=16):
    """3D twisted helix tube centered at origin along Y axis."""
    verts, norms, uvs, tangs, idxs = [], [], [], [], []
    for i in range(seg_u + 1):
        u = i / seg_u
        theta = u * turns * 2.0 * math.pi
        ct, st = math.cos(theta), math.sin(theta)
        cx, cy, cz = major_r * ct, (u - 0.5) * height, major_r * st
        tx, ty, tz = -major_r * st * turns * 2.0 * math.pi, height, major_r * ct * turns * 2.0 * math.pi
        tl = math.sqrt(tx * tx + ty * ty + tz * tz) or 1.0
        tx, ty, tz = tx / tl, ty / tl, tz / tl
        rx, ry, rz = ct, 0.0, st
        bx, by, bz = ty * rz - tz * ry, tz * rx - tx * rz, tx * ry - ty * rx
        bl = math.sqrt(bx * bx + by * by + bz * bz) or 1.0
        bx, by, bz = bx / bl, by / bl, bz / bl
        rx, ry, rz = by * tz - bz * ty, bz * tx - bx * tz, bx * ty - by * tx
        for j in range(seg_v + 1):
            v = j / seg_v
            phi = v * 2.0 * math.pi
            cp, sp = math.cos(phi), math.sin(phi)
            nx, ny, nz = rx * cp + bx * sp, ry * cp + by * sp, rz * cp + bz * sp
            verts.append((cx + tube_r * nx, cy + tube_r * ny, cz + tube_r * nz))
            norms.append((nx, ny, nz))
            uvs.append((u * 6.0, v))
            tangs.append((tx, ty, tz))
    stride = seg_v + 1
    for i in range(seg_u):
        for j in range(seg_v):
            a = i * stride + j
            b = (i + 1) * stride + j
            idxs.extend([a, a + 1, b, b, a + 1, b + 1])
    return verts, norms, uvs, tangs, idxs


def make_shape(shape, band=0.75):
    if shape == 'ring':
        return make_ring(inner_r=band, outer_r=1.0)
    if shape == 'disc':
        return make_disc()
    if shape == 'sphere':
        return make_sphere()
    if shape == 'shards':
        return make_shards()
    if shape == 'spiral':
        return make_spiral()
    raise Fail('unknown shape %r (use: %s)' % (shape, ', '.join(SHAPES)))


def material_sbc_xml(name, pattern='flat', strength=0.05, fresnel=-1.5, scroll=0.0):
    uv_x = 0.125 if pattern == 'swirl' else (0.2 if pattern == 'flat' else 0.25)
    return (
        '<?xml version="1.0"?>\n'
        '<Definitions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"'
        ' xmlns:xsd="http://www.w3.org/2001/XMLSchema">\n'
        '    <TransparentMaterials>\n'
        '        <TransparentMaterial>\n'
        '            <Id>\n'
        '                <TypeId>TransparentMaterialDefinition</TypeId>\n'
        '                <SubtypeId>%s</SubtypeId>\n'
        '            </Id>\n'
        '            <Texture>Textures\\%s_alpha.dds</Texture>\n'
        '            <GlossTexture>Textures\\%s_ng.dds</GlossTexture>\n'
        '            <ShadowMultiplier><X>%g</X><Y>%g</Y><Z>0</Z><W>0</W></ShadowMultiplier>\n'
        '            <LightMultiplier><X>0</X><Y>8</Y><Z>0</Z><W>0</W></LightMultiplier>\n'
        '            <Reflectivity>0</Reflectivity>\n'
        '            <Fresnel>%g</Fresnel>\n'
        '            <ReflectionShadow>%g</ReflectionShadow>\n'
        '            <TriangleFaceCulling>false</TriangleFaceCulling>\n'
        '            <SoftParticleDistanceScale>0</SoftParticleDistanceScale>\n'
        '            <SpecularColorFactor>0</SpecularColorFactor>\n'
        '            <Gloss>0</Gloss>\n'
        '        </TransparentMaterial>\n'
        '    </TransparentMaterials>\n'
        '</Definitions>\n'
    ) % (name, name, name, uv_x, scroll, fresnel, strength)


def generate_distort(mod_root, name, shape='ring', pattern='flat', band=0.75,
                     strength=0.05, fresnel=-1.5, scroll=0.0, size=128, force=False):
    """Generates Models/<name>.mwm, Textures/<name>_{alpha,ng}.dds and Data/TransparentMaterials_<name>.sbc."""
    if not name or any(c in name for c in '/\\:*?"<>| '):
        raise Fail('invalid asset name %r (use letters, digits, _ or -)' % name)
    if shape not in SHAPES:
        raise Fail('unknown shape %r (use: %s)' % (shape, ', '.join(SHAPES)))
    if pattern not in PATTERNS:
        raise Fail('unknown pattern %r (use: %s)' % (pattern, ', '.join(PATTERNS)))
    if not (0.1 <= band <= 0.95):
        raise Fail('--band must be between 0.1 and 0.95 (got %s)' % band)
    if size < 16 or (size & (size - 1)):
        raise Fail('--size must be a power of two >= 16 (got %s)' % size)

    root = Path(mod_root)
    files = {
        'model': root / 'Models' / ('%s.mwm' % name),
        'alpha': root / 'Textures' / ('%s_alpha.dds' % name),
        'normal': root / 'Textures' / ('%s_ng.dds' % name),
        'sbc': root / 'Data' / ('TransparentMaterials_%s.sbc' % name),
    }
    if not force:
        existing = [p for p in files.values() if p.exists()]
        if existing:
            raise Fail('already exists (pass --force to overwrite): %s' % existing[0])

    write_dds_rgba(files['alpha'], size, size, make_black_alpha(size))
    write_dds_rgba(files['normal'], size, size, make_normal_map(pattern, size))
    write_mwm(files['model'], *make_shape(shape, band=band), material_name=name, technique='SHIELD')
    write_text(files['sbc'], material_sbc_xml(name, pattern=pattern, strength=strength, fresnel=fresnel, scroll=scroll))
    return files


def cmd_distort(argv):
    name = None
    shape, pattern = 'ring', 'flat'
    band, strength, fresnel, scroll, size = 0.75, 0.05, -1.5, 0.0, 128
    out_root = None
    force = False
    i = 0
    while i < len(argv):
        a = argv[i]
        if a in ('-h', '--help'):
            print(
                'usage: setk effect distort <name> [options]\n'
                '  --shape <kind>     %s (default: ring)\n'
                '  --pattern <kind>   %s (default: flat)\n'
                '  --band <inner>     ring inner radius 0.1..0.95 (default: 0.75; thin=0.85, wide=0.45)\n'
                '  --strength <n>     ReflectionShadow bend strength (default: 0.05; clean: 0.008..0.08)\n'
                '  --fresnel <n>      Fresnel IOR (default: -1.5; |n|<1 avoids dark rim)\n'
                '  --scroll <n>       U-axis UV scroll speed (default: 0; e.g. 0.2 ripple, 0.65 haze)\n'
                '  --size <px>        texture size power-of-two (default: 128)\n'
                '  --out <dir>        target mod content folder (default: nearest setk.ini or cwd)\n'
                '  --force            overwrite existing files'
                % ('|'.join(SHAPES), '|'.join(PATTERNS))
            )
            return 0
        if a == '--shape' and i + 1 < len(argv):
            shape = argv[i + 1].lower(); i += 2
        elif a == '--pattern' and i + 1 < len(argv):
            pattern = argv[i + 1].lower(); i += 2
        elif a == '--band' and i + 1 < len(argv):
            band = float(argv[i + 1]); i += 2
        elif a == '--strength' and i + 1 < len(argv):
            strength = float(argv[i + 1]); i += 2
        elif a == '--fresnel' and i + 1 < len(argv):
            fresnel = float(argv[i + 1]); i += 2
        elif a == '--scroll' and i + 1 < len(argv):
            scroll = float(argv[i + 1]); i += 2
        elif a == '--size' and i + 1 < len(argv):
            size = int(argv[i + 1]); i += 2
        elif a == '--out' and i + 1 < len(argv):
            out_root = Path(argv[i + 1]); i += 2
        elif a == '--force':
            force = True; i += 1
        elif a.startswith('-'):
            raise Fail('unknown option: %s' % a)
        elif name is None:
            name = a; i += 1
        else:
            raise Fail('unexpected argument: %s' % a)
    if not name:
        raise Fail('usage: setk effect distort <name> [--shape ring|disc|sphere|shards|spiral] [--pattern flat|ripple|swirl|cracks|haze]')

    if out_root is None:
        ctx = Context()
        if ctx.root:
            _, out_root = ctx.scripts_and_content()
        else:
            out_root = Path(os.getcwd())

    files = generate_distort(
        out_root, name, shape=shape, pattern=pattern, band=band,
        strength=strength, fresnel=fresnel, scroll=scroll, size=size, force=force,
    )
    print('wrote %s distortion (%s, %s):' % (name, shape, pattern))
    for k in ('model', 'alpha', 'normal', 'sbc'):
        print('  %s  (%d B)' % (files[k], files[k].stat().st_size))
    print('hint: spawn Models/%s.mwm as a non-saved MyEntity (see: setk how distortion)' % name)
    return 0
