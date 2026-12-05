"""Pure-Python BC7 (DXGI 98/99) DDS decoder and numbered particle sprite sheet builder.

Implements all 8 BC7 modes (0..7) per the Direct3D 11 / Khronos BPTC specification
using only the Python standard library. Nothing from the game is stored in this module;
atlases are decoded directly from the user's installed Space Engineers Content folder.
"""
import concurrent.futures
import os
import struct
import xml.etree.ElementTree as ET
from pathlib import Path

from . import png
from .common import Context, Fail, inside, kit_out
from .lint import CaseInsensitiveFs

# Standard BC7 interpolation weights (D3D11 / Khronos BPTC spec)
_W2 = (0, 21, 43, 64)
_W3 = (0, 9, 18, 27, 37, 46, 55, 64)
_W4 = (0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64)

# 64 2-subset partition tables (16 pixels each, values 0 or 1)
_P2 = (
    (0,0,1,1,0,0,1,1,0,0,1,1,0,0,1,1), (0,0,0,1,0,0,0,1,0,0,0,1,0,0,0,1),
    (0,1,1,1,0,1,1,1,0,1,1,1,0,1,1,1), (0,0,0,1,0,0,1,1,0,0,1,1,0,1,1,1),
    (0,0,0,0,0,0,0,1,0,0,0,1,0,0,1,1), (0,0,1,1,0,1,1,1,0,1,1,1,1,1,1,1),
    (0,0,0,1,0,0,1,1,0,1,1,1,1,1,1,1), (0,0,0,0,0,0,0,1,0,0,1,1,0,1,1,1),
    (0,0,0,0,0,0,0,0,0,0,0,1,0,0,1,1), (0,0,1,1,0,1,1,1,1,1,1,1,1,1,1,1),
    (0,0,0,0,0,0,0,1,0,1,1,1,1,1,1,1), (0,0,0,0,0,0,0,0,0,0,0,1,0,1,1,1),
    (0,0,0,1,0,1,1,1,1,1,1,1,1,1,1,1), (0,0,0,0,0,0,0,0,1,1,1,1,1,1,1,1),
    (0,0,0,0,1,1,1,1,1,1,1,1,1,1,1,1), (0,0,0,0,0,0,0,0,0,0,0,0,1,1,1,1),
    (0,0,0,0,1,0,0,0,1,1,1,0,1,1,1,1), (0,1,1,1,0,0,0,1,0,0,0,0,0,0,0,0),
    (0,0,0,0,0,0,0,0,1,0,0,0,1,1,1,0), (0,1,1,1,0,0,1,1,0,0,0,1,0,0,0,0),
    (0,0,1,1,0,0,0,1,0,0,0,0,0,0,0,0), (0,0,0,0,1,0,0,0,1,1,0,0,1,1,1,0),
    (0,0,0,0,0,0,0,0,1,0,0,0,1,1,0,0), (0,1,1,1,0,0,1,1,0,0,1,1,0,0,0,1),
    (0,0,1,1,0,0,0,1,0,0,0,1,0,0,0,0), (0,0,0,0,1,0,0,0,1,0,0,0,1,1,0,0),
    (0,1,1,0,0,1,1,0,0,1,1,0,0,1,1,0), (0,0,1,1,0,1,1,0,0,1,1,0,1,1,0,0),
    (0,0,0,1,0,1,1,1,1,1,1,0,1,0,0,0), (0,0,0,0,1,1,1,1,1,1,1,1,0,0,0,0),
    (0,1,1,1,0,0,0,1,1,0,0,0,1,1,1,0), (0,0,1,1,1,0,0,1,1,0,0,1,1,1,0,0),
    (0,1,0,1,0,1,0,1,0,1,0,1,0,1,0,1), (0,0,0,0,1,1,1,1,0,0,0,0,1,1,1,1),
    (0,1,0,1,1,0,1,0,0,1,0,1,1,0,1,0), (0,0,1,1,0,0,1,1,1,1,0,0,1,1,0,0),
    (0,0,1,1,1,1,0,0,0,0,1,1,1,1,0,0), (0,1,0,1,0,1,0,1,1,0,1,0,1,0,1,0),
    (0,1,1,0,1,0,0,1,0,1,1,0,1,0,0,1), (0,1,0,1,1,0,1,0,1,0,1,0,0,1,0,1),
    (0,1,1,1,0,0,1,1,1,1,0,0,1,1,1,0), (0,0,0,1,0,0,1,1,1,1,0,0,1,0,0,0),
    (0,0,1,1,0,0,1,0,0,1,0,0,1,1,0,0), (0,0,1,1,1,0,1,1,1,1,0,1,1,1,0,0),
    (0,1,1,0,1,0,0,1,1,0,0,1,0,1,1,0), (0,0,1,1,1,1,0,0,1,1,0,0,0,0,1,1),
    (0,1,1,0,0,1,1,0,1,0,0,1,1,0,0,1), (0,0,0,0,0,1,1,0,0,1,1,0,0,0,0,0),
    (0,1,0,0,1,1,1,0,0,1,0,0,0,0,0,0), (0,0,1,0,0,1,1,1,0,0,1,0,0,0,0,0),
    (0,0,0,0,0,0,1,0,0,1,1,1,0,0,1,0), (0,0,0,0,0,1,0,0,1,1,1,0,0,1,0,0),
    (0,1,1,0,1,1,0,0,1,0,0,1,0,0,1,1), (0,0,1,1,0,1,1,0,1,1,0,0,1,0,0,1),
    (0,1,1,0,0,0,1,1,1,0,0,1,1,1,0,0), (0,0,1,1,1,0,0,1,1,1,0,0,0,1,1,0),
    (0,1,1,0,1,1,0,0,1,1,0,0,1,0,0,1), (0,1,1,0,0,0,1,1,0,0,1,1,1,0,0,1),
    (0,1,1,1,1,1,1,0,1,0,0,0,0,0,0,1), (0,0,0,1,1,0,0,0,1,1,1,0,0,1,1,1),
    (0,0,0,0,1,1,1,1,0,0,1,1,0,0,1,1), (0,0,1,1,0,0,1,1,1,1,1,1,0,0,0,0),
    (0,0,1,0,0,0,1,0,1,1,1,0,1,1,1,0), (0,1,0,0,0,1,0,0,0,1,1,1,0,1,1,1),
)

