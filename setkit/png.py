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


def save(path, width, height, rgb):
    def chunk(kind, data):
        return struct.pack('>I', len(data)) + kind + data + struct.pack('>I', zlib.crc32(kind + data))
    lines = b''.join(b'\0' + rgb[y * width * 3:(y + 1) * width * 3] for y in range(height))
    with open(path, 'wb') as f:
        f.write(b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', width, height, 8, 2, 0, 0, 0))
                + chunk(b'IDAT', zlib.compress(lines, 6)) + chunk(b'IEND', b''))


def load(path):
    """(width, height, rgb) of an 8-bit RGB or RGBA PNG, as the game writes them."""
    with open(path, 'rb') as f:
        data = f.read()
    if not data.endswith(b'IEND\xaeB`\x82'):
        raise ValueError('incomplete PNG')
    width, height, depth, kind, _, _, interlaced = struct.unpack('>IIBBBBB', data[16:29])
    if depth != 8 or kind not in (2, 6) or interlaced:
        raise ValueError('unsupported PNG')
    packed, at = b'', 8
    while at < len(data):
        size, name = struct.unpack('>I4s', data[at:at + 8])
        if name == b'IDAT':
            packed += data[at + 8:at + 8 + size]
        at += size + 12
    raw, n = zlib.decompress(packed), 3 if kind == 2 else 4
    stride, above, rows = width * n, bytearray(width * n), []
    for y in range(height):
        start = y * (stride + 1)
        method, line = raw[start], bytearray(raw[start + 1:start + 1 + stride])
        if method == 2:
            line = bytearray((v + a) & 255 for v, a in zip(line, above))
        elif method:
            for i in range(stride):
                left, up, corner = (line[i - n], above[i], above[i - n]) if i >= n else (0, above[i], 0)
                if method == 1:
                    guess = left
                elif method == 3:
                    guess = (left + up) // 2
                else:
                    a, b, c = abs(up - corner), abs(left - corner), abs(left + up - 2 * corner)
                    guess = left if a <= b and a <= c else up if b <= c else corner
                line[i] = (line[i] + guess) & 255
        above = line
        if n == 4:
            rgb = bytearray(width * 3)
            rgb[0::3], rgb[1::3], rgb[2::3] = line[0::4], line[1::4], line[2::4]
            line = rgb
        rows.append(bytes(line))
    return width, height, b''.join(rows)
