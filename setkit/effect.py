"""setk effect <command>: find, inspect, copy, view sprites, film, and review Space Engineers visual effects.

usage:
  setk effect find <words> [options]         search game and mod effects (best first, one line each)
  setk effect show <effect> [--all]          show only non-default properties with what they really do
  setk effect copy <effect> <new name>       write a trimmed copy into the mod's Data folder
  setk effect sprites [atlas|effect] [opts]  build numbered sprite sheets (or mark an effect's cells)
  setk effect distort <name> [options]       generate SHIELD distortion .mwm, .dds and .sbc files in the mod
  setk effect film <effect> [options]        film a vanilla or mod particle effect in the real game
  setk effect film --do "<cmds>" [options]   film what a mod does while setk do commands run
  setk effect board <round> [<effect> ...]   film candidate effects and build one reference board page
  setk effect brief <round> [options]        write or show plain-text checkable statements (brief.md) before filming
  setk effect overview <round> [options]     build one labelled overview sheet (key frame per view)
  setk effect page <round> [options]         build a self-contained HTML + H.264 MP4 grid for humans

workflow rules:
  - Write one report.md per round inside its round folder next to its films, and keep index.md short so nobody rereads a growing report.
  - A visual is called right only after a blind review: give a second agent only the round's overview/sheets (not brief.md), ask what each view shows, and then compare its description against the brief.
  - Do NOT open APNG (*_anim.png) films as images: image viewers show only frame 1, which looks like the whole animation. Inspect overview.png first, per-view *_sheet.png only when needed, or setk effect page <round> to watch MP4s.

options for find:
  --limit <n>           max results to print (default: 15)
  --all                 print every matching effect
  --mod / --game        search only mod or only game effects

options for copy:
  --out <file.sbc>      target path (default: Data/Particles_<new name>.sbc; never overwrites)
  --root <mod root>     mod folder (default: nearest setk.ini)

options for sprites:
  --grid <cols>x<rows>  cell grid numbering (default: 16x16)
  --size <px>           decoded mip size in pixels (default: 1024; 2048 for >16 grids)
  --out <dir>           output folder (default: out/effect-sprites)

options for film:
  --do "<cmds>"         run setk do commands from t=0 instead of play <effect> (waits in them are filmed)
  --setup "<cmds>"      setk do commands to run before filming starts (with --do)
  --duration <sec>      clip length in game seconds (default: auto from .sbc, else 3.0)
  --dist <m>            camera distance in metres (default: auto from .sbc)
  --scale <n>           effect UserScale (default: 1)
  --vel <x,y,z>         effect velocity in m/s (default: 0,0,0)
  --block <large|small> reference block size: large (2.5m) or small (0.5m)
  --moments <t1,t2,...> pick sheet frames closest to these seconds, all kept (default: 8 auto moments)
  --panel <WxH>         contact sheet panel size (default: 320x180; without --moments, nearly identical consecutive panels are dropped)
  --still [sec]         also save one full-resolution still PNG (at peak, or closest to sec)
  --realtime            capture live window frames without SyncRendering/-video_record (works on planets; frames not exact)
  --low                 film at low graphics settings (ShaderQuality=0, PostProcessing=False)
  --no-bright           skip the bright-background pass (dark space only)
  --round <name>        write into <out>/<name>/ with manifest.json, overview.png, and short <out>/index.md
                        (views named X and X_off share one crop, so on/off twins show the same area;
                        film X first: an X_off filmed first is not cropped)
  --out <dir>           output folder (default: out/effect-film)
  --name <label>        output filename stem (default: effect name or mod_effect)
  --keep                keep the game running after filming for fast .sbc reload

options for board:
  --image <file>        add a user reference picture to the board (repeatable)
  --out <dir>           HTML page output folder (default: <round>/page)
  --title <text>        HTML page title
  --duration <sec>      clip length per candidate in game seconds
  --dist <m>            camera distance in metres
  --scale <n>           effect UserScale (default: 1)
  --low                 film at low graphics settings
  --no-bright           skip the bright-background pass (dark space only)
  --realtime            capture live window frames without SyncRendering/-video_record
  --keep                keep the game running after the last candidate
  --encoder <name>      ffmpeg H.264 encoder override
  --base <dir>          base rounds folder (default: out/effect-film)

options for brief:
  --add "<stmt>"        append a checkable line to <round>/brief.md (repeatable)
  --file <path>         read lines from a file
  --stdin               read lines from stdin
  --clear               replace existing brief.md
  --out <dir>           base rounds folder (default: out/effect-film)

options for overview:
  --at <spec>           key frame time: <sec> or <view=sec,...> (default: peak per view)
  --panel <WxH>         panel size (default: 320x180)
  --out <file.png>      output path (default: <round>/overview.png)
  --base <dir>          base rounds folder (default: out/effect-film)

options for page:
  --out <dir>           output folder (default: <round>/page)
  --title <text>        HTML page title
  --image <file>        add a user reference picture (repeatable)
  --encoder <name>      ffmpeg H.264 encoder override (default: auto-detect libx264, libopenh264, ...)
  --base <dir>          base rounds folder (default: out/effect-film)

Environment: LIVE_VIDEO_RECORD, LIVE_SYNC_RENDERING, LIVE_HIDE_HUD, LIVE_GFX, LT_NO_PLANET, LIVE_WIDTH, LIVE_HEIGHT, LIVE_FPS (set automatically).
"""
import concurrent.futures
import json
import math
import os
import re
import shutil
import signal
import sys
import threading
import time
import xml.etree.ElementTree as ET
from pathlib import Path

from . import bc7, control, distort, particles, png, visual
from .common import Context, Fail, alone, kit_out, read_text, remove, write_text
from .live import Live

FOV_Y_RAD = math.radians(70.0)
FRAME_RE = re.compile(r'^img_(\d+)\.png$')


# --- effect definition lookup (auto duration & framing) ------------------------------------------

def _iter_particle_sbcs(ctx):
    """Yields particle .sbc files: mod's Data/ first (overrides), then the game's Content/Data/Particles."""
    if ctx.root:
        _, content = ctx.scripts_and_content()
        data = content / 'Data'
        if data.is_dir():
            for p in sorted(data.rglob('*.sbc')):
                yield p
    if ctx.game_content:
        data_dir = Path(ctx.game_content) / 'Data'
        if data_dir.is_dir():
            for p in sorted(data_dir.glob('*Particle*.sbc')):
                yield p
        pdir = data_dir / 'Particles'
        if pdir.is_dir():
            for p in sorted(pdir.glob('*.sbc')):
                yield p


def _max_float_in(elem, tag_names):
    vals = []
    for node in elem.iter():
        if node.tag in tag_names:
            for attr in ('ValueFloat', 'Value'):
                v = node.attrib.get(attr)
                if v:
                    try:
                        vals.append(abs(float(v)))
                    except ValueError:
                        pass
            if node.text and node.text.strip():
                try:
                    vals.append(abs(float(node.text.strip())))
                except ValueError:
                    pass
    return max(vals) if vals else 0.0


def _prop_max(emitter, prop_name):
    for prop in emitter.findall('.//Property'):
        if prop.attrib.get('Name') == prop_name:
            vals = []
            for k in ('ValueFloat', 'ValueInt'):
                if k in prop.attrib:
                    try:
                        vals.append(abs(float(prop.attrib[k])))
                    except ValueError:
                        pass
            for sub in prop.iter():
                if sub.tag in ('ValueFloat', 'ValueVector3', 'X', 'Y', 'Z', 'Value'):
                    if sub.text and sub.text.strip():
                        try:
                            vals.append(abs(float(sub.text.strip())))
                        except ValueError:
                            pass
            if vals:
                return max(vals)
    return 0.0