# 64 3-subset partition tables (16 pixels each, values 0, 1, or 2)
_P3 = (
    (0,0,1,1,0,0,1,1,0,2,2,1,2,2,2,2), (0,0,0,1,0,0,1,1,2,2,1,1,2,2,2,1),
    (0,0,0,0,2,0,0,1,2,2,1,1,2,2,1,1), (0,2,2,2,0,0,2,2,0,0,1,1,0,1,1,1),
    (0,0,0,0,0,0,0,0,1,1,2,2,1,1,2,2), (0,0,1,1,0,0,1,1,0,0,2,2,0,0,2,2),
    (0,0,2,2,0,0,2,2,1,1,1,1,1,1,1,1), (0,0,1,1,0,0,1,1,2,2,1,1,2,2,1,1),
    (0,0,0,0,0,0,0,0,1,1,1,1,2,2,2,2), (0,0,0,0,1,1,1,1,1,1,1,1,2,2,2,2),
    (0,0,0,0,1,1,1,1,2,2,2,2,2,2,2,2), (0,0,1,2,0,0,1,2,0,0,1,2,0,0,1,2),
    (0,1,1,2,0,1,1,2,0,1,1,2,0,1,1,2), (0,1,2,2,0,1,2,2,0,1,2,2,0,1,2,2),
    (0,0,1,1,0,1,1,2,1,1,2,2,1,2,2,2), (0,0,1,1,2,0,0,1,2,2,0,0,2,2,2,0),
    (0,0,0,1,0,0,1,1,0,1,1,2,1,1,2,2), (0,1,1,1,0,0,1,1,2,0,0,1,2,2,0,0),
    (0,0,0,0,1,1,2,2,1,1,2,2,1,1,2,2), (0,0,2,2,0,0,2,2,0,0,2,2,1,1,1,1),
    (0,1,1,1,0,1,1,1,0,2,2,2,0,2,2,2), (0,0,0,1,0,0,0,1,2,2,2,1,2,2,2,1),
    (0,0,0,0,0,0,1,1,0,1,2,2,0,1,2,2), (0,0,0,0,1,1,0,0,2,2,1,0,2,2,1,0),
    (0,1,2,2,0,1,2,2,0,0,1,1,0,0,0,0), (0,0,1,2,0,0,1,2,1,1,2,2,2,2,2,2),
    (0,1,1,0,1,2,2,1,1,2,2,1,0,1,1,0), (0,0,0,0,0,1,1,0,1,2,2,1,1,2,2,1),
    (0,0,2,2,1,1,0,2,1,1,0,2,0,0,2,2), (0,1,1,0,0,1,1,0,2,0,0,2,2,2,2,2),
    (0,0,1,1,0,1,2,2,0,1,2,2,0,0,1,1), (0,0,0,0,2,0,0,0,2,2,1,1,2,2,2,1),
    (0,0,0,0,0,0,0,2,1,1,2,2,1,2,2,2), (0,2,2,2,0,0,2,2,0,0,1,2,0,0,1,1),
    (0,0,1,1,0,0,1,2,0,0,2,2,0,2,2,2), (0,1,2,0,0,1,2,0,0,1,2,0,0,1,2,0),
    (0,0,0,0,1,1,1,1,2,2,2,2,0,0,0,0), (0,1,2,0,1,2,0,1,2,0,1,2,0,1,2,0),
    (0,1,2,0,2,0,1,2,1,2,0,1,0,1,2,0), (0,0,1,1,2,2,0,0,1,1,2,2,0,0,1,1),
    (0,0,1,1,1,1,2,2,2,2,0,0,0,0,1,1), (0,1,0,1,0,1,0,1,2,2,2,2,2,2,2,2),
    (0,0,0,0,0,0,0,0,2,1,2,1,2,1,2,1), (0,0,2,2,1,1,2,2,0,0,2,2,1,1,2,2),
    (0,0,2,2,0,0,1,1,0,0,2,2,0,0,1,1), (0,2,2,0,1,2,2,1,0,2,2,0,1,2,2,1),
    (0,1,0,1,2,2,2,2,2,2,2,2,0,1,0,1), (0,0,0,0,2,1,2,1,2,1,2,1,2,1,2,1),
    (0,1,0,1,0,1,0,1,0,1,0,1,2,2,2,2), (0,2,2,2,0,1,1,1,0,2,2,2,0,1,1,1),
    (0,0,0,2,1,1,1,2,0,0,0,2,1,1,1,2), (0,0,0,0,2,1,1,2,2,1,1,2,2,1,1,2),
    (0,2,2,2,0,1,1,1,0,1,1,1,0,2,2,2), (0,0,0,2,1,1,1,2,1,1,1,2,0,0,0,2),
    (0,1,1,0,0,1,1,0,0,1,1,0,2,2,2,2), (0,0,0,0,0,0,0,0,2,1,1,2,2,1,1,2),
    (0,1,1,0,0,1,1,0,2,2,2,2,2,2,2,2), (0,0,2,2,0,0,1,1,0,0,1,1,0,0,2,2),
    (0,0,2,2,1,1,2,2,1,1,2,2,0,0,2,2), (0,0,0,0,0,0,0,0,0,0,0,0,2,1,1,2),
    (0,0,0,2,0,0,0,1,0,0,0,2,0,0,0,1), (0,2,2,2,1,2,2,2,0,2,2,2,1,2,2,2),
    (0,1,0,1,2,2,2,2,2,2,2,2,2,2,2,2), (0,1,1,1,2,0,1,1,2,2,0,1,2,2,2,0),
)

