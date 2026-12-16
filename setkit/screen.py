"""Commands that use the screen, the keyboard and the mouse, for what scripts cannot reach.

A place on the screen is in pixels, or in percent of it (50%,10%). A part is left,top,width,height.
"""
import time

from . import png
from .common import Fail
from .game import env

# How different a pixel's red, green or blue (0-255) must be to count, after shrinking away the renderer's noise.
STEP = 40


def pixels(text, size):
    try:
        return int(float(text[:-1]) * size / 100 if text.endswith('%') else float(text))
    except ValueError:
        raise Fail("'%s' is not a place on the screen: pixels, or percent like 50%%" % text)


def part(frame, text):
    """The part of a frame that text names, or all of it."""
    width, height, rgb = frame
    if not text:
        return frame
    edges = text.split(',')
    if len(edges) != 4:
        raise Fail("'%s' is not a part of the screen: left,top,width,height" % text)
    x, y, w, h = (pixels(e, height if i % 2 else width) for i, e in enumerate(edges))
    if x < 0 or y < 0 or w < 1 or h < 1 or x + w > width or y + h > height:
        raise Fail('%s is outside the screen (%dx%d)' % (text, width, height))
    return w, h, b''.join(rgb[((y + r) * width + x) * 3:((y + r) * width + x + w) * 3] for r in range(h))


def changed(a, b):
    """Percent of the picture that differs."""
    if a[:2] != b[:2]:
        return 100.0
    far = [abs(p - q) > STEP for p, q in zip(a[2], b[2])]
    return 100.0 * sum(map(max, far[0::3], far[1::3], far[2::3])) / (a[0] * a[1])


def not_held(game, names):
    """A key or click on what is held would let go of it in the game, but not in the engine: neither does."""
    held = [n for n in names if game.is_held(n)]
    if held:
        raise Fail('%s is held: release it first' % '+'.join(held))


def key(live, chord, hold='200'):
    not_held(live.game, chord.split('+'))
    live.game.key(chord, int(hold))


def click(live, x, y, button='1'):
    not_held(live.game, ['mouse%s' % button])
    width, height = live.game.size()
    live.game.click(pixels(x, width), pixels(y, height), int(button))


HOLDING = []  # games that hold a key or button: let go when the commands end, whatever happened


def hold(live, chord, x=None, y=None):
    """Keys and mouse buttons (mouse1-3) stay down until release, or until the commands end."""
    game = live.game
    if (x is None) != (y is None):
        raise Fail('hold <chord> [<x> <y>]: a place needs both')
    if x is not None:
        width, height = game.size()
        x, y = pixels(x, width), pixels(y, height)
    if game not in HOLDING:
        HOLDING.append(game)
    game.hold(chord, x, y)


def release(live, chord=''):
    live.game.release(chord)


def let_go():
    """Lets go of everything still held. Real input left down would stay down after setk ends."""
    failed = []
    while HOLDING:
        game = HOLDING.pop()
        try:
            game.release()   # also with nothing held: on Windows that gives the player's window back
        except Fail as e:
            failed.append(str(e))
    return failed


def type_(live, *text):
    live.game.type(' '.join(text))


def shot(live, name='shot', where=''):
    path = live.ctx.state / (name + '.png')
    png.save(path, *(part(live.game.frame(), where) if where else png.shrink(*live.game.frame(), .35)))
    return 'say', str(path)


def looks(live, name, where='', *options):
    """Compares with the picture kept from the first time. Waits for it, as menus and lights take a moment."""
    if '=' in where:
        where, options = '', (where,) + options
    given = dict(o.split('=', 1) for o in options if '=' in o)
    wrong = [o for o in options if o.split('=')[0] not in ('within', 'off')]
    if wrong:
        raise Fail('looks has no option %s; it has within=<seconds> and off=<percent>' % wrong[0])
    within, off = float(given.get('within', 3)), float(given.get('off', 1))
    kept = live.ctx.path(live.ctx.cfg('live', 'scenarios', 'tests/live/scenarios')) / 'looks' / (name + '.png')

    def now():
        return png.shrink(*part(live.game.frame(), where), .5)
    if not kept.is_file() or env('SETK_ACCEPT', '0') == '1':
        time.sleep(within)
        kept.parent.mkdir(parents=True, exist_ok=True)
        png.save(kept, *now())
        return 'note', 'kept as what %s looks like, check it: %s' % (name, kept)
    before, limit = png.load(kept), time.time() + within
    while True:
        picture = now()
        share = changed(picture, before)
        if share <= off:
            return 'pass', ''
        if time.time() > limit:
            break
        time.sleep(.25)
    path = live.ctx.state / (name + '-now.png')
    png.save(path, *picture)
    return 'fail', '%.3g%% of %s looks different (%s, was %s). If that is right: SETK_ACCEPT=1' % (share, name, path, kept)


STEPS = {'key': key, 'click': click, 'hold': hold, 'release': release, 'type': type_, 'shot': shot, 'looks': looks}
