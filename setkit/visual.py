"""Round folders, overview sheets, plain-text briefs, and HTML/MP4 review pages for setk effect."""
import html as html_mod
import json
import re
import shutil
import subprocess
import sys
from datetime import datetime, timezone
from pathlib import Path

from . import png
from .common import Context, Fail, kit_out, read_text, write_text

DEFAULT_PANEL_W = 320
DEFAULT_PANEL_H = 180
H264_CANDIDATES = (
    'libx264', 'libopenh264', 'h264_videotoolbox',
    'h264_nvenc', 'h264_qsv', 'h264_amf', 'h264_vaapi',
)


def _now_iso():
    return datetime.now(timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ')


def _safe_name(text):
    return re.sub(r'[^A-Za-z0-9._-]+', '_', text).strip('_') or 'round'


def default_rounds_base(out_dir=None):
    if out_dir:
        return Path(out_dir)
    ctx = Context()
    return (ctx.root / 'out' / 'effect-film') if ctx.config else (kit_out() / 'effect-film')


def resolve_round_dir(round_arg, out_dir=None, create=False):
    """Resolves a round name (under out/effect-film/<round>) or explicit folder path."""
    if not round_arg:
        raise Fail('missing <round> name or folder path')
    raw = Path(round_arg)
    if raw.is_dir() or '/' in round_arg or '\\' in round_arg or round_arg.startswith('.'):
        p = raw
    else:
        p = default_rounds_base(out_dir) / _safe_name(round_arg)
    if create:
        p.mkdir(parents=True, exist_ok=True)
    return p


def git_commit_info(root=None):
    """Returns short git commit hash (with -dirty if modified), or None if not a git repo."""
    cwd = str(root) if root else None
    try:
        head = subprocess.run(['git', 'rev-parse', '--short', 'HEAD'], cwd=cwd, capture_output=True, text=True, timeout=5)
        sha = head.stdout.strip() if head.returncode == 0 else ''
        if not sha:
            return None
        st = subprocess.run(['git', 'status', '--porcelain'], cwd=cwd, capture_output=True, text=True, timeout=5)
        return (sha + '-dirty') if (st.returncode == 0 and st.stdout.strip()) else sha
    except (OSError, subprocess.SubprocessError):
        return None


# --- panel similarity & deduplication ------------------------------------------------------------

def _frame_diff_stats(w, h, rgb_a, rgb_b, thresh=14):
    step = max(1, min(w, h) // 64)
    stride = w * 3
    total = changed = diff_sum = 0
    for y in range(0, h, step):
        row_off = y * stride
        for x in range(0, w, step):
            o = row_off + x * 3
            dr = abs(rgb_a[o] - rgb_b[o])
            dg = abs(rgb_a[o + 1] - rgb_b[o + 1])
            db = abs(rgb_a[o + 2] - rgb_b[o + 2])
            d = dr if dr >= dg and dr >= db else (dg if dg >= db else db)
            total += 1
            diff_sum += d
            if d > thresh:
                changed += 1
    return (changed / float(total), diff_sum / float(total)) if total else (0.0, 0.0)


def panels_similar(w_a, h_a, rgb_a, w_b, h_b, rgb_b, thresh=14, changed_frac_thresh=0.004, mad_thresh=1.5):
    """True when two panels are nearly identical."""
    if w_a != w_b or h_a != h_b:
        if min(w_a, h_a, w_b, h_b) <= 0:
            return False
        w_t, h_t = min(w_a, w_b, 160), min(h_a, h_b, 90)
        _, _, rgb_a = png.resize(w_a, h_a, rgb_a, w_t, h_t)
        _, _, rgb_b = png.resize(w_b, h_b, rgb_b, w_t, h_t)
        w_a, h_a = w_t, h_t
    cfrac, mad = _frame_diff_stats(w_a, h_a, rgb_a, rgb_b, thresh=thresh)
    return cfrac < changed_frac_thresh and mad < mad_thresh


def dedup_panels(panels, changed_frac_thresh=0.004, mad_thresh=1.5):
    """Drops panels nearly identical to the previous kept panel (always keeps first and PEAK)."""
    if len(panels) <= 1:
        return list(panels), 0
    kept, dropped = [panels[0]], 0
    for panel in panels[1:]:
        _, tag, rgb, w, h = panel
        _, _, prgb, pw, ph = kept[-1]
        if tag != 'PEAK' and panels_similar(pw, ph, prgb, w, h, rgb,
                                            changed_frac_thresh=changed_frac_thresh,
                                            mad_thresh=mad_thresh):
            dropped += 1
        else:
            kept.append(panel)
    return kept, dropped


# --- round manifest & index ----------------------------------------------------------------------

def load_manifest(round_dir):
    p = Path(round_dir) / 'manifest.json'
    if not p.is_file():
        return None
    try:
        return json.loads(read_text(p))
    except (OSError, ValueError):
        return None


def record_view(round_dir, view_entry, commit=None, update_parent_index=False):
    """Adds or updates one filmed view in <round_dir>/manifest.json."""
    round_dir = Path(round_dir)
    round_dir.mkdir(parents=True, exist_ok=True)
    manifest = load_manifest(round_dir) or {'round': round_dir.name, 'updated': _now_iso(), 'commit': commit, 'views': {}}
    manifest['round'] = round_dir.name
    manifest['updated'] = _now_iso()
    if commit is not None:
        manifest['commit'] = commit
    elif not manifest.get('commit'):
        manifest['commit'] = git_commit_info()
    manifest.setdefault('views', {})[view_entry['name']] = view_entry
    write_text(round_dir / 'manifest.json', json.dumps(manifest, indent=2) + '\n')
    if update_parent_index:
        update_index(round_dir.parent)
    return manifest


def discover_views(round_dir):
    """Returns views from manifest.json plus any unmanifested *_anim/_sheet/_still PNGs in round_dir."""
    round_dir = Path(round_dir)
    if not round_dir.is_dir():
        return []
    manifest = load_manifest(round_dir)
    views, seen_stems = [], set()
    if manifest and isinstance(manifest.get('views'), dict):
        for name, entry in manifest['views'].items():
            item = dict(entry)
            item.setdefault('name', name)
            item['file_stem'] = item.get('file_stem') or _safe_name(name)
            seen_stems.add(item['file_stem'])
            views.append(item)
    by_stem = {}
    for p in sorted(round_dir.iterdir()):
        if not p.is_file() or p.name == 'overview.png':
            continue
        for kind, suffix in (('anim', '_anim.png'), ('sheet', '_sheet.png'), ('still', '_still.png')):
            if p.name.endswith(suffix):
                stem = p.name[:-len(suffix)]
                if stem not in seen_stems:
                    by_stem.setdefault(stem, {'name': stem, 'file_stem': stem, 'anim': None, 'sheet': None,
                                              'still': None, 'times': {}, 'settings': {}, 'summary': ''})[kind] = p.name
                break
    return views + [by_stem[s] for s in sorted(by_stem)]


def _is_round_dir(p):
    if not p.is_dir():
        return False
    if any((p / m).is_file() for m in ('manifest.json', 'brief.md', 'overview.png')):
        return True
    return any(c.is_file() and (c.name.endswith('_anim.png') or c.name.endswith('_sheet.png')) for c in p.iterdir())


def update_index(base_dir):
    """Writes a short <base_dir>/index.md listing all round folders."""
    base_dir = Path(base_dir)
    base_dir.mkdir(parents=True, exist_ok=True)
    lines = [
        '# Effect Rounds',
        '',
        'Write one `report.md` per round inside its folder next to its films; keep this index short.',
        '',
        '| Round | Updated | Commit | Views | Brief | Report |',
        '| --- | --- | --- | --- | --- | --- |',
    ]
    for rdir in (p for p in sorted(base_dir.iterdir()) if _is_round_dir(p)):
        manifest = load_manifest(rdir) or {}
        updated = (manifest.get('updated') or '')[:10] or '-'
        commit = manifest.get('commit') or '-'
        brief = '[brief.md](%s/brief.md)' % rdir.name if (rdir / 'brief.md').is_file() else '-'
        report = '[report.md](%s/report.md)' % rdir.name if (rdir / 'report.md').is_file() else '-'
        lines.append('| `%s` | %s | `%s` | %d | %s | %s |' % (
            rdir.name, updated, commit, len(discover_views(rdir)), brief, report))
    idx_path = base_dir / 'index.md'
    write_text(idx_path, '\n'.join(lines) + '\n')
    return idx_path


# --- overview contact sheet ----------------------------------------------------------------------

def parse_panel_size(spec):
    m = re.match(r'^(\d+)x(\d+)$', spec.strip().lower())
    if not m:
        raise Fail('--panel must be WxH, e.g. 320x180 (got %s)' % spec)
    pw, ph = int(m.group(1)), int(m.group(2))
    if pw < 64 or ph < 36 or pw > 1920 or ph > 1080:
        raise Fail('--panel size out of range (64x36..1920x1080): %s' % spec)
    return pw, ph


def _parse_at_spec(spec):
    out = {}
    for part in (p.strip() for p in spec.split(',') if p.strip()):
        k, v = (part.split('=', 1) if '=' in part else ('*', part))
        try:
            t = float(v.strip().rstrip('s'))
        except ValueError:
            raise Fail('--at time must be a number: %s' % part)
        if t < 0:
            raise Fail('--at time must be >= 0: %s' % part)
        out[k.strip()] = t
    if not out:
        raise Fail('--at needs seconds (e.g. 1.0 or start=1.0,landing=0.2)')
    return out


def _pick_key_frame(apng_path, view_entry, want_t=None):
    w, h, frames = png.load_apng(str(apng_path))
    if not frames:
        raise Fail('APNG has no frames: %s' % apng_path)
    times_info = view_entry.get('times') or {}
    acc = float(times_info.get('start') or 0.0)
    ts = []
    for delay, _ in frames:
        ts.append(acc)
        acc += delay if delay > 0 else 0.05
    if want_t is not None:
        idx = min(range(len(frames)), key=lambda i: abs(ts[i] - want_t))
        return ts[idx], '@%.2fs' % want_t, frames[idx][1], w, h
    if times_info.get('peak') is not None:
        t_peak = float(times_info['peak'])
        idx = min(range(len(frames)), key=lambda i: abs(ts[i] - t_peak))
        return ts[idx], 'PEAK', frames[idx][1], w, h
    if len(frames) == 1:
        return ts[0], 'PEAK', frames[0][1], w, h
    base = frames[0][1]
    best_i, best_score = len(frames) // 2, -1.0
    for i in range(1, len(frames)):
        cfrac, mad = _frame_diff_stats(w, h, frames[i][1], base, thresh=14)
        score = mad + cfrac * 100.0
        if score > best_score:
            best_score, best_i = score, i
    if best_score <= 0.1:
        best_i = len(frames) // 2
    return ts[best_i], 'PEAK', frames[best_i][1], w, h


def build_overview(round_dir, build_sheet_fn, at_spec=None, panel_w=DEFAULT_PANEL_W, panel_h=DEFAULT_PANEL_H, out_path=None):
    """Builds one overview contact sheet PNG for a round with each view's key frame, labelled."""
    round_dir = Path(round_dir)
    views = discover_views(round_dir)
    if not views:
        raise Fail('no views found in %s' % round_dir)
    panels = []
    for v in views:
        vname = v['name']
        want_t = (at_spec.get(vname) if at_spec and vname in at_spec else
                  at_spec.get(v.get('file_stem')) if at_spec and v.get('file_stem') in at_spec else
                  at_spec.get('*') if at_spec else None)
        anim_path = (round_dir / v['anim']) if v.get('anim') else None
        still_path = (round_dir / v['still']) if v.get('still') else None
        if anim_path and anim_path.is_file():
            t_sec, tag, rgb, fw, fh = _pick_key_frame(anim_path, v, want_t=want_t)
            panels.append(('%s t=%.2fs' % (vname, t_sec), tag, rgb, fw, fh))
        elif still_path and still_path.is_file():
            fw, fh, rgb = png.load(str(still_path))
            panels.append((vname, 'STILL', rgb, fw, fh))
    if not panels:
        raise Fail('no *_anim.png or *_still.png files found in %s' % round_dir)
    manifest = load_manifest(round_dir) or {}
    commit_s = (' | ' + manifest['commit']) if manifest.get('commit') else ''
    dest = Path(out_path) if out_path else (round_dir / 'overview.png')
    dest.parent.mkdir(parents=True, exist_ok=True)
    build_sheet_fn(
        dest,
        'Overview: %s (%d views%s)' % (round_dir.name, len(panels), commit_s),
        'Key frame per view (%dx%d). Open per-view *_sheet.png only when needed.' % (panel_w, panel_h),
        panels, [], panel_w=panel_w, panel_h=panel_h, dedup=False, cols=min(4, max(1, len(panels))),
    )
    cw, ch, _ = png.load(str(dest))
    return dest, {'width': cw, 'height': ch, 'views': len(panels), 'bytes': dest.stat().st_size}


def cmd_overview(argv, build_sheet_fn):
    round_arg = at_spec = out_path = base_out = None
    panel_w, panel_h = DEFAULT_PANEL_W, DEFAULT_PANEL_H
    i = 0
    while i < len(argv):
        a = argv[i]
        if a in ('--at', '--moments', '--panel', '--out', '--base'):
            if i + 1 >= len(argv):
                raise Fail('missing value for %s' % a)
            val = argv[i + 1]
            if a in ('--at', '--moments'):
                at_spec = _parse_at_spec(val)
            elif a == '--panel':
                panel_w, panel_h = parse_panel_size(val)
            elif a == '--out':
                out_path = val
            else:
                base_out = val
            i += 2
        elif a.startswith('-'):
            raise Fail('unknown option %s (see setk effect help)' % a)
        elif round_arg is None:
            round_arg, i = a, i + 1
        else:
            raise Fail('unexpected argument %s' % a)
    if not round_arg:
        raise Fail('usage: setk effect overview <round> [--at <sec|view=sec,...>] [--panel <WxH>] [--out <file>]')
    rdir = resolve_round_dir(round_arg, out_dir=base_out, create=False)
    if not rdir.is_dir():
        raise Fail('round folder not found: %s' % rdir)
    dest, info = build_overview(rdir, build_sheet_fn, at_spec=at_spec, panel_w=panel_w, panel_h=panel_h, out_path=out_path)
    print('overview: %s (%dx%d, %d views, %d KB)' % (dest, info['width'], info['height'], info['views'], info['bytes'] // 1024))
    return 0


# --- plain-file brief ----------------------------------------------------------------------------

def cmd_brief(argv):
    round_arg = src_file = base_out = None
    adds, use_stdin, clear = [], False, False
    i = 0
    while i < len(argv):
        a = argv[i]
        if a in ('--add', '--file', '--out'):
            if i + 1 >= len(argv):
                raise Fail('missing value for %s' % a)
            if a == '--add':
                adds.append(argv[i + 1])
            elif a == '--file':
                src_file = argv[i + 1]
            else:
                base_out = argv[i + 1]
            i += 2
        elif a == '--stdin':
            use_stdin, i = True, i + 1
        elif a == '--clear':
            clear, i = True, i + 1
        elif a.startswith('-'):
            raise Fail('unknown option %s (see setk effect help)' % a)
        elif round_arg is None:
            round_arg, i = a, i + 1
        else:
            raise Fail('unexpected argument %s' % a)
    if not round_arg:
        raise Fail('usage: setk effect brief <round> [--add "<view, t=1.0s: statement>" ...] [--file <path> | --stdin] [--clear]')
    writing = bool(adds or src_file or use_stdin or clear)
    rdir = resolve_round_dir(round_arg, out_dir=base_out, create=writing)
    bp = rdir / 'brief.md'
    if not writing:
        if not bp.is_file() or not read_text(bp).strip():
            print('brief: none in %s' % rdir)
            return 0
        print(read_text(bp).rstrip())
        return 0
    lines = [] if clear or not bp.is_file() else [l for l in read_text(bp).splitlines() if l.strip()]
    incoming = list(adds)
    if src_file:
        p = Path(src_file)
        if not p.is_file():
            raise Fail('brief file not found: %s' % src_file)
        incoming.extend(read_text(p).splitlines())
    if use_stdin:
        incoming.extend(sys.stdin.read().splitlines())
    added = [l.strip() for l in incoming if l.strip() and not l.strip().startswith('#')]
    if not clear and not added:
        raise Fail('no statements given (pass --add, --file, or --stdin)')
    lines.extend(added)
    write_text(bp, ('\n'.join(lines) + '\n') if lines else '')
    if (rdir.parent / 'index.md').is_file() or rdir.parent == default_rounds_base(base_out):
        update_index(rdir.parent)
    print('brief: %s (%d lines)' % (bp, len(lines)))
    return 0


# --- HTML/MP4 review page ------------------------------------------------------------------------

def find_h264_encoder(ffmpeg_bin='ffmpeg'):
    """Returns the best available H.264 encoder in ffmpeg, or raises Fail if none exist."""
    try:
        res = subprocess.run([ffmpeg_bin, '-hide_banner', '-encoders'], capture_output=True, text=True, timeout=10)
    except FileNotFoundError:
        raise Fail('ffmpeg not found on PATH (needed to encode H.264 MP4 videos for review page)')
    except (OSError, subprocess.SubprocessError) as exc:
        raise Fail('failed to run ffmpeg: %s' % exc)
    if res.returncode != 0:
        raise Fail('ffmpeg -encoders failed: %s' % (res.stderr.strip() or res.stdout.strip()))
    available = {m.group(1) for line in res.stdout.splitlines() for m in [re.match(r'^\s*V\S*\s+(\S+)', line)] if m}
    for cand in H264_CANDIDATES:
        if cand in available:
            return cand
    raise Fail('no H.264 encoder found in ffmpeg (checked: %s)' % ', '.join(H264_CANDIDATES))


def encode_apng_to_mp4(apng_path, mp4_path, encoder, ffmpeg_bin='ffmpeg'):
    cmd = [
        ffmpeg_bin, '-y', '-hide_banner', '-loglevel', 'error',
        '-i', str(apng_path), '-c:v', encoder, '-pix_fmt', 'yuv420p',
        '-vf', 'scale=trunc(iw/2)*2:trunc(ih/2)*2', '-movflags', '+faststart',
    ]
    if encoder == 'libx264':
        cmd.extend(['-crf', '20', '-preset', 'medium'])
    cmd.append(str(mp4_path))
    res = subprocess.run(cmd, capture_output=True, text=True, timeout=120)
    if res.returncode != 0:
        raise Fail('ffmpeg (%s) failed on %s: %s' % (encoder, Path(apng_path).name, res.stderr.strip() or 'unknown error'))
    return Path(mp4_path)


def record_board_images(round_dir, image_paths, mark_board=True):
    """Copies user reference images into <round_dir>/refs/ and records them in manifest.json."""
    round_dir = Path(round_dir)
    round_dir.mkdir(parents=True, exist_ok=True)
    manifest = load_manifest(round_dir) or {'round': round_dir.name, 'updated': _now_iso(), 'commit': git_commit_info(), 'views': {}}
    manifest['round'] = round_dir.name
    manifest['updated'] = _now_iso()
    if mark_board:
        manifest['kind'] = 'board'
    images = list(manifest.get('images') or [])
    by_file = {img['file']: img for img in images if isinstance(img, dict) and img.get('file')}
    refs_dir = round_dir / 'refs'
    for raw in image_paths:
        src = Path(raw)
        if not src.is_file():
            raise Fail('reference image not found: %s' % raw)
        refs_dir.mkdir(parents=True, exist_ok=True)
        fname = _safe_name(src.stem) + src.suffix.lower()
        dest = refs_dir / fname
        if src.resolve() != dest.resolve():
            shutil.copy2(str(src), str(dest))
        rel = 'refs/' + fname
        entry = {'name': src.stem, 'file': rel}
        if rel in by_file:
            by_file[rel].update(entry)
        else:
            images.append(entry)
            by_file[rel] = entry
    manifest['images'] = images
    write_text(round_dir / 'manifest.json', json.dumps(manifest, indent=2) + '\n')
    return manifest


def _copy_if_needed(src, dest):
    dest.parent.mkdir(parents=True, exist_ok=True)
    if src.resolve() != dest.resolve():
        shutil.copy2(str(src), str(dest))


def build_page(rdir, out_dir=None, title=None, encoder=None, images=None, board=False):
    """Builds a self-contained HTML (+ H.264 MP4 / still PNG / reference images) page for a round."""
    rdir = Path(rdir)
    if not rdir.is_dir():
        raise Fail('round folder not found: %s' % rdir)
    if images:
        record_board_images(rdir, images, mark_board=board)
    manifest = load_manifest(rdir) or {}
    is_board = board or manifest.get('kind') == 'board'
    views = [v for v in discover_views(rdir)
             if (v.get('anim') and (rdir / v['anim']).is_file()) or (v.get('still') and (rdir / v['still']).is_file())]
    ref_images = [img for img in (manifest.get('images') or []) if isinstance(img, dict) and img.get('file') and (rdir / img['file']).is_file()]
    if not views and not ref_images:
        raise Fail('no *_anim.png or *_still.png films found in %s' % rdir)

    has_anims = any(v.get('anim') and (rdir / v['anim']).is_file() for v in views)
    enc = (encoder or find_h264_encoder()) if has_anims else None
    page_dir = Path(out_dir) if out_dir else (rdir / 'page')
    page_dir.mkdir(parents=True, exist_ok=True)
    esc = html_mod.escape
    cards = []
    video_count = still_count = 0
    for v in views:
        stem = _safe_name(v.get('file_stem') or v['name'])
        anim_p = (rdir / v['anim']) if v.get('anim') and (rdir / v['anim']).is_file() else None
        still_p = (rdir / v['still']) if v.get('still') and (rdir / v['still']).is_file() else None
        if anim_p:
            mp4 = stem + '.mp4'
            encode_apng_to_mp4(anim_p, page_dir / mp4, enc)
            poster_attr = ''
            if still_p:
                poster_name = stem + '_still.png'
                _copy_if_needed(still_p, page_dir / poster_name)
                poster_attr = ' poster="%s"' % esc(poster_name)
            media = '<video src="%s"%s controls autoplay loop muted playsinline preload="metadata"></video>' % (esc(mp4), poster_attr)
            video_count += 1
        else:
            still_name = stem + '_still.png'
            _copy_if_needed(still_p, page_dir / still_name)
            media = '<img src="%s" alt="%s">' % (esc(still_name), esc(v['name']))
            still_count += 1
        details = v.get('details') or {}
        meta_bits = []
        if details.get('looks'):
            meta_bits.append('<span><b>Looks:</b> %s</span>' % esc(details['looks']))
        size_dur = [x for x in (
            ('<b>Size:</b> %s' % esc(details['size'])) if details.get('size') else '',
            ('<b>Duration:</b> %s' % esc(details['duration'])) if details.get('duration') else '',
        ) if x]
        if size_dur:
            meta_bits.append('<span>%s</span>' % ' &middot; '.join(size_dur))
        if v.get('summary'):
            meta_bits.append('<span>%s</span>' % esc(v['summary']))
        cards.append('  <figure>%s<figcaption>%s%s</figcaption></figure>' % (media, esc(v['name']), ''.join(meta_bits)))

    refs_html = ''
    if ref_images:
        ref_cards = []
        for img in ref_images:
            src = rdir / img['file']
            rel = img['file']
            _copy_if_needed(src, page_dir / rel)
            ref_cards.append('  <figure><img src="%s" alt="%s"><figcaption>%s</figcaption></figure>' % (
                esc(rel), esc(img.get('name') or src.stem), esc(img.get('name') or src.stem)))
        refs_html = '<h2>Reference pictures</h2>\n<div class="grid refs">\n%s\n</div>\n' % '\n'.join(ref_cards)
    elif is_board:
        refs_html = (
            '<h2>Reference pictures</h2>\n'
            '<p class="placeholder">No user reference pictures added yet. Add them with '
            '<code>setk effect board %s --image &lt;file&gt;</code>.</p>\n' % esc(rdir.name)
        )

    ov_html = ''
    if (rdir / 'overview.png').is_file():
        _copy_if_needed(rdir / 'overview.png', page_dir / 'overview.png')
        ov_html = '<details><summary>Overview sheet</summary><img src="overview.png" alt="Overview"></details>\n'

    meta = [p for p in (('commit ' + manifest['commit']) if manifest.get('commit') else '',
                        (manifest['updated'][:16].replace('T', ' ') + ' UTC') if manifest.get('updated') else '',
                        '%d candidates' % len(cards) if is_board else '%d views' % len(cards),
                        ('%d reference pictures' % len(ref_images)) if ref_images else '') if p]
    default_title = ('Reference Board: %s' if is_board else 'Effect Review: %s') % rdir.name
    page_title = esc(title or default_title)
    candidates_heading = '<h2>Game effect candidates</h2>\n' if (is_board and cards) else ''
    candidates_grid = ('<div class="grid">\n%s\n</div>\n' % '\n'.join(cards)) if cards else ''
    html_text = (
        '<!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">'
        '<title>%s</title><style>'
        ':root{--bg:#f6f7f9;--fg:#15181d;--muted:#5b6472;--card:#fff;--line:#dde1e7}'
        '@media(prefers-color-scheme:dark){:root{--bg:#0d1014;--fg:#e7ebf0;--muted:#9aa4b2;--card:#151a21;--line:#262d37}}'
        '*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--fg);font:15px/1.5 system-ui,sans-serif}'
        'main{max-width:1120px;margin:0 auto;padding:24px 16px 40px}h1{font-size:1.5rem;margin:0 0 4px}'
        'h2{font-size:1.1rem;margin:20px 0 10px}'
        '.meta{color:var(--muted);margin:0 0 18px;font-size:.9rem}'
        '.placeholder{color:var(--muted);background:var(--card);border:1px dashed var(--line);border-radius:10px;padding:12px 14px;font-size:.9rem}'
        '.grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(300px,1fr));gap:16px}'
        'figure{margin:0;background:var(--card);border:1px solid var(--line);border-radius:10px;padding:8px}'
        'video,figure img{width:100%%;display:block;background:#000;border-radius:6px;aspect-ratio:16/9;object-fit:contain}'
        'figcaption{padding:8px 4px 2px;font-weight:600;font-size:.9rem}'
        'figcaption span{display:block;font-weight:400;color:var(--muted);font-size:.82rem;margin-top:2px}'
        'details{margin:0 0 18px;background:var(--card);border:1px solid var(--line);border-radius:10px;padding:8px 12px}'
        'details img{width:100%%;margin-top:8px;border-radius:6px;display:block}'
        '</style></head><body><main><h1>%s</h1><p class="meta">%s</p>\n%s%s%s%s</main></body></html>\n'
    ) % (page_title, page_title, ' &middot; '.join(esc(m) for m in meta), ov_html, candidates_heading, candidates_grid, refs_html)
    index_html = page_dir / 'index.html'
    write_text(index_html, html_text)
    return index_html, {'videos': video_count, 'stills': still_count, 'images': len(ref_images), 'encoder': enc}


def cmd_page(argv):
    round_arg = out_dir = title = encoder = base_out = None
    images = []
    i = 0
    while i < len(argv):
        a = argv[i]
        if a in ('--out', '--title', '--encoder', '--base', '--image'):
            if i + 1 >= len(argv):
                raise Fail('missing value for %s' % a)
            val = argv[i + 1]
            if a == '--out':
                out_dir = val
            elif a == '--title':
                title = val
            elif a == '--encoder':
                encoder = val
            elif a == '--image':
                images.append(val)
            else:
                base_out = val
            i += 2
        elif a.startswith('-'):
            raise Fail('unknown option %s (see setk effect help)' % a)
        elif round_arg is None:
            round_arg, i = a, i + 1
        else:
            raise Fail('unexpected argument %s' % a)
    if not round_arg:
        raise Fail('usage: setk effect page <round> [--out <dir>] [--title <text>] [--encoder <name>] [--image <file>]')
    rdir = resolve_round_dir(round_arg, out_dir=base_out, create=False)
    index_html, info = build_page(rdir, out_dir=out_dir, title=title, encoder=encoder, images=images)
    if info['videos']:
        print('page: %s (%d videos, encoder=%s)' % (index_html, info['videos'], info['encoder']))
    else:
        print('page: %s (%d stills, %d reference images)' % (index_html, info['stills'], info['images']))
    return 0