_ANCHOR2 = (
    15,15,15,15,15,15,15,15, 15,15,15,15,15,15,15,15,
    15, 2, 8, 2, 2, 8, 8,15,  2, 8, 2, 2, 8, 8, 2, 2,
    15,15, 6, 8, 2, 8,15,15,  2, 8, 2, 2, 2,15,15, 6,
     6, 2, 6, 8,15,15, 2, 2, 15,15,15,15,15, 2, 2,15,
)

_ANCHOR3A = (
     3, 3,15,15, 8, 3,15,15,  8, 8, 6, 6, 6, 5, 3, 3,
     3, 3, 8,15, 3, 3, 6,10,  5, 8, 8, 6, 8, 5,15,15,
     8,15, 3, 5, 6,10, 8,15, 15, 3,15, 5,15,15,15,15,
     3,15, 5, 5, 5, 8, 5,10,  5,10, 8,13,15,12, 3, 3,
)

_ANCHOR3B = (
    15, 8, 8, 3,15,15, 3, 8, 15,15,15,15,15,15,15, 8,
    15, 8,15, 3,15, 8,15, 8,  3,15, 6,10,15,15,10, 8,
    15, 3,15,10,10, 8, 9,10,  6,15, 8,15, 3, 6, 6, 8,
    15, 3,15,15,15,15,15,15, 15,15,15,15, 3,15,15, 8,
)