def find_effect_info(ctx, name):
    """Reads DurationMax, Loop, and rough spatial extent (metres) from .sbc, or None if not found."""
    target = name.lower()
    pat = re.compile(
        r'<ParticleEffect\b[^>]*>.*?(?:Subtype=["\']%s["\']|<SubtypeId>\s*%s\s*</SubtypeId>).*?</ParticleEffect>'
        % (re.escape(name), re.escape(name)),
        re.I | re.S,
    )
    for sbc in _iter_particle_sbcs(ctx):
        try:
            text = read_text(sbc)
        except OSError:
            continue
        if target not in text.lower():
            continue
        # Fast targeted block extraction so 27 MB Particles_B.sbc parses in milliseconds
        idx = text.lower().find(target)
        block = None
        while idx != -1:
            start = text.rfind('<ParticleEffect', 0, idx)
            end = text.find('</ParticleEffect>', idx)
            if start != -1 and end != -1:
                cand = text[start:end + len('</ParticleEffect>')]
                if pat.search(cand):
                    block = cand
                    break
            idx = text.lower().find(target, idx + len(target))
        if not block:
            continue
        try:
            # Strip xsi:type so standalone fragment parses without namespace declaration
            eff = ET.fromstring(re.sub(r'\s+xsi:\w+="[^"]*"', '', block))
        except ET.ParseError:
            continue
        id_el = eff.find('Id')
        sub = (id_el.attrib.get('Subtype') if id_el is not None else None) or eff.findtext('Id/SubtypeId') or name
        dur = float(eff.findtext('DurationMax') or 0.0)
        length = float(eff.findtext('Length') or 0.0)
        loop = (eff.findtext('Loop') or 'false').strip().lower() == 'true'
        extent = 0.0
        for gen in eff.findall('.//ParticleGeneration'):
            r = _prop_max(gen, 'Radius')
            vel = _prop_max(gen, 'Velocity')
            life = _prop_max(gen, 'Life') or 1.0
            off = _prop_max(gen, 'Offset')
            spawn_r = _prop_max(gen, 'SpawnRadius')
            extent = max(extent, r * 2.0 + spawn_r + off + min(vel * min(life, 1.5), 14.0))
        extent = max(1.0, min(extent or 3.0, 22.0))
        return {'name': sub, 'duration_max': dur or length, 'loop': loop, 'extent': extent, 'file': str(sbc)}
    return None


# --- Live wrapper (works with or without a mod setk.ini) -----------------------------------------

class _BareLive(Live):
    """Live session without a mod setk.ini, for filming vanilla game effects from anywhere."""

    def __init__(self, ctx):
        self._bare_ctx = ctx
        super().__init__()

    def context(self):
        return self._bare_ctx

    def __init_subclass__(cls, **kw):
        super().__init_subclass__(**kw)


def _make_live():
    ctx = Context()
    if ctx.config:
        return Live()
    ctx = Context(root=kit_out() / 'film-workspace').need_game(mods=True)
    ctx.root.mkdir(parents=True, exist_ok=True)
    ctx.ini = {'mod': {'name': 'SETestKitFilm', 'folder': 'SETestKitFilm', 'load': 'none'},
               'world': {'name': 'SETestKitFilm'}}
    return _BareLive(ctx)


def _wait_if_played(live):
    """If a player is running Space Engineers outside setk, say so and wait until they close it."""
    told = False
    while live.game.played():
        if not told:
            print('setk: Space Engineers is being played; waiting for it to close...', file=sys.stderr, flush=True)
            told = True
        time.sleep(5)


# --- recording & frame mapping -------------------------------------------------------------------

def _recording_dir(live):
    return live.game.roaming / 'Recording'


def _recorded_frames(rec_dir, ignore=None):
    """Sorted list of (frame_index, Path) for non-empty PNGs in Recording/, skipping any pre-existing names."""
    if not rec_dir.is_dir():
        return []
    skip = ignore or ()
    found = []
    for p in rec_dir.iterdir():
        if p.name in skip:
            continue
        m = FRAME_RE.match(p.name)
        if m:
            try:
                if p.stat().st_size > 64:
                    found.append((int(m.group(1)), p))
            except OSError:
                pass
    found.sort()
    return found


def _clear_recording(rec_dir, remove_dir=False, keep=None):
    """Deletes raw recorded frames (excluding any names in `keep`), and removes empty Recording/ when remove_dir is True."""
    if not rec_dir.is_dir():
        return
    skip = keep or ()
    for p in list(rec_dir.iterdir()):
        if FRAME_RE.match(p.name) and p.name not in skip:
            try:
                p.unlink()
            except OSError:
                pass
    if remove_dir:
        try:
            if not any(rec_dir.iterdir()):
                rec_dir.rmdir()
        except OSError:
            pass


def _do(ctrl, lines):
    """Runs setk do lines and returns (results, outputs_by_say); raises Fail on any error."""
    results = ctrl.run(lines)
    errors = [text for kind, _, text in results if kind in ('err', 'fail')]
    if errors:
        raise Fail('; '.join(errors))
    says = [text for kind, _, text in results if kind == 'say']
    return results, says


def _get_frame(ctrl):
    _, says = _do(ctrl, ['get world frame'])
    for s in says:
        m = re.search(r'frame=(\d+)', s)
        if m:
            return int(m.group(1))
    raise Fail('bridge did not return world frame')


def _wait_chunks(ctrl, seconds, chunk=0.5):
    """Advances game time in small chunks so slow -video_record PNG writes never hit bridge timeout."""
    rem = float(seconds)
    while rem > 0.001:
        step = min(rem, chunk)
        _do(ctrl, ['wait %.3f' % step])
        rem -= step


def _calibrate_offset(ctrl, rec_dir, ignore=None):
    """Returns (gameplay_frame, png_offset) where png_index == gameplay_frame + png_offset."""
    gf = _get_frame(ctrl)
    frames = _recorded_frames(rec_dir, ignore=ignore)
    if not frames:
        time.sleep(0.3)
        frames = _recorded_frames(rec_dir, ignore=ignore)
    if not frames:
        raise Fail('no recorded frames in %s (did -video_record + SyncRendering start?)' % rec_dir)
    return gf, frames[-1][0] - gf


# --- pure-Python frame analysis & rendering ------------------------------------------------------

def _decode_one(item):
    idx, path_str = item
    w, h, rgb = png.load(path_str)
    return idx, w, h, rgb


