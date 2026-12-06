"""setk version    print the kit's version and the game version it was tested on."""
import json
import os
import struct
from pathlib import Path

from .common import Context, Fail, kit_out, read_text, write_text

VERSION = '1.2.0'
GAME_VERSION = '1.211.019'


def parse(text):
    return tuple(int(part) for part in text.split('.'))


def _read_se_version(dll):
    """Read SpaceEngineersGame.SE_VERSION from SpaceEngineers.Game.dll's CLI metadata."""
    try:
        data = Path(dll).read_bytes()
        if data[:2] != b'MZ':
            return ''
        pe = struct.unpack_from('<I', data, 0x3c)[0]
        if data[pe:pe + 4] != b'PE\0\0':
            return ''
        nsec = struct.unpack_from('<H', data, pe + 6)[0]
        opt, opt_sz = pe + 24, struct.unpack_from('<H', data, pe + 20)[0]
        magic = struct.unpack_from('<H', data, opt)[0]
        dd_off = opt + (112 if magic == 0x20b else 96)
        cli_rva = struct.unpack_from('<I', data, dd_off + 14 * 8)[0]
        if not cli_rva:
            return ''
        secs = [struct.unpack_from('<IIII', data, opt + opt_sz + i * 40 + 8) for i in range(nsec)]

        def rva2off(rva):
            for vsz, va, rsz, rp in secs:
                if va <= rva < va + max(vsz, rsz):
                    return rp + (rva - va)
            raise ValueError(rva)

        md = rva2off(struct.unpack_from('<I', data, rva2off(cli_rva) + 8)[0])
        if data[md:md + 4] != b'BSJB':
            return ''
        vlen = struct.unpack_from('<I', data, md + 12)[0]
        p = md + 16 + vlen + 2
        nstreams = struct.unpack_from('<H', data, p)[0]
        p += 2
        streams = {}
        for _ in range(nstreams):
            off, sz = struct.unpack_from('<II', data, p)
            p += 8
            end = data.index(b'\0', p)
            streams[data[p:end].decode('ascii')] = (md + off, sz)
            p = (end + 4) & ~3
        t_off = (streams.get('#~') or streams['#-'])[0]
        s_off, b_off = streams['#Strings'][0], streams['#Blob'][0]
        heap = data[t_off + 6]
        str_sz = 4 if heap & 1 else 2
        guid_sz = 4 if heap & 2 else 2
        blob_sz = 4 if heap & 4 else 2
        valid = struct.unpack_from('<Q', data, t_off + 8)[0]
        pos, counts = t_off + 24, {}
        for i in range(64):
            if valid & (1 << i):
                counts[i] = struct.unpack_from('<I', data, pos)[0]
                pos += 4
        if heap & 0x40:
            pos += 4

        def idx(t):
            return 4 if counts.get(t, 0) >= 65536 else 2

        def cidx(ts, bits):
            return 4 if max(counts.get(t, 0) for t in ts) >= (1 << (16 - bits)) else 2

        tdr_sz = cidx((2, 1, 0x1b), 2)
        hc_sz = cidx((4, 8, 0x17), 2)
        f_idx = idx(4)
        sizes = {
            0: 2 + str_sz + guid_sz * 3,
            1: cidx((0, 0x1a, 0x23, 1), 2) + str_sz * 2,
            2: 4 + str_sz * 2 + tdr_sz + f_idx + idx(6),
            3: f_idx,
            4: 2 + str_sz + blob_sz,
            5: idx(6),
            6: 4 + 2 + 2 + str_sz + blob_sz + idx(8),
            7: idx(8),
            8: 2 + 2 + str_sz,
            9: idx(2) + tdr_sz,
            10: cidx((2, 1, 0x1a, 6, 0x1b), 3) + str_sz + blob_sz,
            11: 2 + hc_sz + blob_sz,
        }
        offsets = {}
        for i in range(12):
            if i in counts:
                offsets[i] = pos
                pos += counts[i] * sizes[i]
        fmt_s = '<I' if str_sz == 4 else '<H'
        fmt_b = '<I' if blob_sz == 4 else '<H'
        fmt_f = '<I' if f_idx == 4 else '<H'
        fmt_hc = '<I' if hc_sz == 4 else '<H'

        td_off, td_sz, td_count = offsets[2], sizes[2], counts[2]
        fl_col = 4 + str_sz * 2 + tdr_sz
        field_start = field_end = None
        for rid in range(1, td_count + 1):
            row = td_off + (rid - 1) * td_sz
            ni = struct.unpack_from(fmt_s, data, row + 4)[0]
            if data[s_off + ni:s_off + ni + 19] != b'SpaceEngineersGame\0':
                continue
            nsi = struct.unpack_from(fmt_s, data, row + 4 + str_sz)[0]
            if data[s_off + nsi:s_off + nsi + 20] != b'SpaceEngineers.Game\0':
                continue
            field_start = struct.unpack_from(fmt_f, data, row + fl_col)[0]
            field_end = (struct.unpack_from(fmt_f, data, row + td_sz + fl_col)[0]
                         if rid < td_count else counts[4] + 1)
            break
        if field_start is None:
            return ''

        f_off, f_sz = offsets[4], sizes[4]
        field_rid = None
        for rid in range(field_start, field_end):
            row = f_off + (rid - 1) * f_sz
            si = struct.unpack_from(fmt_s, data, row + 2)[0]
            if data[s_off + si:s_off + si + 11] == b'SE_VERSION\0':
                field_rid = rid
                break
        if field_rid is None:
            return ''

        c_off, c_sz, target = offsets[11], sizes[11], field_rid << 2
        for rid in range(1, counts[11] + 1):
            row = c_off + (rid - 1) * c_sz
            if data[row] == 0x08 and struct.unpack_from(fmt_hc, data, row + 2)[0] == target:
                bi = struct.unpack_from(fmt_b, data, row + 2 + hc_sz)[0]
                if data[b_off + bi] == 4:
                    val = struct.unpack_from('<i', data, b_off + bi + 1)[0]
                    if val > 0:
                        return '%d.%03d.%03d' % (val // 1000000, val // 1000 % 1000, val % 1000)
                return ''
        return ''
    except (OSError, ValueError, KeyError, IndexError, struct.error):
        return ''


def installed(bin64=None):
    """The installed game's version (e.g. '1.211.019'), or '' when unavailable."""
    if bin64 is None:
        try:
            bin64 = Context().bin64
        except Fail:
            bin64 = os.environ.get('SETK_BIN64') or ''
    if not bin64:
        return ''
    dll = Path(bin64) / 'SpaceEngineers.Game.dll'
    return _read_se_version(dll) if dll.is_file() else ''


def headline():
    return '%s (Space Engineers %s)' % (VERSION, GAME_VERSION)


def game_status(bin64=None):
    """(installed version, -1|0|1 vs recorded, explanation when they differ)."""
    if bin64 is None:
        try:
            bin64 = Context().bin64
        except Fail:
            bin64 = os.environ.get('SETK_BIN64') or ''
    got = installed(bin64)
    if not got:
        return '', 0, ''
    cur, rec = parse(got), parse(GAME_VERSION)
    if cur > rec:
        from . import update
        eng = update.engine_state(bin64)
        rep = update.report_path(bin64)
        detail = 'engine: %s, report: %s' % (eng, rep) if rep else 'engine: %s' % eng
        return got, 1, "game updated %s -> %s (%s); tell the kit's owner" % (GAME_VERSION, got, detail)
    if cur < rec:
        return got, -1, 'installed game is %s, older than this kit (made for %s): update Space Engineers in Steam' % (got, GAME_VERSION)
    return got, 0, ''


def newer_game(bin64=None):
    """One-line notice when the installed game is newer than GAME_VERSION, else ''."""
    _, rel, note = game_status(bin64)
    return note if rel > 0 else ''


def _noticed_file():
    return kit_out() / 'game' / 'noticed.json'


def _remember_once(key):
    """Returns True the first time key is seen, False afterwards."""
    path = _noticed_file()
    seen = []
    if path.is_file():
        try:
            seen = json.loads(read_text(path))
            if not isinstance(seen, list):
                seen = []
        except (ValueError, OSError):
            seen = []
    if key in seen:
        return False
    seen.append(key)
    try:
        write_text(path, json.dumps(seen[-20:]))
    except OSError:
        pass
    return True


def newer_game_once(bin64=None):
    """One-line notice on the first run after the game or Keen's release changed, else ''."""
    got, rel, note = game_status(bin64)
    lines = []
    if rel > 0 and note and _remember_once('installed:' + got):
        lines.append(note)
    if bin64:
        from . import update
        keen = update.keen_notice(bin64)
        if keen and _remember_once('keen:' + keen.split(',')[0]):
            lines.append(keen)
    return '\n'.join(lines)


def selftest_update_hint(bin64=None):
    """Which line to change when a full selftest passes on a newer game, else ''."""
    got, rel, _ = game_status(bin64)
    if rel > 0:
        return "installed game is %s (recorded: %s); update setkit/version.py: GAME_VERSION = '%s'" % (got, GAME_VERSION, got)
    return ''


def main(argv):
    if argv:
        raise Fail(__doc__)
    print(headline())
    _, _, note = game_status()
    if note:
        print(note)
    return 0