# Mode parameters: (ns, pb, rb, isb, cb, ab, epb, spb, ib, ib2)
_MODES = (
    (3, 4, 0, 0, 4, 0, 1, 0, 3, 0),  # mode 0
    (2, 6, 0, 0, 6, 0, 0, 1, 3, 0),  # mode 1
    (3, 6, 0, 0, 5, 0, 0, 0, 2, 0),  # mode 2
    (2, 6, 0, 0, 7, 0, 1, 0, 2, 0),  # mode 3
    (1, 0, 2, 1, 5, 6, 0, 0, 2, 3),  # mode 4
    (1, 0, 2, 0, 7, 8, 0, 0, 2, 2),  # mode 5
    (1, 0, 0, 0, 7, 7, 1, 0, 4, 0),  # mode 6
    (2, 6, 0, 0, 5, 5, 1, 0, 2, 0),  # mode 7
)

_WEIGHTS_BY_BITS = {2: _W2, 3: _W3, 4: _W4}


def decode_bc7_block(block):
    """Decodes one 16-byte BC7 block into a 64-byte RGBA8 buffer (4x4 pixels, row-major)."""
    b0 = block[0]
    if b0 == 0:
        return bytes(64)
    # Count trailing zeros to determine mode 0..7
    m = (b0 & -b0).bit_length() - 1
    bits = int.from_bytes(block, 'little') >> (m + 1)

    ns, pb, rb, isb, cb, ab, epb, spb, ib, ib2 = _MODES[m]

    part = 0
    if pb:
        part = bits & ((1 << pb) - 1)
        bits >>= pb

    rot = 0
    if rb:
        rot = bits & ((1 << rb) - 1)
        bits >>= rb

    idx_sel = 0
    if isb:
        idx_sel = bits & 1
        bits >>= 1

    # Unpack color endpoints: R0..R(2ns-1), G0.., B0..
    cmask = (1 << cb) - 1
    n_ep = ns * 2
    er = [0] * n_ep
    eg = [0] * n_ep
    eb = [0] * n_ep
    for i in range(n_ep):
        er[i] = bits & cmask
        bits >>= cb
    for i in range(n_ep):
        eg[i] = bits & cmask
        bits >>= cb
    for i in range(n_ep):
        eb[i] = bits & cmask
        bits >>= cb

    ea = [255] * n_ep
    if ab:
        amask = (1 << ab) - 1
        for i in range(n_ep):
            ea[i] = bits & amask
            bits >>= ab

    # P-bits
    if epb:
        for i in range(n_ep):
            p = bits & 1
            bits >>= 1
            er[i] = (er[i] << 1) | p
            eg[i] = (eg[i] << 1) | p
            eb[i] = (eb[i] << 1) | p
            if ab:
                ea[i] = (ea[i] << 1) | p
        cp = cb + 1
        ap = ab + 1 if ab else 0
    elif spb:
        for s in range(ns):
            p = bits & 1
            bits >>= 1
            for i in (s * 2, s * 2 + 1):
                er[i] = (er[i] << 1) | p
                eg[i] = (eg[i] << 1) | p
                eb[i] = (eb[i] << 1) | p
        cp = cb + 1
        ap = ab
    else:
        cp = cb
        ap = ab

    # Bit-replicate endpoints to 8 bits
    if cp < 8:
        sh = 8 - cp
        rsh = 2 * cp - 8
        for i in range(n_ep):
            er[i] = (er[i] << sh) | (er[i] >> rsh)
            eg[i] = (eg[i] << sh) | (eg[i] >> rsh)
            eb[i] = (eb[i] << sh) | (eb[i] >> rsh)
    if ab and ap < 8:
        sh = 8 - ap
        rsh = 2 * ap - 8
        for i in range(n_ep):
            ea[i] = (ea[i] << sh) | (ea[i] >> rsh)

    # Partition map & anchor positions
    if ns == 1:
        pmap = None
        a1 = a2 = -1
    elif ns == 2:
        pmap = _P2[part]
        a1 = _ANCHOR2[part]
        a2 = -1
    else:
        pmap = _P3[part]
        a1 = _ANCHOR3A[part]
        a2 = _ANCHOR3B[part]

    # Unpack primary indices
    imask = (1 << ib) - 1
    iamask = (1 << (ib - 1)) - 1
    idx1 = [0] * 16
    for i in range(16):
        if i == 0 or i == a1 or i == a2:
            idx1[i] = bits & iamask
            bits >>= (ib - 1)
        else:
            idx1[i] = bits & imask
            bits >>= ib

    # Unpack secondary indices (modes 4 & 5)
    if ib2:
        imask2 = (1 << ib2) - 1
        iamask2 = (1 << (ib2 - 1)) - 1
        idx2 = [0] * 16
        idx2[0] = bits & iamask2
        bits >>= (ib2 - 1)
        for i in range(1, 16):
            idx2[i] = bits & imask2
            bits >>= ib2
        if idx_sel:
            c_idx, a_idx = idx2, idx1
            cw, aw = _WEIGHTS_BY_BITS[ib2], _WEIGHTS_BY_BITS[ib]
        else:
            c_idx, a_idx = idx1, idx2
            cw, aw = _WEIGHTS_BY_BITS[ib], _WEIGHTS_BY_BITS[ib2]
    else:
        c_idx = a_idx = idx1
        cw = aw = _WEIGHTS_BY_BITS[ib]

    out = bytearray(64)
    o = 0
    for i in range(16):
        s2 = (pmap[i] << 1) if pmap is not None else 0
        wc = cw[c_idx[i]]
        ic = 64 - wc
        r = (ic * er[s2] + wc * er[s2 + 1] + 32) >> 6
        g = (ic * eg[s2] + wc * eg[s2 + 1] + 32) >> 6
        b = (ic * eb[s2] + wc * eb[s2 + 1] + 32) >> 6
        if ab:
            wa = aw[a_idx[i]]
            a = ((64 - wa) * ea[s2] + wa * ea[s2 + 1] + 32) >> 6
        else:
            a = 255
        if rot:
            if rot == 1:
                r, a = a, r
            elif rot == 2:
                g, a = a, g
            else:
                b, a = a, b
        out[o] = r
        out[o + 1] = g
        out[o + 2] = b
        out[o + 3] = a
        o += 4
    return bytes(out)