def _decode_frames(frame_paths, max_workers=4):
    """Decodes [(frame_idx, Path), ...] in parallel -> {frame_idx: (w, h, rgb)}."""
    if not frame_paths:
        return {}
    items = [(idx, str(p)) for idx, p in frame_paths]
    if len(items) <= 2:
        return {idx: (w, h, rgb) for idx, w, h, rgb in map(_decode_one, items)}
    workers = min(max_workers, len(items), max(1, (os.cpu_count() or 2) // 2))
    out = {}
    with concurrent.futures.ProcessPoolExecutor(max_workers=workers) as pool:
        for idx, w, h, rgb in pool.map(_decode_one, items):
            out[idx] = (w, h, rgb)
    return out


def _analyze_frame(w, h, rgb, base_rgb, diff_thresh=16, step=2):
    """Compares one frame to baseline (sampled at stride `step` for speed)."""
    stride = w * 3
    active = 0
    energy = 0
    sum_x = 0
    sum_y = 0
    xs = []
    ys = []
    max_luma = 0
    peak_rgb = (0, 0, 0)
    luma_hist = [0] * 256

    for y in range(0, h, step):
        row_off = y * stride
        for x in range(0, w, step):
            o = row_off + x * 3
            r, g, b = rgb[o], rgb[o + 1], rgb[o + 2]
            dr = abs(r - base_rgb[o])
            dg = abs(g - base_rgb[o + 1])
            db = abs(b - base_rgb[o + 2])
            d = dr if dr >= dg and dr >= db else (dg if dg >= db else db)
            if d > diff_thresh:
                active += 1
                energy += d
                sum_x += x * d
                sum_y += y * d
                xs.append(x)
                ys.append(y)
                luma = (54 * r + 183 * g + 19 * b) >> 8
                luma_hist[luma] += 1
                if luma > max_luma:
                    max_luma = luma
                    peak_rgb = (r, g, b)

    bbox = None
    if xs:
        xs.sort()
        ys.sort()
        lo = int(len(xs) * 0.01)
        hi = max(lo, int(len(xs) * 0.99) - 1)
        bbox = (xs[lo], ys[lo], xs[hi], ys[hi])

    # 99th-percentile luma to ignore single-pixel specular noise while capturing HDR core brightness
    p99_luma = 0
    if active:
        target = max(1, int(active * 0.99))
        acc = 0
        for lv in range(256):
            acc += luma_hist[lv]
            if acc >= target:
                p99_luma = lv
                break

    scale_area = step * step
    return {
        'active_px': active * scale_area,
        'energy': energy * scale_area,
        'p99_luma': p99_luma,
        'max_luma': max_luma,
        'peak_rgb': peak_rgb,
        'bbox': bbox,
        'centroid': (sum_x / energy, sum_y / energy) if energy > 0 else None,
    }


def _bbox_iou(a, b):
    if not a or not b:
        return 0.0
    ix0, iy0 = max(a[0], b[0]), max(a[1], b[1])
    ix1, iy1 = min(a[2], b[2]), min(a[3], b[3])
    if ix1 <= ix0 or iy1 <= iy0:
        return 0.0
    inter = (ix1 - ix0) * (iy1 - iy0)
    area_a = max(1, (a[2] - a[0]) * (a[3] - a[1]))
    area_b = max(1, (b[2] - b[0]) * (b[3] - b[1]))
    return inter / float(area_a + area_b - inter)


def realtime_timing_stats(times):
    """Computes frame-rate and interval-variation statistics for real-time capture."""
    if not times or len(times) < 2:
        return {'count': len(times or ()), 'fps': 0.0, 'dt_mean_ms': 0.0, 'dt_min_ms': 0.0, 'dt_max_ms': 0.0, 'jitter_ms': 0.0}
    dts = [max(0.0, times[i + 1] - times[i]) for i in range(len(times) - 1)]
    mean_dt = sum(dts) / float(len(dts))
    span = times[-1] - times[0]
    fps = (len(times) - 1) / span if span > 0 else 0.0
    jitter = max(abs(dt - mean_dt) for dt in dts)
    return {
        'count': len(times),
        'fps': fps,
        'dt_mean_ms': mean_dt * 1000.0,
        'dt_min_ms': min(dts) * 1000.0,
        'dt_max_ms': max(dts) * 1000.0,
        'jitter_ms': jitter * 1000.0,
    }


def format_realtime_note(rt_stats):
    """Human-readable honesty note for real-time captures (frames are not exact, and by how much they vary)."""
    if not rt_stats:
        return ''
    if rt_stats.get('count', 0) < 2:
        return 'real-time (frames not exact; <2 frames captured)'
    return 'real-time (frames not exact: ~%.1f fps, dt %.0f-%.0fms, +/-%.0fms)' % (
        rt_stats['fps'], rt_stats['dt_min_ms'], rt_stats['dt_max_ms'], rt_stats['jitter_ms'])


def analyze_sequence(frames_dict, ordered_rel, base_rgb, width, height, dist_m, fps=60.0, times=None):
    """Analyzes a filmed sequence and returns metrics, clipping, flicker/jump findings, and key moments."""
    vis_thresh = max(16, (width * height) // 25000)
    series = []
    for rel_f in ordered_rel:
        _, _, rgb = frames_dict[rel_f]
        m = _analyze_frame(width, height, rgb, base_rgb)
        m['rel_frame'] = rel_f
        m['t'] = times[rel_f] if times is not None else (rel_f / fps)
        series.append(m)

    active_pts = [s for s in series if s['active_px'] >= vis_thresh]
    if not active_pts:
        return {
            'visible': False, 'clipped': False,
            'series': series,
            't_start': None, 't_peak': None, 't_end': None,
            'looping': False, 'width_m': 0.0, 'height_m': 0.0,
            'bright_pct': 0.0, 'peak_rgb': (0, 0, 0),
            'issues': ['effect was not visible in any recorded frame'],
            'union_bbox': None,
            'start_idx': 0, 'peak_idx': len(series) // 2 if series else 0, 'end_idx': max(0, len(series) - 1),
        }

    peak_pt = max(active_pts, key=lambda s: s['energy'])
    peak_idx = series.index(peak_pt)
    peak_energy = max(1, peak_pt['energy'])

    # Trim to frames where the effect is meaningfully visible without chopping off a quiet wind-up before a bright burst
    vis_pts = [s for s in active_pts if s['energy'] >= peak_energy * 0.002] or active_pts
    t_start = vis_pts[0]['t']
    start_idx = series.index(vis_pts[0])
    t_peak = peak_pt['t']
    last_vis = vis_pts[-1]
    end_idx = series.index(last_vis)
    t_end = last_vis['t']
    looping = (end_idx >= len(series) - 2) and (last_vis['energy'] >= peak_energy * 0.12)

    # Spatial extent in metres (calibrated from camera vertical FOV 70 deg at distance dist_m)
    m_per_px = (2.0 * dist_m * math.tan(FOV_Y_RAD / 2.0)) / float(height)
    sig_pts = [s for s in vis_pts if s['bbox'] and s['energy'] >= peak_energy * 0.10] or vis_pts
    ux0 = min(s['bbox'][0] for s in sig_pts if s['bbox'])
    uy0 = min(s['bbox'][1] for s in sig_pts if s['bbox'])
    ux1 = max(s['bbox'][2] for s in sig_pts if s['bbox'])
    uy1 = max(s['bbox'][3] for s in sig_pts if s['bbox'])
    edge = max(2, min(width, height) // 80)
    clipped = (ux0 <= edge or uy0 <= edge or ux1 >= width - 1 - edge or uy1 >= height - 1 - edge)
    width_m = max(0.0, (ux1 - ux0) * m_per_px)
    height_m = max(0.0, (uy1 - uy0) * m_per_px)

    bright_luma = max(s['p99_luma'] for s in vis_pts)
    bright_pct = round(100.0 * bright_luma / 255.0, 1)
    brightest = max(vis_pts, key=lambda s: s['max_luma'])

    # Flicker, jump, and pop-out detection (calibrated to avoid false alarms on smooth periodic pulses)
    issues = []
    span_px = max(20.0, math.hypot(ux1 - ux0, uy1 - uy0))

    # 1. Sudden energy dropout/rebound or rapid high-frequency strobing (<= 0.20s per reversal)
    flicker_times = []
    osc_count = 0
    prev_sign = 0
    prev_rev_t = None
    for i in range(start_idx + 1, end_idx):
        e_prev = series[i - 1]['energy']
        e_cur = series[i]['energy']
        e_next = series[i + 1]['energy']
        if e_prev > peak_energy * 0.15 and e_next > peak_energy * 0.15:
            if e_cur < min(e_prev, e_next) * 0.45:
                flicker_times.append(series[i]['t'])
        delta = e_cur - e_prev
        if abs(delta) > peak_energy * 0.25:
            sign = 1 if delta > 0 else -1
            if prev_sign and sign != prev_sign:
                if prev_rev_t is None or (series[i]['t'] - prev_rev_t) <= 0.20:
                    osc_count += 1
                prev_rev_t = series[i]['t']
            prev_sign = sign
    if flicker_times:
        issues.append('flicker/dropout at %s' % ', '.join('%.2fs' % t for t in flicker_times[:4]))
    elif osc_count >= 3:
        issues.append('brightness flicker (%d rapid swings)' % osc_count)

    # 2. Centroid jump (genuine spatial teleport: large shift AND low bounding-box overlap)
    jump_times = []
    for i in range(start_idx + 2, end_idx + 1):
        c0 = series[i - 1]['centroid']
        c1 = series[i]['centroid']
        if c0 and c1 and series[i]['energy'] > peak_energy * 0.12 and series[i - 1]['energy'] > peak_energy * 0.12:
            shift = math.hypot(c1[0] - c0[0], c1[1] - c0[1])
            iou = _bbox_iou(series[i - 1]['bbox'], series[i]['bbox'])
            if shift > max(width * 0.04, span_px * 0.22) and iou < 0.35:
                jump_times.append(series[i]['t'])
    if jump_times:
        issues.append('position jump at %s' % ', '.join('%.2fs' % t for t in jump_times[:4]))

    # 3. Abrupt pop-out at end (instead of smooth fade)
    if not looping and end_idx < len(series) - 1:
        if series[end_idx]['energy'] > peak_energy * 0.28 and series[end_idx + 1]['active_px'] < vis_thresh:
            issues.append('abrupt pop-out at %.2fs' % series[end_idx]['t'])

    return {
        'visible': True,
        'clipped': clipped,
        'series': series,
        't_start': t_start,
        't_peak': t_peak,
        't_end': t_end,
        'looping': looping,
        'width_m': width_m,
        'height_m': height_m,
        'bright_pct': bright_pct,
        'peak_rgb': brightest['peak_rgb'],
        'issues': issues,
        'union_bbox': (ux0, uy0, ux1, uy1),
        'start_idx': start_idx,
        'peak_idx': peak_idx,
        'end_idx': end_idx,
    }


def pick_moments(stats, count=8):
    """Picks `count` distinct visible indices in [start_idx..end_idx], guaranteeing start, peak, and end.
    Uses balanced time + log-energy spacing so a quiet wind-up before a bright burst is not crowded out."""
    series = stats['series']
    n = len(series)
    if n <= count:
        return list(range(n))
    s_i, p_i, e_i = stats['start_idx'], stats['peak_idx'], stats['end_idx']
    active_range = list(range(s_i, e_i + 1))
    if len(active_range) <= count:
        chosen = set(active_range)
        for cand in range(n):
            if len(chosen) >= count:
                break
            chosen.add(cand)
        return sorted(chosen)[:count]

    chosen = {s_i, p_i, e_i}

    def _fill_balanced(lo, hi, slots):
        if slots <= 0 or hi <= lo + 1:
            return
        pool = [idx for idx in range(lo + 1, hi) if idx not in chosen]
        if not pool:
            return
        # Blend uniform time weight (1.0) with gentle log1p(energy) so both quiet wind-up and bright bursts get fair slots
        min_e = min(max(1.0, series[idx]['energy']) for idx in pool)
        weights = [1.0 + 0.25 * math.log1p(max(0.0, series[idx]['energy'] / min_e)) for idx in pool]
        total_w = sum(weights)
        for k in range(1, slots + 1):
            target = total_w * k / (slots + 1)
            acc = 0.0
            best = pool[0]
            for idx, w_ in zip(pool, weights):
                acc += w_
                if acc >= target:
                    best = idx
                    break
            chosen.add(best)

    rem = count - len(chosen)
    left_span = max(0, p_i - s_i)
    right_span = max(0, e_i - p_i)
    if left_span + right_span > 0:
        left_slots = int(round(rem * left_span / float(left_span + right_span)))
        if left_span > 1 and left_slots == 0 and rem > 1:
            left_slots = 1
        if right_span > 1 and left_slots == rem and rem > 1:
            left_slots = rem - 1
        right_slots = rem - left_slots
    else:
        left_slots, right_slots = 0, 0

    _fill_balanced(s_i, p_i, left_slots)
    _fill_balanced(p_i, e_i, right_slots)

    # Fill any remaining slots evenly across [s_i..e_i]
    span = max(1, e_i - s_i)
    for k in range(1, count * 2):
        if len(chosen) >= count:
            break
        cand = s_i + int(round(span * (k % count) / float(count)))
        if s_i <= cand <= e_i:
            chosen.add(cand)
    for cand in range(s_i, e_i + 1):
        if len(chosen) >= count:
            break
        chosen.add(cand)
    return sorted(chosen)[:count]


def pick_moments_at(stats, requested_times):
    """Picks the recorded frame index closest to each requested timestamp (in seconds), preserving order."""
    series = stats['series']
    if not series:
        return []
    picked = []
    for t_req in requested_times:
        best = min(range(len(series)), key=lambda i: abs(series[i]['t'] - t_req))
        picked.append(best)
    return picked


def _compute_crop(width, height, union_bbox, include_center=True):
    """Computes a 16:9 crop box around the effect and the frame centre (the reference block, or what a mod scene's view aims at)."""
    if not union_bbox:
        return 0, 0, width, height
    x0, y0, x1, y1 = union_bbox
    if include_center:
        # Keep the center region where the reference block sits beside the effect
        cx, cy = width // 2, height // 2
        x0 = min(x0, int(cx - width * 0.16))
        x1 = max(x1, int(cx + width * 0.16))
        y0 = min(y0, int(cy - height * 0.16))
        y1 = max(y1, int(cy + height * 0.16))
    bw, bh = max(1, x1 - x0), max(1, y1 - y0)
    # Add 22% padding
    pad_x, pad_y = int(bw * 0.22) + 16, int(bh * 0.22) + 16
    x0 -= pad_x
    x1 += pad_x
    y0 -= pad_y
    y1 += pad_y
    cw = max(x1 - x0, width // 3)
    ch = max(y1 - y0, height // 3)
    # Enforce 16:9 aspect ratio
    aspect = width / float(height)
    if cw / float(ch) < aspect:
        cw = int(round(ch * aspect))
    else:
        ch = int(round(cw / aspect))
    if cw >= width or ch >= height:
        return 0, 0, width, height
    mid_x, mid_y = (x0 + x1) // 2, (y0 + y1) // 2
    cx0 = max(0, min(width - cw, mid_x - cw // 2))
    cy0 = max(0, min(height - ch, mid_y - ch // 2))
    return cx0, cy0, cw, ch


def _twin_crop(out_dir, label, width, height, crop_box):
    """Returns the crop box of label's on/off twin (X and X_off) already filmed in this round at the same size.

    Otherwise X keeps crop_box, and X_off is not cropped, since it cannot see where X's effect will be."""
    if not out_dir:
        return crop_box
    twin = label[:-4] if label.endswith('_off') else label + '_off'
    entry = ((visual.load_manifest(out_dir) or {}).get('views') or {}).get(twin) or {}
    box = entry.get('crop')
    st = entry.get('settings') or {}
    if isinstance(box, list) and len(box) == 4 and st.get('width') == width and st.get('height') == height:
        return tuple(int(v) for v in box)
    if label.endswith('_off'):
        return 0, 0, width, height  # filmed before its effect view: never crop the effect's area away
    return crop_box


def build_sheet(path, title, meta_line, dark_panels, bright_panels, panel_w=320, panel_h=180, dedup=True, cols=4):
    """Renders a labelled contact sheet PNG (dark rows + optional bright row) using stdlib only."""
    if dedup:
        dark_panels, _ = visual.dedup_panels(dark_panels)
        bright_panels, _ = visual.dedup_panels(bright_panels)
    cols = max(1, cols)
    dark_rows = (len(dark_panels) + cols - 1) // cols
    bright_rows = (len(bright_panels) + cols - 1) // cols if bright_panels else 0
    header_h = 54
    sep_h = 26 if bright_rows else 0
    gap = 4
    cw = cols * panel_w + (cols + 1) * gap
    ch = header_h + dark_rows * (panel_h + gap) + sep_h + bright_rows * (panel_h + gap) + gap

    canvas = bytearray(cw * ch * 3)
    png.fill_rect(canvas, cw, ch, 0, 0, cw, ch, (18, 20, 24))
    png.fill_rect(canvas, cw, ch, 0, 0, cw, header_h, (26, 30, 38))
    png.draw_text(canvas, cw, ch, 12, 8, title[:120], (245, 248, 255), scale=2)
    png.draw_text(canvas, cw, ch, 12, 32, meta_line[:250], (175, 210, 245), scale=1)

    def _place_row(panels, y_start, bg_tag):
        for idx, (label, tag, rgb, w, h) in enumerate(panels):
            r, c = divmod(idx, cols)
            px = gap + c * (panel_w + gap)
            py = y_start + r * (panel_h + gap)
            _, _, scaled = png.resize(w, h, rgb, panel_w, panel_h)
            png.paste(canvas, cw, ch, scaled, panel_w, panel_h, px, py)
            # Label pill at top-left of panel
            pill_w = min(panel_w, max(96, len(label) * 6 + 12))
            png.fill_rect(canvas, cw, ch, px, py, pill_w, 16, (10, 12, 16))
            png.draw_text(canvas, cw, ch, px + 5, py + 4, label, (235, 240, 245), scale=1)
            if tag:
                tw = len(tag) * 6 + 10
                tcol = (255, 210, 80) if tag == 'PEAK' else (120, 230, 150) if tag == 'START' else (230, 150, 120)
                png.fill_rect(canvas, cw, ch, px + panel_w - tw, py, tw, 16, (15, 18, 24))
                png.draw_text(canvas, cw, ch, px + panel_w - tw + 5, py + 4, tag, tcol, scale=1)

    _place_row(dark_panels, header_h + gap, 'DARK')
    if bright_rows:
        y_sep = header_h + gap + dark_rows * (panel_h + gap)
        png.fill_rect(canvas, cw, ch, 0, y_sep, cw, sep_h, (34, 38, 46))
        png.draw_text(canvas, cw, ch, 12, y_sep + 8, 'BRIGHT BACKGROUND (SUNLIT ARMOR WALL)', (240, 240, 220), scale=1)
        _place_row(bright_panels, y_sep + sep_h + gap, 'BRIGHT')

    png.save(str(path), cw, ch, bytes(canvas))


def format_summary(name, gfx, block_label, stats, rt_stats=None):
    rt_suffix = ('; ' + format_realtime_note(rt_stats)) if rt_stats is not None else ''
    if not stats['visible']:
        return '%s (%s, %s): not visible%s' % (name, gfx, block_label, rt_suffix)
    end_str = 'still visible at %.2fs (film longer)' % stats['t_end'] if stats['looping'] else '%.2fs' % stats['t_end']
    size_str = 'cut off' if stats.get('clipped') else '%.1fx%.1fm' % (stats['width_m'], stats['height_m'])
    issue_str = '; '.join(stats['issues']) if stats['issues'] else 'no flicker/jump'
    return '%s (%s, %s): start=%.2fs peak=%.2fs end=%s size=%s bright=%.0f%% %s%s' % (
        name, gfx, block_label, stats['t_start'], stats['t_peak'], end_str,
        size_str, stats['bright_pct'], issue_str, rt_suffix)


def _quantize_6bit(rgb):
    """Rounds each 8-bit channel to 6 bits (262k colors) for much smaller lossless APNGs with no visible banding."""
    return bytes(b & 0xFC for b in rgb)


def save_compact_apng(path, dark_imgs, dark_rel, stats, crop_box, max_bytes=2_900_000, times=None):
    """Saves a smooth, browser-ready APNG under max_bytes, trimmed to the active window."""
    if not dark_rel:
        return
    lo = stats['start_idx'] if stats['visible'] else 0
    hi = min(len(dark_rel) - 1, (stats['end_idx'] + 2) if stats['visible'] else len(dark_rel) - 1)
    active_rel = dark_rel[lo:hi + 1] or dark_rel
    # Cap frame count at 64 while preserving real-time playback speed
    if len(active_rel) > 64:
        stride = max(1, int(math.ceil(len(active_rel) / 64.0)))
        active_rel = active_rel[::stride]
    if len(active_rel) > 1:
        if times is not None:
            span = max(0.05, times[active_rel[-1]] - times[active_rel[0]])
            delay_den = max(1, int(round((len(active_rel) - 1) / span)))
        else:
            avg_df = (active_rel[-1] - active_rel[0]) / float(len(active_rel) - 1)
            delay_den = max(1, int(round(60.0 / max(1.0, avg_df))))
    else:
        delay_den = 15

    cropped = []
    for rel in active_rel:
        fw, fh, frgb = dark_imgs[rel]
        cropped.append(png.crop(fw, fh, frgb, *crop_box))

    # Progressive size budget: 384x216 full -> 384x216 6-bit -> 320x180 6-bit -> 256x144 6-bit
    presets = [(384, 216, False), (384, 216, True), (320, 180, True), (256, 144, True)]
    data = None
    for aw, ah, quant in presets:
        frames = []
        for cw, ch, crgb in cropped:
            _, _, resized = png.resize(cw, ch, crgb, aw, ah)
            frames.append(_quantize_6bit(resized) if quant else resized)
        data = png.encode_apng(aw, ah, frames, delay_num=1, delay_den=delay_den, compress_level=9, sub_filter=True)
        if len(data) <= max_bytes:
            break
    Path(path).write_bytes(data)


def save_still_png(path, dark_imgs, dark_rel, stats, crop_box, at_sec=None):
    """Saves one cropped still PNG at at_sec (or stats['peak_idx'] when at_sec is None)."""
    if not dark_rel:
        return None
    series = stats.get('series') or []
    if at_sec is not None and series:
        idx = min(range(len(series)), key=lambda i: abs(series[i]['t'] - at_sec))
        rel = series[idx]['rel_frame']
    elif series and 0 <= stats.get('peak_idx', 0) < len(series):
        rel = series[stats['peak_idx']]['rel_frame']
    else:
        rel = dark_rel[len(dark_rel) // 2]
    fw, fh, frgb = dark_imgs[rel]
    cw, ch, crgb = png.crop(fw, fh, frgb, *crop_box)
    png.save(path, cw, ch, crgb)
    return path


# --- filming workflow ----------------------------------------------------------------------------

def _parse_film_args(argv):
    opts = {
        'effect': None, 'do': None, 'setup': None, 'duration': None, 'dist': None,
        'scale': 1.0, 'vel': None, 'block': None, 'moments': None, 'still': False,
        'still_at': None, 'realtime': False, 'low': False, 'no_bright': False,
        'out': None, 'name': None, 'keep': False, 'round': None, 'panel': None,
    }
    i = 0
    while i < len(argv):
        a = argv[i]
        if a in ('--low', '--no-bright', '--keep', '--realtime'):
            opts[a[2:].replace('-', '_')] = True
            i += 1
        elif a == '--still':
            opts['still'] = True
            if i + 1 < len(argv) and not argv[i + 1].startswith('-'):
                try:
                    t = float(argv[i + 1])
                except ValueError:
                    t = None
                if t is not None:
                    if t < 0:
                        raise Fail('--still time must be >= 0: %s' % argv[i + 1])
                    opts['still_at'] = t
                    i += 2
                    continue
            i += 1
        elif a in ('--do', '--setup', '--duration', '--dist', '--scale', '--vel', '--block', '--moments', '--out', '--name', '--round', '--panel'):
            if i + 1 >= len(argv):
                raise Fail('missing value for %s' % a)
            key, val = a[2:], argv[i + 1]
            if key in ('duration', 'dist', 'scale'):
                try:
                    val = float(val)
                except ValueError:
                    raise Fail('%s must be a number: %s' % (a, val))
            elif key == 'panel':
                val = visual.parse_panel_size(val)
            elif key == 'moments':
                parts = [p.strip() for p in val.split(',') if p.strip()]
                if not parts:
                    raise Fail('--moments needs comma-separated seconds, e.g. 0.0,0.4,0.8,1.2')
                parsed = []
                for p in parts:
                    try:
                        t = float(p)
                    except ValueError:
                        raise Fail('--moments value must be a number: %s' % p)
                    if t < 0:
                        raise Fail('--moments value must be >= 0: %s' % p)
                    parsed.append(t)
                val = parsed
            opts[key] = val
            i += 2
        elif a.startswith('-'):
            raise Fail('unknown option %s (see setk effect help)' % a)
        elif opts['effect'] is None:
            opts['effect'] = a
            i += 1
        else:
            raise Fail('unexpected argument %s' % a)
    if not opts['effect'] and not opts['do']:
        raise Fail('usage: setk effect film <effect> [options]  or  setk effect film --do "<commands>"')
    if opts['block'] and opts['block'] not in ('large', 'small'):
        raise Fail('--block must be large or small')
    return opts


def _film_pass(live, ctrl, rec_dir, setup_cmds, trigger_cmds, duration, fps=60.0):
    """Runs setup, calibrates frame offset, runs trigger_cmds, waits duration, returns (base_path, [(rel_f, Path)])."""
    _, keep = live.recording_before()
    live.clean_recording(finish=False)
    _do(ctrl, setup_cmds)
    # Wait for eye adaptation to settle on the stage before capturing baseline
    _wait_chunks(ctrl, 1.5)
    f_base, offset = _calibrate_offset(ctrl, rec_dir, ignore=keep)
    # Read the frame and run the trigger in the SAME bridge batch, so f_start is exact to the tick
    # and waits inside the trigger are filmed rather than spent before t=0
    _, says = _do(ctrl, ['get world frame'] + list(trigger_cmds))
    f_start = None
    for s in says:
        m = re.search(r'frame=(\d+)', s)
        if m:
            f_start = int(m.group(1))
            break
    if f_start is None:
        f_start = _get_frame(ctrl)
    target_frames = max(1, int(round(duration * fps)))
    left = duration - (_get_frame(ctrl) - f_start) / fps
    if left > 0:
        _wait_chunks(ctrl, left)
    f_end = min(_get_frame(ctrl), f_start + target_frames)
    time.sleep(0.35)  # let final PNG finish flushing

    all_pngs = dict(_recorded_frames(rec_dir, ignore=keep))
    if not all_pngs:
        raise Fail('no frames recorded in %s' % rec_dir)
    base_idx = f_base + offset
    if base_idx not in all_pngs:
        base_idx = min(all_pngs.keys(), key=lambda k: abs(k - base_idx))
    base_path = all_pngs[base_idx]

    # Collect frames from f_start..f_end (sample every 3 frames = 20 fps for fast analysis + smooth APNG)
    total = max(1, f_end - f_start)
    step = 3 if total <= 300 else max(3, total // 100)
    picked = []
    for gf in range(f_start, f_end + 1, step):
        idx = gf + offset
        if idx in all_pngs:
            picked.append((gf - f_start, all_pngs[idx]))
    if not picked:
        after = [(k - base_idx, p) for k, p in sorted(all_pngs.items()) if k > base_idx]
        picked = after[::step]
    return base_path, picked


def _film_pass_realtime(live, ctrl, setup_cmds, trigger_cmds, duration, target_fps=30.0):
    """Captures live window frames in real time (no SyncRendering/-video_record).
    Returns (base_img, imgs_dict, ordered_keys, times_dict, rt_stats)."""
    _do(ctrl, setup_cmds)
    _wait_chunks(ctrl, 1.5)
    base_img = live.game.frame()
    # Run the trigger alongside the capture, so waits inside it are filmed rather than spent before t=0
    trigger_error = []
    def _trigger():
        try:
            _do(ctrl, list(trigger_cmds))
        except BaseException as e:
            trigger_error.append(e)
    trigger = threading.Thread(target=_trigger, daemon=True)
    t0 = time.monotonic()
    trigger.start()
    min_step = 1.0 / target_fps if target_fps > 0 else 0.0
    imgs = {}
    keys = []
    times = {}
    raw_times = []
    idx = 0
    while True:
        tb = time.monotonic()
        frame = live.game.frame()
        ta = time.monotonic()
        t_mid = max(0.0, 0.5 * (tb + ta) - t0)
        imgs[idx] = frame
        keys.append(idx)
        times[idx] = t_mid
        raw_times.append(t_mid)
        idx += 1
        elapsed = ta - t0
        if elapsed >= duration:
            break
        rem = min_step - (ta - tb)
        if rem > 0.002:
            time.sleep(min(rem, max(0.0, duration - elapsed)))
    trigger.join()
    if trigger_error:
        raise trigger_error[0]
    return base_img, imgs, keys, times, realtime_timing_stats(raw_times)


def film(argv):
    opts = _parse_film_args(argv)
    gfx = 'low' if opts['low'] else 'normal'
    realtime = opts['realtime']
    width = int(os.environ.get('LIVE_WIDTH') or '960')
    height = int(os.environ.get('LIVE_HEIGHT') or '540')

    # Set filming environment for Live / Game
    env_keys = ('LIVE_VIDEO_RECORD', 'LIVE_SYNC_RENDERING', 'LIVE_HIDE_HUD', 'LIVE_GFX', 'LT_NO_PLANET', 'LIVE_WIDTH', 'LIVE_HEIGHT', 'LIVE_FPS')
    saved_env = {k: os.environ.get(k) for k in env_keys}
    os.environ['LIVE_HIDE_HUD'] = '1'
    os.environ['LIVE_GFX'] = gfx
    os.environ['LIVE_WIDTH'] = str(width)
    os.environ['LIVE_HEIGHT'] = str(height)
    if realtime:
        os.environ['LIVE_VIDEO_RECORD'] = '0'
        os.environ['LIVE_SYNC_RENDERING'] = '0'
        if not saved_env['LIVE_FPS']:
            os.environ['LIVE_FPS'] = '60'
    else:
        os.environ['LIVE_VIDEO_RECORD'] = '1'
        os.environ['LIVE_SYNC_RENDERING'] = '1'
        os.environ['LT_NO_PLANET'] = '1'

    live = _make_live()
    info = find_effect_info(live.ctx, opts['effect']) if opts['effect'] else None

    label = opts['name'] or (info['name'] if info else opts['effect'] or 'mod_effect')
    safe_label = re.sub(r'[^A-Za-z0-9._-]+', '_', label)
    suffix = '_low' if opts['low'] else ''
    base_out = Path(opts['out']) if opts['out'] else (live.ctx.root / 'out' / 'effect-film' if live.ctx.config else kit_out() / 'effect-film')
    out_dir = (base_out / visual._safe_name(opts['round'])) if opts['round'] else base_out
    out_dir.mkdir(parents=True, exist_ok=True)
    panel_w, panel_h = opts['panel'] or (visual.DEFAULT_PANEL_W, visual.DEFAULT_PANEL_H)

    extent = info['extent'] if info else 3.0
    if opts['duration'] is not None:
        duration = opts['duration']
    elif info and info['loop']:
        duration = min(max(info['duration_max'] or 2.5, 2.0), 3.0)
    elif info and info['duration_max'] > 0:
        duration = min(max(info['duration_max'] + 0.4, 1.5), 11.5)
    else:
        duration = 2.5
    if opts['dist'] is not None:
        dist = opts['dist']
    elif extent <= 1.5:
        dist = max(2.2, extent * 1.6 + 1.0)
    else:
        dist = max(5.5, min(16.0, extent * 1.4 + 4.0))
    block_kind = opts['block'] or ('small' if extent < 1.2 else 'large')
    block_type = 'SmallBlockArmorBlock' if block_kind == 'small' else 'LargeBlockArmorBlock'
    block_size = 0.5 if block_kind == 'small' else 2.5
    block_label = '%.1fm block' % block_size

    mode_sig = '%s|%s|%dx%d|%s' % (live.world, gfx, width, height, 'rt' if realtime else 'rec')
    mode_file = live.game.state / 'film_mode'
    rec_dir = _recording_dir(live)
    started_here = False
    clean_exit = False

    prev_sigterm = signal.getsignal(signal.SIGTERM)
    def _on_term(signum, frame):
        raise KeyboardInterrupt()
    signal.signal(signal.SIGTERM, _on_term)

    from .game import check_lease, finish_lease, lease_alive, recover, write_lease
    check_lease(live.game.state, live.ctx.root)
    recover(live.game)
    try:
        with alone(live.busy, 'setk effect film %s' % label):
            prev = check_lease(live.game.state, live.ctx.root)
            since = prev['since'] if lease_alive(prev) else time.time()
            write_lease(live.game.state, live.ctx.root, 'setk effect film %s' % label, kind='command', since=since)
            _wait_if_played(live)
            try:
                reusing = (live.game.running() and mode_file.is_file() and read_text(mode_file).strip() == mode_sig
                           and (live.bridge_storage() / 'ready.txt').is_file())
                if reusing:
                    if not realtime:
                        live.snapshot_recording()
                    ctrl = control.Control(live)
                    if live.outdated():
                        live.deploy()
                        _do(ctrl, ['reloaddefs'])
                else:
                    if live.game.running():
                        live.stop()
                    if not realtime:
                        live.snapshot_recording()
                    # SyncRendering crashes on planets, so only rebuild planet-free in exact recording mode
                    if not realtime and live.world.is_dir() and 'MyObjectBuilder_Planet"' in read_text(live.sector()):
                        remove(live.world)
                    live.up()
                    write_text(mode_file, mode_sig)
                    started_here = True
                    ctrl = control.Control(live)

                def _capture(setup_cmds, trigger_cmds):
                    if realtime:
                        (bw, bh, brgb), imgs, rel, times, rts = _film_pass_realtime(live, ctrl, setup_cmds, trigger_cmds, duration)
                        return imgs, rel, bw, bh, brgb, times, rts
                    bp, pk = _film_pass(live, ctrl, rec_dir, setup_cmds, trigger_cmds, duration)
                    imgs = _decode_frames([(-1, bp)] + pk)
                    bw, bh, brgb = imgs.pop(-1)
                    rel = [r for r, _ in pk]
                    return imgs, rel, bw, bh, brgb, None, None

                def _panel_label(t_sec, rel_key):
                    return '~t=%.2fs' % t_sec if realtime else 't=%.2fs (+%df)' % (t_sec, rel_key)

                # Build stage & film
                # Empty World sun is at (+0.34, +0.71, -0.62), so placing the camera on the -Z side
                # (from=0,0,-1) puts the sun behind the camera: the reference block and bright wall
                # are evenly sunlit and the sun never glares into the lens.
                rt_stats = None
                dark_times = None
                if opts['effect']:
                    def _run_dark(d_m, b_kind):
                        b_type = 'SmallBlockArmorBlock' if b_kind == 'small' else 'LargeBlockArmorBlock'
                        b_sz = 0.5 if b_kind == 'small' else 2.5
                        g = b_sz * 0.85 + min(d_m * 0.14, 2.5)
                        p_cmd = 'play %s ref+%.2f,0,0 scale=%.3f' % (opts['effect'], g, opts['scale'])
                        if opts['vel']:
                            p_cmd += ' vel=%s' % opts['vel']
                        setup = [
                            'clear',
                            'build ref %s at=space station noplate' % b_type,
                            'set ref/@0,0,0 color=0,-1,-0.35',
                            'mark stage ref+%.2f,0,0' % (g * 0.5),
                            'view stage from=0,0,-1 dist=%.2f' % d_m,
                        ]
                        imgs, rel, bw, bh, brgb, times, rts = _capture(setup, [p_cmd])
                        st = analyze_sequence(imgs, rel, brgb, bw, bh, d_m, times=times)
                        return imgs, rel, bw, bh, st, g, p_cmd, times, rts

                    dark_imgs, dark_rel, base_w, base_h, stats, gap, play_cmd, dark_times, rt_stats = _run_dark(dist, block_kind)

                    # Measure first and refine camera distance & reference block when --dist was not forced
                    if opts['dist'] is None and stats['visible']:
                        for _ in range(2):
                            ub = stats['union_bbox']
                            span_h = (ub[3] - ub[1]) if ub else 0
                            span_w = (ub[2] - ub[0]) if ub else 0
                            new_dist = dist
                            new_block = block_kind
                            if stats['clipped'] and dist < 85.0:
                                new_dist = min(dist * 2.2, 90.0)
                                if not opts['block']:
                                    new_block = 'large'
                            elif not stats['clipped'] and max(span_h / float(base_h), span_w / float(base_w)) < 0.24 and dist > 1.2:
                                frac = max(0.06, max(span_h / float(base_h), span_w / float(base_w)))
                                new_dist = max(1.1, min(dist * (frac / 0.45), dist * 0.6))
                                if not opts['block'] and extent >= 1.5:
                                    est_m = max(stats['width_m'], stats['height_m'])
                                    new_block = 'small' if est_m < 1.8 else 'large'
                            if abs(new_dist - dist) < 0.25 and new_block == block_kind:
                                break
                            dist, block_kind = new_dist, new_block
                            block_type = 'SmallBlockArmorBlock' if block_kind == 'small' else 'LargeBlockArmorBlock'
                            block_size = 0.5 if block_kind == 'small' else 2.5
                            block_label = '%.1fm block' % block_size
                            dark_imgs, dark_rel, base_w, base_h, stats, gap, play_cmd, dark_times, rt_stats = _run_dark(dist, block_kind)

                    moment_indices = pick_moments_at(stats, opts['moments']) if opts['moments'] else pick_moments(stats, count=8)
                    bright_panels = []
                    if not opts['no_bright']:
                        wall_back = max(2.5, min(18.0, dist * 0.45 + 2.0))
                        # Scale wall to fill the full 16:9 camera frustum behind the effect
                        half_h = max(3, min(16, int(math.ceil((dist + wall_back) * 0.78 / 2.5))))
                        half_w = max(5, min(28, int(math.ceil(half_h * 1.85))))
                        wall_cells = ' '.join('LargeBlockArmorBlock@%d,%d,0' % (x, y)
                                              for x in range(-half_w, half_w + 1) for y in range(-half_h, half_h + 1))
                        bright_setup = [
                            'clear',
                            'build ref %s at=space station noplate' % block_type,
                            'set ref/@0,0,0 color=0,-1,-0.35',
                            'build wall %s at=ref+0,0,%.2f station noplate' % (wall_cells, wall_back),
                            'set wall/* color=0,-1,0.45',
                            'mark stage ref+%.2f,0,0' % (gap * 0.5),
                            'view stage from=0,0,-1 dist=%.2f' % dist,
                        ]
                        bright_imgs, bright_rel, _, _, _, bright_times, _ = _capture(bright_setup, [play_cmd])
                        # Pick 4 bright moments spanning the most active part of the effect
                        m_idx = moment_indices
                        pick4 = sorted({m_idx[min(1, len(m_idx) - 1)], stats['peak_idx'],
                                        m_idx[min(4, len(m_idx) - 1)], m_idx[min(6, len(m_idx) - 1)]}) if m_idx else []
                        for cand in m_idx:
                            if len(pick4) >= 4:
                                break
                            if cand not in pick4:
                                pick4.append(cand)
                        pick4 = sorted(pick4)[:4]
                        crop_box = _twin_crop(out_dir if opts['round'] else None, label, base_w, base_h, _compute_crop(base_w, base_h, stats['union_bbox']))
                        used_b = set()
                        for mi in pick4:
                            if not bright_rel:
                                break
                            t_want = stats['series'][mi]['t']
                            tag = 'PEAK' if mi == stats['peak_idx'] else ('START' if mi == stats['start_idx'] else ('END' if mi == stats['end_idx'] and not stats['looping'] else ''))
                            best = min(bright_rel, key=lambda r: (abs((bright_times[r] if bright_times is not None else r / 60.0) - t_want), r in used_b))
                            used_b.add(best)
                            bw, bh, brgb = bright_imgs[best]
                            cw, ch, crgb = png.crop(bw, bh, brgb, *crop_box)
                            bt = bright_times[best] if bright_times is not None else (best / 60.0)
                            bright_panels.append((_panel_label(bt, best), tag, crgb, cw, ch))
                    else:
                        crop_box = _twin_crop(out_dir if opts['round'] else None, label, base_w, base_h, _compute_crop(base_w, base_h, stats['union_bbox']))
                    _do(ctrl, ['clear'])
                else:
                    # Mod command mode (--do / --setup)
                    setup_cmds = ['clear'] + (control.split(opts['setup']) if opts['setup'] else [])
                    trigger_cmds = control.split(opts['do'])
                    dark_imgs, dark_rel, base_w, base_h, dark_base_rgb, dark_times, rt_stats = _capture(setup_cmds, trigger_cmds)
                    stats = analyze_sequence(dark_imgs, dark_rel, dark_base_rgb, base_w, base_h, dist, times=dark_times)
                    moment_indices = pick_moments_at(stats, opts['moments']) if opts['moments'] else pick_moments(stats, count=8)
                    crop_box = _twin_crop(out_dir if opts['round'] else None, label, base_w, base_h, _compute_crop(base_w, base_h, stats['union_bbox']))
                    bright_panels = []
                    _do(ctrl, ['clear'])

                # Build dark contact sheet panels
                dark_panels = []
                for mi in moment_indices:
                    s = stats['series'][mi]
                    rel = s['rel_frame']
                    fw, fh, frgb = dark_imgs[rel]
                    cw, ch, crgb = png.crop(fw, fh, frgb, *crop_box)
                    tag = 'PEAK' if mi == stats['peak_idx'] else ('START' if mi == stats['start_idx'] else ('END' if mi == stats['end_idx'] and not stats['looping'] else ''))
                    dark_panels.append((_panel_label(s['t'], rel), tag, crgb, cw, ch))

                summary = format_summary(label, gfx, block_label if opts['effect'] else 'mod scene', stats, rt_stats=rt_stats)
                sheet_path = out_dir / ('%s%s_sheet.png' % (safe_label, suffix))
                anim_path = out_dir / ('%s%s_anim.png' % (safe_label, suffix))

                title_mode = '%s, %s%s' % (gfx, block_label if opts['effect'] else 'mod', ', REAL-TIME NOT EXACT' if realtime else '')
                build_sheet(sheet_path, '%s (%s)' % (label, title_mode), summary, dark_panels, bright_panels,
                            panel_w=panel_w, panel_h=panel_h, dedup=not opts['moments'])

                # Build compact browser-compatible APNG animation (< 3 MB, smooth real-time playback)
                save_compact_apng(anim_path, dark_imgs, dark_rel, stats, crop_box, times=dark_times)
                still_path = None
                if opts['still']:
                    still_path = out_dir / ('%s%s_still.png' % (safe_label, suffix))
                    save_still_png(still_path, dark_imgs, dark_rel, stats, crop_box, at_sec=opts['still_at'])

                view_entry = {
                    'name': label,
                    'file_stem': safe_label + suffix,
                    'sheet': sheet_path.name,
                    'anim': anim_path.name,
                    'still': still_path.name if still_path else None,
                    'times': {
                        'start': stats.get('t_start'),
                        'peak': stats.get('t_peak'),
                        'end': stats.get('t_end'),
                        'moments': [round(stats['series'][mi]['t'], 4) for mi in moment_indices] if stats.get('series') else [],
                    },
                    'settings': {
                        'gfx': gfx, 'realtime': realtime, 'duration': duration, 'dist': dist,
                        'scale': opts['scale'], 'vel': opts['vel'],
                        'block': block_kind if opts['effect'] else None,
                        'effect': opts['effect'], 'do': opts['do'], 'setup': opts['setup'],
                        'width': width, 'height': height,
                    },
                    'summary': summary,
                    'crop': list(crop_box),
                }
                commit = visual.git_commit_info(live.ctx.root if live.ctx.config else None)
                visual.record_view(out_dir, view_entry, commit=commit, update_parent_index=bool(opts['round']))
                overview_path = None
                if opts['round']:
                    overview_path, _ = visual.build_overview(out_dir, build_sheet, panel_w=panel_w, panel_h=panel_h)

                live.clean_recording(finish=False)
                clean_exit = True
                print(summary)
                if realtime:
                    print('timing: %s' % format_realtime_note(rt_stats))
                if overview_path:
                    print('overview: %s' % overview_path)
                print('sheet: %s' % sheet_path)
                print('anim:  %s' % anim_path)
                if still_path:
                    print('still: %s' % still_path)
                return 0
            finally:
                keep_alive = opts['keep'] and clean_exit
                if not keep_alive:
                    remove(mode_file)
                    if live.game.running() or started_here:
                        live.stop()
                live.clean_recording(finish=not keep_alive)
                finish_lease(live.game, live.ctx.root, 'setk effect film %s' % label, since)
    finally:
        signal.signal(signal.SIGTERM, prev_sigterm)
        for k, v in saved_env.items():
            if v is None:
                os.environ.pop(k, None)
            else:
                os.environ[k] = v


def cmd_board(argv):
    round_arg = out_dir = title = encoder = base_out = None
    effects, images, film_flags = [], [], []
    keep = False
    i = 0
    while i < len(argv):
        a = argv[i]
        if a in ('--low', '--no-bright', '--realtime'):
            film_flags.append(a)
            i += 1
        elif a == '--keep':
            keep = True
            i += 1
        elif a in ('--duration', '--dist', '--scale'):
            if i + 1 >= len(argv):
                raise Fail('missing value for %s' % a)
            film_flags.extend([a, argv[i + 1]])
            i += 2
        elif a in ('--image', '--out', '--title', '--encoder', '--base'):
            if i + 1 >= len(argv):
                raise Fail('missing value for %s' % a)
            val = argv[i + 1]
            if a == '--image':
                images.append(val)
            elif a == '--out':
                out_dir = val
            elif a == '--title':
                title = val
            elif a == '--encoder':
                encoder = val
            else:
                base_out = val
            i += 2
        elif a.startswith('-'):
            raise Fail('unknown option %s (see setk effect help)' % a)
        elif round_arg is None:
            round_arg, i = a, i + 1
        else:
            effects.append(a)
            i += 1
    if not round_arg:
        raise Fail('usage: setk effect board <round> [<effect> ...] [--image <file> ...] [--out <dir>]')
    rdir = visual.resolve_round_dir(round_arg, out_dir=base_out, create=True)
    if not effects and not images and not visual.discover_views(rdir):
        raise Fail('usage: setk effect board <round> <effect> [<effect> ...] [--image <file> ...]')

    # Index particle definitions for candidate descriptions (looks, size, duration)
    by_name = {}
    if effects:
        try:
            ctx = Context()
            by_name = {e['name'].lower(): e for e in particles.load_effect_index(ctx)}
        except Fail:
            by_name = {}
        for idx, eff_name in enumerate(effects):
            call = [eff_name, '--still', '--out', str(rdir), '--name', eff_name] + list(film_flags)
            if keep or idx < len(effects) - 1:
                call.append('--keep')
            film(call)
            info = by_name.get(eff_name.lower())
            if info:
                manifest = visual.load_manifest(rdir) or {}
                view = (manifest.get('views') or {}).get(eff_name)
                if view is not None:
                    view['details'] = particles.describe_effect(info)
                    write_text(rdir / 'manifest.json', json.dumps(manifest, indent=2) + '\n')

    if images:
        visual.record_board_images(rdir, images, mark_board=True)
    else:
        manifest = visual.load_manifest(rdir)
        if manifest is not None and manifest.get('kind') != 'board':
            manifest['kind'] = 'board'
            write_text(rdir / 'manifest.json', json.dumps(manifest, indent=2) + '\n')

    views = visual.discover_views(rdir)
    if views:
        visual.build_overview(rdir, build_sheet)
    index_html, info = visual.build_page(rdir, out_dir=out_dir, title=title, encoder=encoder, board=True)
    print('board: %s (%d candidates, %d reference images)' % (
        index_html, info['videos'] + info['stills'], info['images']))
    return 0


def main(argv):
    if not argv or argv[0] in ('-h', '--help', 'help'):
        print(__doc__.strip())
        return 0
    cmd, rest = argv[0], argv[1:]
    if cmd in ('find', 'show', 'copy', 'sprites', 'distort', 'film', 'board') and any(a in ('-h', '--help') for a in rest):
        print(__doc__.strip())
        return 0
    if cmd == 'find':
        return particles.cmd_find(rest)
    if cmd == 'show':
        return particles.cmd_show(rest)
    if cmd == 'copy':
        return particles.cmd_copy(rest)
    if cmd == 'sprites':
        return bc7.cmd_sprites(rest)
    if cmd == 'distort':
        return distort.cmd_distort(rest)
    if cmd == 'film':
        return film(rest)
    if cmd == 'board':
        return cmd_board(rest)
    if cmd == 'brief':
        return visual.cmd_brief(rest)
    if cmd == 'overview':
        return visual.cmd_overview(rest, build_sheet)
    if cmd == 'page':
        return visual.cmd_page(rest)
    raise Fail('usage: setk effect <find|show|copy|sprites|distort|film|board|brief|overview|page> ... (see setk effect help)')
