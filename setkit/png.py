"""Screenshots as PNG, with nothing but the standard library."""
import struct
import zlib


def shrink(width, height, rgb, scale):
    """Box-averaged to scale times the size."""
    if scale >= 1:
        return width, height, rgb
    w, h = max(1, int(width * scale)), max(1, int(height * scale))
    columns = [range(x * width // w * 3, max(x * width // w + 1, (x + 1) * width // w) * 3, 3) for x in range(w)]
    out = bytearray(w * h * 3)
    o = 0
    for y in range(h):
        y0 = y * height // h
        rows = [rgb[r * width * 3:(r + 1) * width * 3] for r in range(y0, max(y0 + 1, (y + 1) * height // h))]
        for column in columns:
            n = len(column) * len(rows)
            for c in range(3):
                out[o] = sum(row[i + c] for row in rows for i in column) // n
                o += 1
    return w, h, bytes(out)


def _chunk(kind, data):
    return struct.pack('>I', len(data)) + kind + data + struct.pack('>I', zlib.crc32(kind + data) & 0xffffffff)


def _scanlines(width, height, rgb, sub_filter=False):
    stride = width * 3
    if not sub_filter:
        return b''.join(b'\0' + rgb[y * stride:(y + 1) * stride] for y in range(height))
    rows = []
    for y in range(height):
        row = rgb[y * stride:(y + 1) * stride]
        filtered = bytearray(stride + 1)
        filtered[0] = 1  # PNG Sub filter: much better zlib compression on smooth gradients
        filtered[1:4] = row[0:3]
        for i in range(3, stride):
            filtered[i + 1] = (row[i] - row[i - 3]) & 255
        rows.append(bytes(filtered))
    return b''.join(rows)


def save(path, width, height, rgb):
    with open(path, 'wb') as f:
        f.write(b'\x89PNG\r\n\x1a\n' + _chunk(b'IHDR', struct.pack('>IIBBBBB', width, height, 8, 2, 0, 0, 0))
                + _chunk(b'IDAT', zlib.compress(_scanlines(width, height, rgb), 6)) + _chunk(b'IEND', b''))


def encode_apng(width, height, frames, delay_num=1, delay_den=20, compress_level=9, sub_filter=True):
    """Encodes an Animated PNG (APNG) in 24-bit RGB and returns bytes."""
    if not frames:
        raise ValueError('no frames for APNG')
    out = [
        b'\x89PNG\r\n\x1a\n',
        _chunk(b'IHDR', struct.pack('>IIBBBBB', width, height, 8, 2, 0, 0, 0)),
        _chunk(b'acTL', struct.pack('>II', len(frames), 0)),
    ]
    seq = 0
    for idx, rgb in enumerate(frames):
        out.append(_chunk(b'fcTL', struct.pack('>IIIIIHHBB', seq, width, height, 0, 0, delay_num, delay_den, 0, 0)))
        seq += 1
        packed = zlib.compress(_scanlines(width, height, rgb, sub_filter=sub_filter), compress_level)
        if idx == 0:
            out.append(_chunk(b'IDAT', packed))
        else:
            out.append(_chunk(b'fdAT', struct.pack('>I', seq) + packed))
            seq += 1
    out.append(_chunk(b'IEND', b''))
    return b''.join(out)


def save_apng(path, width, height, frames, delay_num=1, delay_den=20, compress_level=9):
    """Animated PNG (APNG) in 24-bit RGB, supported by every modern browser, stdlib only."""
    with open(path, 'wb') as f:
        f.write(encode_apng(width, height, frames, delay_num=delay_num, delay_den=delay_den, compress_level=compress_level))


def crop(width, height, rgb, x, y, cw, ch):
    """Extracts a (cw, ch) rectangle at (x, y), clamped to bounds."""
    x = max(0, min(x, width - 1))
    y = max(0, min(y, height - 1))
    cw = max(1, min(cw, width - x))
    ch = max(1, min(ch, height - y))
    stride = width * 3
    x3, cw3 = x * 3, cw * 3
    return cw, ch, b''.join(rgb[r * stride + x3:r * stride + x3 + cw3] for r in range(y, y + ch))


def resize(width, height, rgb, new_w, new_h):
    """Fast box/point resize to (new_w, new_h)."""
    if width == new_w and height == new_h:
        return width, height, rgb
    stride = width * 3
    if new_w < width and new_h < height:
        # 2x2-style fast area sample (max 2x2 taps per output pixel: crisp and fast in pure Python)
        xs = [(x * width // new_w * 3, min(width - 1, (x * width // new_w) + 1) * 3) for x in range(new_w)]
        out = bytearray(new_w * new_h * 3)
        o = 0
        for y in range(new_h):
            y0 = y * height // new_h
            y1 = min(height - 1, y0 + 1)
            r0 = rgb[y0 * stride:(y0 + 1) * stride]
            r1 = rgb[y1 * stride:(y1 + 1) * stride]
            for x0, x1 in xs:
                out[o] = (r0[x0] + r0[x1] + r1[x0] + r1[x1]) >> 2
                out[o + 1] = (r0[x0 + 1] + r0[x1 + 1] + r1[x0 + 1] + r1[x1 + 1]) >> 2
                out[o + 2] = (r0[x0 + 2] + r0[x1 + 2] + r1[x0 + 2] + r1[x1 + 2]) >> 2
                o += 3
        return new_w, new_h, bytes(out)
    xs = [x * width // new_w * 3 for x in range(new_w)]
    out = bytearray(new_w * new_h * 3)
    o = 0
    for y in range(new_h):
        row = rgb[(y * height // new_h) * stride:(y * height // new_h + 1) * stride]
        for sx in xs:
            out[o:o + 3] = row[sx:sx + 3]
            o += 3
    return new_w, new_h, bytes(out)


def fill_rect(canvas, cw, ch, x, y, rw, rh, color):
    """Fills a rectangle in a mutable RGB bytearray canvas."""
    x0, y0 = max(0, x), max(0, y)
    x1, y1 = min(cw, x + rw), min(ch, y + rh)
    if x0 >= x1 or y0 >= y1:
        return
    bar = bytes(color) * (x1 - x0)
    stride = cw * 3
    a, b = x0 * 3, x1 * 3
    for row in range(y0, y1):
        base = row * stride
        canvas[base + a:base + b] = bar


def paste(canvas, cw, ch, src, sw, sh, dx, dy):
    """Blits an RGB buffer onto a mutable RGB bytearray canvas."""
    x0, y0 = max(0, dx), max(0, dy)
    x1, y1 = min(cw, dx + sw), min(ch, dy + sh)
    if x0 >= x1 or y0 >= y1:
        return
    c_stride, s_stride = cw * 3, sw * 3
    sx0, copy_len = (x0 - dx) * 3, (x1 - x0) * 3
    dx0 = x0 * 3
    for row in range(y0, y1):
        sb = (row - dy) * s_stride + sx0
        cb = row * c_stride + dx0
        canvas[cb:cb + copy_len] = src[sb:sb + copy_len]


# Compact 5x7 bitmap font (each glyph is 7 rows of 5-bit masks, MSB on the left).
_FONT = {
    ' ': (0, 0, 0, 0, 0, 0, 0),
    '!': (4, 4, 4, 4, 4, 0, 4),
    '"': (10, 10, 0, 0, 0, 0, 0),
    '#': (10, 31, 10, 10, 31, 10, 0),
    '%': (25, 26, 4, 8, 11, 19, 0),
    '(': (2, 4, 8, 8, 8, 4, 2),
    ')': (8, 4, 2, 2, 2, 4, 8),
    '*': (0, 10, 4, 31, 4, 10, 0),
    '+': (0, 4, 4, 31, 4, 4, 0),
    ',': (0, 0, 0, 0, 0, 4, 8),
    '-': (0, 0, 0, 31, 0, 0, 0),
    '.': (0, 0, 0, 0, 0, 12, 12),
    '/': (1, 2, 2, 4, 8, 8, 16),
    '0': (14, 17, 19, 21, 25, 17, 14),
    '1': (4, 12, 4, 4, 4, 4, 14),
    '2': (14, 17, 1, 6, 8, 16, 31),
    '3': (30, 1, 1, 14, 1, 1, 30),
    '4': (2, 6, 10, 18, 31, 2, 2),
    '5': (31, 16, 30, 1, 1, 17, 14),
    '6': (6, 8, 16, 30, 17, 17, 14),
    '7': (31, 1, 2, 4, 8, 8, 8),
    '8': (14, 17, 17, 14, 17, 17, 14),
    '9': (14, 17, 17, 15, 1, 2, 12),
    ':': (0, 12, 12, 0, 12, 12, 0),
    ';': (0, 12, 12, 0, 12, 4, 8),
    '<': (2, 4, 8, 16, 8, 4, 2),
    '=': (0, 0, 31, 0, 31, 0, 0),
    '>': (8, 4, 2, 1, 2, 4, 8),
    '?': (14, 17, 1, 2, 4, 0, 4),
    'A': (14, 17, 17, 31, 17, 17, 17),
    'B': (30, 17, 17, 30, 17, 17, 30),
    'C': (14, 17, 16, 16, 16, 17, 14),
    'D': (28, 18, 17, 17, 17, 18, 28),
    'E': (31, 16, 16, 30, 16, 16, 31),
    'F': (31, 16, 16, 30, 16, 16, 16),
    'G': (14, 17, 16, 23, 17, 17, 14),
    'H': (17, 17, 17, 31, 17, 17, 17),
    'I': (14, 4, 4, 4, 4, 4, 14),
    'J': (7, 2, 2, 2, 2, 18, 12),
    'K': (17, 18, 20, 24, 20, 18, 17),
    'L': (16, 16, 16, 16, 16, 16, 31),
    'M': (17, 27, 21, 21, 17, 17, 17),
    'N': (17, 25, 21, 19, 17, 17, 17),
    'O': (14, 17, 17, 17, 17, 17, 14),
    'P': (30, 17, 17, 30, 16, 16, 16),
    'Q': (14, 17, 17, 17, 21, 18, 13),
    'R': (30, 17, 17, 30, 20, 18, 17),
    'S': (15, 16, 16, 14, 1, 1, 30),
    'T': (31, 4, 4, 4, 4, 4, 4),
    'U': (17, 17, 17, 17, 17, 17, 14),
    'V': (17, 17, 17, 17, 17, 10, 4),
    'W': (17, 17, 17, 21, 21, 27, 17),
    'X': (17, 17, 10, 4, 10, 17, 17),
    'Y': (17, 17, 10, 4, 4, 4, 4),
    'Z': (31, 1, 2, 4, 8, 16, 31),
    '[': (14, 8, 8, 8, 8, 8, 14),
    ']': (14, 2, 2, 2, 2, 2, 14),
    '_': (0, 0, 0, 0, 0, 0, 31),
    'a': (0, 0, 14, 1, 15, 17, 15),
    'b': (16, 16, 30, 17, 17, 17, 30),
    'c': (0, 0, 14, 16, 16, 16, 14),
    'd': (1, 1, 15, 17, 17, 17, 15),
    'e': (0, 0, 14, 17, 31, 16, 14),
    'f': (6, 8, 28, 8, 8, 8, 8),
    'g': (0, 0, 15, 17, 15, 1, 14),
    'h': (16, 16, 30, 17, 17, 17, 17),
    'i': (4, 0, 12, 4, 4, 4, 14),
    'j': (2, 0, 6, 2, 2, 18, 12),
    'k': (16, 16, 18, 20, 24, 20, 18),
    'l': (12, 4, 4, 4, 4, 4, 14),
    'm': (0, 0, 26, 21, 21, 21, 17),
    'n': (0, 0, 30, 17, 17, 17, 17),
    'o': (0, 0, 14, 17, 17, 17, 14),
    'p': (0, 0, 30, 17, 30, 16, 16),
    'q': (0, 0, 15, 17, 15, 1, 1),
    'r': (0, 0, 22, 24, 16, 16, 16),
    's': (0, 0, 15, 16, 14, 1, 30),
    't': (8, 8, 28, 8, 8, 8, 6),
    'u': (0, 0, 17, 17, 17, 17, 15),
    'v': (0, 0, 17, 17, 17, 10, 4),
    'w': (0, 0, 17, 17, 21, 21, 10),
    'x': (0, 0, 17, 10, 4, 10, 17),
    'y': (0, 0, 17, 17, 15, 1, 14),
    'z': (0, 0, 31, 2, 4, 8, 31),
    '|': (4, 4, 4, 4, 4, 4, 4),
    '~': (0, 0, 8, 21, 2, 0, 0),
}


def draw_text(canvas, cw, ch, x, y, text, color=(240, 240, 240), scale=2):
    """Draws ASCII text onto a mutable RGB bytearray canvas using the built-in 5x7 font."""
    cx = x
    step = 6 * scale
    for ch_ in text:
        glyph = _FONT.get(ch_) or _FONT.get(ch_.upper()) or _FONT['?']
        for gy, bits in enumerate(glyph):
            if not bits:
                continue
            for gx in range(5):
                if bits & (16 >> gx):
                    fill_rect(canvas, cw, ch, cx + gx * scale, y + gy * scale, scale, scale, color)
        cx += step
    return cx - x


def _unfilter_rgb(raw, width, height, n):
    """Unfilters decompressed PNG scanlines into tightly packed 24-bit RGB bytes."""
    stride, above, rows = width * n, bytearray(width * n), []
    _abs = abs
    for y in range(height):
        start = y * (stride + 1)
        method = raw[start]
        line = bytearray(raw[start + 1:start + 1 + stride])
        if method == 0:
            pass
        elif method == 1:
            for i in range(n, stride):
                line[i] = (line[i] + line[i - n]) & 255
        elif method == 2:
            line = bytearray((v + a) & 255 for v, a in zip(line, above))
        elif method == 3:
            for i in range(n):
                line[i] = (line[i] + (above[i] >> 1)) & 255
            for i in range(n, stride):
                line[i] = (line[i] + ((line[i - n] + above[i]) >> 1)) & 255
        else:
            for i in range(n):
                line[i] = (line[i] + above[i]) & 255
            for i in range(n, stride):
                left = line[i - n]
                up = above[i]
                corner = above[i - n]
                p = left + up - corner
                pa = _abs(p - left)
                pb = _abs(p - up)
                pc = _abs(p - corner)
                line[i] = (line[i] + (left if pa <= pb and pa <= pc else up if pb <= pc else corner)) & 255
        above = line
        if n == 4:
            rgb = bytearray(width * 3)
            rgb[0::3], rgb[1::3], rgb[2::3] = line[0::4], line[1::4], line[2::4]
            line = rgb
        rows.append(bytes(line))
    return b''.join(rows)


def load(path):
    """(width, height, rgb) of an 8-bit RGB or RGBA PNG, as the game writes them."""
    with open(path, 'rb') as f:
        data = f.read()
    if not data.endswith(b'IEND\xaeB`\x82'):
        raise ValueError('incomplete PNG')
    width, height, depth, kind, _, _, interlaced = struct.unpack('>IIBBBBB', data[16:29])
    if depth != 8 or kind not in (2, 6) or interlaced:
        raise ValueError('unsupported PNG')
    packed, at = [], 8
    while at < len(data):
        size, name = struct.unpack('>I4s', data[at:at + 8])
        if name == b'IDAT':
            packed.append(data[at + 8:at + 8 + size])
        at += size + 12
    raw, n = zlib.decompress(b''.join(packed)), 3 if kind == 2 else 4
    return width, height, _unfilter_rgb(raw, width, height, n)


def load_apng(path):
    """Decodes an 8-bit RGB/RGBA APNG (or plain PNG) -> (width, height, [(delay_sec, rgb), ...])."""
    with open(path, 'rb') as f:
        data = f.read()
    if not data.startswith(b'\x89PNG\r\n\x1a\n') or not data.endswith(b'IEND\xaeB`\x82'):
        raise ValueError('incomplete PNG')
    width, height, depth, kind, _, _, interlaced = struct.unpack('>IIBBBBB', data[16:29])
    if depth != 8 or kind not in (2, 6) or interlaced:
        raise ValueError('unsupported PNG')
    n = 3 if kind == 2 else 4

    at = 8
    idat_chunks = []
    frame_defs = []  # list of (fcTL_tuple, [zlib_bytes, ...])
    cur_fctl = None
    cur_chunks = []
    seen_fdat = False
    while at < len(data):
        size, name = struct.unpack('>I4s', data[at:at + 8])
        payload = data[at + 8:at + 8 + size]
        at += size + 12
        if name == b'fcTL':
            if cur_fctl is not None and cur_chunks:
                frame_defs.append((cur_fctl, cur_chunks))
            cur_fctl = struct.unpack('>IIIIIHHBB', payload)
            cur_chunks = []
        elif name == b'IDAT':
            idat_chunks.append(payload)
            if cur_fctl is not None:
                cur_chunks.append(payload)
        elif name == b'fdAT':
            seen_fdat = True
            if cur_fctl is not None:
                cur_chunks.append(payload[4:])  # skip 4-byte sequence number
        elif name == b'IEND':
            if cur_fctl is not None and cur_chunks:
                frame_defs.append((cur_fctl, cur_chunks))
            break

    if not frame_defs or (not seen_fdat and len(frame_defs) <= 1):
        rgb = _unfilter_rgb(zlib.decompress(b''.join(idat_chunks)), width, height, n)
        delay = 0.0
        if frame_defs:
            _, _, _, _, _, d_num, d_den, _, _ = frame_defs[0][0]
            delay = d_num / float(d_den or 100)
        return width, height, [(delay, rgb)]

    canvas = bytearray(width * height * 3)
    frames = []
    for fctl, chunks in frame_defs:
        _, fw, fh, fx, fy, d_num, d_den, dispose_op, _blend_op = fctl
        delay = d_num / float(d_den or 100)
        prev = bytes(canvas) if dispose_op == 2 else None
        raw = zlib.decompress(b''.join(chunks))
        frgb = _unfilter_rgb(raw, fw, fh, n)
        if fw == width and fh == height and fx == 0 and fy == 0:
            canvas[:] = frgb
        else:
            paste(canvas, width, height, frgb, fw, fh, fx, fy)
        frames.append((delay, bytes(canvas)))
        if dispose_op == 1:
            fill_rect(canvas, width, height, fx, fy, fw, fh, (0, 0, 0))
        elif dispose_op == 2 and prev is not None:
            canvas[:] = prev
    return width, height, frames