def read_dds_bc7_mip(path, target_size=1024):
    """Reads a BC7 DDS file at the mipmap level closest to `target_size` (default 1024x1024).
    Returns (width, height, rgba_bytes)."""
    with open(path, 'rb') as f:
        hdr = f.read(148)
        if len(hdr) < 148 or hdr[:4] != b'DDS ':
            raise Fail('%s is not a DX10 DDS file' % path)
        h, w = struct.unpack_from('<II', hdr, 12)
        mips = max(1, struct.unpack_from('<I', hdr, 28)[0])
        fourcc = hdr[84:88]
        if fourcc != b'DX10':
            raise Fail('%s is not DX10 BC7 (fourcc=%r)' % (path, fourcc))
        dxgi = struct.unpack_from('<I', hdr, 128)[0]
        if dxgi not in (98, 99):
            raise Fail('%s has DXGI format %d, expected BC7 (98 or 99)' % (path, dxgi))

        # Find mip level whose size is <= target_size (or smallest available)
        offset = 148
        mw, mh = w, h
        chosen = None
        for level in range(mips):
            bw = max(1, (mw + 3) // 4)
            bh = max(1, (mh + 3) // 4)
            nbytes = bw * bh * 16
            chosen = (offset, mw, mh, bw, bh, nbytes)
            if mw <= target_size and mh <= target_size:
                break
            offset += nbytes
            mw = max(1, mw >> 1)
            mh = max(1, mh >> 1)

        offset, mw, mh, bw, bh, nbytes = chosen
        f.seek(offset)
        raw = f.read(nbytes)
        if len(raw) < nbytes:
            raise Fail('%s truncated at mip %dx%d' % (path, mw, mh))

    rgba = bytearray(mw * mh * 4)
    row_stride = mw * 4
    pos = 0
    _dec = decode_bc7_block
    for by in range(bh):
        py0 = by * 4
        max_ry = min(4, mh - py0)
        for bx in range(bw):
            blk = _dec(raw[pos:pos + 16])
            pos += 16
            px0 = bx * 4
            copy_w = min(4, mw - px0) * 4
            dst = py0 * row_stride + px0 * 4
            for ry in range(max_ry):
                src = ry * 16
                rgba[dst:dst + copy_w] = blk[src:src + copy_w]
                dst += row_stride
    return mw, mh, bytes(rgba)


# --- Sprite sheet rendering ----------------------------------------------------------------------

def _composite_checker(width, height, rgba):
    """Composites premultiplied RGBA onto a dark checkerboard RGB buffer so both
    glowing/additive and dark/opaque sprites are clearly visible."""
    out = bytearray(width * height * 3)
    o = 0
    s = 0
    for y in range(height):
        cy = (y >> 3) & 1
        for x in range(width):
            bg = 38 if ((x >> 3) & 1) ^ cy else 22
            a = rgba[s + 3]
            inv = 255 - a
            r = rgba[s] + ((bg * inv) >> 8)
            g = rgba[s + 1] + ((bg * inv) >> 8)
            b = rgba[s + 2] + ((bg * inv) >> 8)
            out[o] = 255 if r > 255 else r
            out[o + 1] = 255 if g > 255 else g
            out[o + 2] = 255 if b > 255 else b
            s += 4
            o += 3
    return bytes(out)


def _draw_rect_border(canvas, cw, ch, x, y, rw, rh, color, thickness=2):
    """Draws a crisp rectangular outline inside (x, y, rw, rh)."""
    t = max(1, min(thickness, rw // 2, rh // 2))
    png.fill_rect(canvas, cw, ch, x, y, rw, t, color)
    png.fill_rect(canvas, cw, ch, x, y + rh - t, rw, t, color)
    png.fill_rect(canvas, cw, ch, x, y, t, rh, color)
    png.fill_rect(canvas, cw, ch, x + rw - t, y, t, rh, color)


def render_sprite_sheet(dds_path, out_path, atlas_name, cols=16, rows=16, target_size=1024,
                        marked_cells=None, title_extra=''):
    """Decodes `dds_path` and writes a numbered sprite sheet PNG to `out_path`.
    If `marked_cells` (set of cell indices) is given, highlights those cells with a bright border."""
    mw, mh, rgba = read_dds_bc7_mip(dds_path, target_size=target_size)
    rgb = _composite_checker(mw, mh, rgba)

    header_h = 34
    cw = mw
    ch = header_h + mh
    canvas = bytearray(cw * ch * 3)
    png.fill_rect(canvas, cw, ch, 0, 0, cw, header_h, (22, 26, 34))
    title = '%s  (%dx%d grid, Array offset 0..%d)%s' % (
        atlas_name, cols, rows, cols * rows - 1, ('  ' + title_extra) if title_extra else '')
    png.draw_text(canvas, cw, ch, 10, 10, title[:140], (240, 245, 255), scale=2)
    png.paste(canvas, cw, ch, rgb, mw, mh, 0, header_h)

    # Draw subtle cell grid lines and Array offset numbers
    cell_w = mw / float(cols)
    cell_h = mh / float(rows)
    grid_col = (72, 82, 98)
    for c in range(1, cols):
        gx = int(round(c * cell_w))
        png.fill_rect(canvas, cw, ch, gx, header_h, 1, mh, grid_col)
    for r in range(1, rows):
        gy = header_h + int(round(r * cell_h))
        png.fill_rect(canvas, cw, ch, 0, gy, mw, 1, grid_col)

    marked = set(marked_cells) if marked_cells else set()
    border_t = 3 if cell_w >= 120 else 2

    for r in range(rows):
        for c in range(cols):
            idx = r * cols + c
            x0 = int(round(c * cell_w))
            y0 = header_h + int(round(r * cell_h))
            x1 = int(round((c + 1) * cell_w))
            y1 = header_h + int(round((r + 1) * cell_h))
            is_marked = idx in marked
            if is_marked:
                _draw_rect_border(canvas, cw, ch, x0 + 1, y0 + 1, max(2, x1 - x0 - 1), max(2, y1 - y0 - 1),
                                  (60, 235, 255), thickness=border_t)
            label = str(idx)
            lw = len(label) * 6 + 4
            if cell_w >= lw + 2 and cell_h >= 12:
                pill_bg = (15, 70, 95) if is_marked else (10, 12, 16)
                pill_fg = (255, 255, 255) if is_marked else (255, 225, 110)
                ox = border_t + 1 if is_marked else 1
                png.fill_rect(canvas, cw, ch, x0 + ox, y0 + ox, lw, 10, pill_bg)
                png.draw_text(canvas, cw, ch, x0 + ox + 2, y0 + ox + 1, label, pill_fg, scale=1)

    Path(out_path).parent.mkdir(parents=True, exist_ok=True)
    png.save(str(out_path), cw, ch, bytes(canvas))
    return Path(out_path)


def _find_atlas_files(ctx, wanted=None):
    """Finds atlas materials (Atlas_D_01..G_01 and any custom mod atlases) in the installed game/mod.
    Returns list of (material_name, dds_path)."""
    fs = CaseInsensitiveFs()
    roots = []
    if ctx.game_content:
        roots.append(str(ctx.game_content))
    if ctx.config:
        _, content = ctx.scripts_and_content()
        roots.append(str(content))

    mats = {}
    for base in roots:
        data = inside(Path(base), 'Data')
        if not data.is_dir():
            continue
        for p in sorted(data.rglob('*.sbc')):
            try:
                with open(p, 'rb') as f:
                    if b'<TransparentMaterial' not in f.read():
                        continue
                root_el = ET.parse(p).getroot()
            except (ET.ParseError, OSError):
                continue
            for tm in root_el.iter():
                if tm.tag.rsplit('}', 1)[-1] != 'TransparentMaterial':
                    continue
                ident = None
                tex = ''
                for ch in tm:
                    t = ch.tag.rsplit('}', 1)[-1]
                    if t == 'Id':
                        ident = ch
                    elif t == 'Texture':
                        tex = (ch.text or '').strip()
                if ident is None or not tex:
                    continue
                sub = (ident.get('Subtype') or ident.findtext('SubtypeId') or '').strip()
                if sub:
                    mats[sub] = tex

    def _resolve(tex):
        for base in reversed(roots):
            found = fs.find(base, tex)
            if found:
                return found
        return None

    if wanted:
        by_lower = {k.lower(): k for k in mats}
        key = by_lower.get(wanted.lower())
        if not key:
            raise Fail("atlas material '%s' not found in TransparentMaterials (game atlases: Atlas_D_01, Atlas_E_01, Atlas_F_01, Atlas_G_01)" % wanted)
        path = _resolve(mats[key])
        if not path:
            raise Fail("texture '%s' for material '%s' not found" % (mats[key], key))
        return [(key, path)]

    # Default: all standard particle atlases (Atlas_D_01, Atlas_E_01, Atlas_F_01, Atlas_G_01)
    found = []
    for name in sorted(mats):
        if name.startswith('Atlas_') and name.endswith('_01'):
            p = _resolve(mats[name])
            if p:
                found.append((name, p))
    if not found:
        raise Fail('no particle atlas textures found in game Content/Textures/Particles')
    return found


def _render_job(args):
    dds_path, out_path, name, cols, rows, target_size, marked, title_extra = args
    render_sprite_sheet(dds_path, out_path, name, cols=cols, rows=rows, target_size=target_size,
                        marked_cells=marked, title_extra=title_extra)
    return name, cols, rows, str(out_path)


def _format_cell_ranges(cells):
    """Formats sorted cell ints compactly, e.g. [0,1,2,3,7] -> '0..3, 7'."""
    nums = sorted(set(cells))
    if not nums:
        return ''
    ranges = []
    start = prev = nums[0]
    for n in nums[1:]:
        if n == prev + 1:
            prev = n
        else:
            ranges.append(str(start) if start == prev else '%d..%d' % (start, prev))
            start = prev = n
    ranges.append(str(start) if start == prev else '%d..%d' % (start, prev))
    return ', '.join(ranges)


def _effect_sprite_groups(pe):
    """Extracts enabled GPU emitter sprite usage from a <ParticleEffect> element.
    Returns ordered dict: (material, cols, rows) -> list of (emitter_name, offset, modulo)."""
    from . import particles
    groups = {}
    gens_el = particles._child(pe, 'ParticleGenerations')
    if gens_el is None:
        return groups
    for idx, g in enumerate(particles._children(gens_el, 'ParticleGeneration'), 1):
        if (particles._text(g, 'GenerationType') or 'CPU') != 'GPU':
            continue
        props_el = particles._child(g, 'Properties')
        pmap = {}
        if props_el is not None:
            for p in particles._children(props_el, 'Property'):
                pn = p.get('Name') or ''
                if pn in ('Enabled', 'Material', 'Array size', 'Array offset', 'Array modulo'):
                    pmap[pn] = particles.parse_property(p, particles.GPU_PROPS)

        def _val(pn):
            pr = pmap.get(pn)
            return pr['value'] if (pr and not pr['malformed']) else particles.GPU_DEFAULTS[pn]

        if not _val('Enabled'):
            continue
        gname = (g.get('Name') or ('Emitter_%d' % idx)).strip()
        mat = _val('Material')
        asize = _val('Array size')
        cols = max(1, min(63, int(round(asize[0]))))
        rows = max(1, min(63, int(round(asize[1]))))
        offset = max(0, int(_val('Array offset')))
        modulo = max(1, int(_val('Array modulo')))
        groups.setdefault((mat, cols, rows), []).append((gname, offset, modulo))
    return groups


def cmd_sprites(argv):
    target = None
    cols, rows = 16, 16
    grid_forced = False
    out_dir = None
    size = 1024
    i = 0
    while i < len(argv):
        a = argv[i]
        if a in ('--grid', '--out', '--size'):
            if i + 1 >= len(argv):
                raise Fail('missing value for %s' % a)
            val = argv[i + 1]
            if a == '--grid':
                parts = val.lower().split('x')
                if len(parts) != 2 or not parts[0].isdigit() or not parts[1].isdigit():
                    raise Fail('--grid must be <cols>x<rows>, e.g. 16x16 or 32x32')
                cols, rows = int(parts[0]), int(parts[1])
                if not (1 <= cols <= 63 and 1 <= rows <= 63):
                    raise Fail('--grid dimensions must be 1..63')
                grid_forced = True
            elif a == '--out':
                out_dir = Path(val)
            elif a == '--size':
                try:
                    size = int(val)
                except ValueError:
                    raise Fail('--size must be an integer (e.g. 512, 1024, 2048)')
            i += 2
        elif a.startswith('-'):
            raise Fail('unknown option %s (see setk effect help)' % a)
        elif target is None:
            target = a
            i += 1
        else:
            raise Fail('unexpected argument %s' % a)

    ctx = Context().need_game()
    if out_dir is None:
        out_dir = (ctx.root / 'out' / 'effect-sprites') if ctx.config else (kit_out() / 'effect-sprites')
    out_dir.mkdir(parents=True, exist_ok=True)

    # Check if target is an effect name (when not matching a TransparentMaterial atlas)
    effect_mode = False
    if target is not None:
        try:
            atlases = _find_atlas_files(ctx, wanted=target)
        except Fail:
            from . import particles
            pe, _, _ = particles.load_effect_element(ctx, target)
            if pe is None:
                near = particles._suggest_effects(ctx, target)
                hint = ' (close effects: %s)' % ', '.join(near) if near else ''
                raise Fail("'%s' is neither an atlas material (Atlas_D_01..G_01) nor a particle effect%s" % (target, hint))
            effect_mode = True
            ename = particles._effect_subtype(pe)
            groups = _effect_sprite_groups(pe)
            if not groups:
                print("effect '%s' has no enabled GPU emitters" % ename)
                return 0
            safe_ename = ''.join(ch if ch.isalnum() or ch in '._-' else '_' for ch in ename)
            jobs = []
            meta = []
            for (mat, gc, gr), items in groups.items():
                _, dds_path = _find_atlas_files(ctx, wanted=mat)[0]
                marked = set()
                desc_parts = []
                for gname, off, mod in items:
                    cells = [c for c in range(off, off + mod) if 0 <= c < gc * gr]
                    marked.update(cells)
                    cstr = str(off) if mod <= 1 else '%d..%d' % (off, off + mod - 1)
                    desc_parts.append('%s: %s' % (gname, cstr))
                sheet_size = max(size, 2048) if max(gc, gr) > 16 else size
                out_path = str(out_dir / ('%s_%s_%dx%d.png' % (safe_ename, mat, gc, gr)))
                jobs.append((dds_path, out_path, mat, gc, gr, sheet_size, marked, '[%s]' % ename))
                meta.append((mat, gc, gr, out_path, _format_cell_ranges(marked), '; '.join(desc_parts)))

            if len(jobs) == 1:
                _render_job(jobs[0])
            else:
                workers = min(len(jobs), max(1, (os.cpu_count() or 2) // 2))
                with concurrent.futures.ProcessPoolExecutor(max_workers=workers) as pool:
                    list(pool.map(_render_job, jobs))

            for mat, gc, gr, path, cell_summary, desc in meta:
                print('%s (%dx%d, cells %s): %s' % (mat, gc, gr, cell_summary, path))
                print('  %s' % desc)
            return 0
    else:
        atlases = _find_atlas_files(ctx, wanted=None)

    if not effect_mode:
        # Use 2048px when user requests a 32-cell grid so cell numbers remain legible
        if max(cols, rows) > 16 and size < 2048:
            size = 2048
        jobs = [
            (dds_path, str(out_dir / ('%s_%dx%d.png' % (name, cols, rows))), name, cols, rows, size, None, '')
            for name, dds_path in atlases
        ]
        if len(jobs) == 1:
            results = [_render_job(jobs[0])]
        else:
            workers = min(len(jobs), max(1, (os.cpu_count() or 2) // 2))
            with concurrent.futures.ProcessPoolExecutor(max_workers=workers) as pool:
                results = list(pool.map(_render_job, jobs))
        for name, gc, gr, path in results:
            print('%s (%dx%d): %s' % (name, gc, gr, path))
        return 0
