"""setk doctor [--all]: what each part of the kit needs on this machine, what is there, and what is missing.
By default prints only warnings, failures and ready; pass --all for the full list.
Starts nothing. Writes the kit's local.ini when there is none, Steam knows where the game is, and
SETK_BIN64 / SETK_MODS are unset. Exit 1 when something is missing.
"""
import os
import sys
from pathlib import Path

from . import update, version
from .common import KIT, WINDOWS, Context, Fail, heavy, load_average, write_text

if WINDOWS:
    from .game_windows import powershell_policy
else:
    from .game_linux import powershell_policy

BLOCKED_POLICIES = {'restricted', 'allsigned'}


def check_powershell(ok, warn, read_policy=None):
    policy = (read_policy or powershell_policy)()
    if not policy:
        return
    if policy.lower() in BLOCKED_POLICIES:
        kit_setk = str(KIT / 'setk')
        if ' ' in kit_setk:
            kit_setk = '"%s"' % kit_setk
        warn('PowerShell', '%s blocks setk.ps1; run Set-ExecutionPolicy -Scope CurrentUser RemoteSigned, use cmd.exe, or run py -3 %s' % (policy, kit_setk))
    else:
        ok('PowerShell', policy)


def main(argv):
    unknown = [a for a in argv if a != '--all']
    if unknown:
        raise Fail('usage: setk doctor [--all]')
    show_all = '--all' in argv
    ctx = Context()
    counts = {'MISS': 0, 'warn': 0}

    def line(mark):
        def show(what, detail=''):
            counts[mark] = counts.get(mark, 0) + 1
            if show_all or mark != 'ok':
                print('  %-5s %-22s %s' % (mark, what, detail))
        return show
    ok, missing, warn = line('ok'), line('MISS'), line('warn')
    has_game = bool(ctx.bin64) and (Path(ctx.bin64) / 'VRage.Game.dll').is_file()

    print('SETestKit ' + version.headline())
    if show_all:
        print('offline (setk check, lint, test, new)')
    ok('python', '%s, %s' % (sys.version.split()[0], sys.platform))
    check_powershell(ok, warn)
    code, sdks = heavy(['dotnet', '--list-sdks'])
    versions = [l.split()[0] for l in sdks.splitlines() if l[:1].isdigit()] if not code else []
    if any(int(v.split('.')[0]) >= 9 for v in versions):
        ok('dotnet', ' '.join(versions))
    else:
        missing('dotnet', '.NET SDK 9 or newer is needed (have: %s)' % (' '.join(versions) or 'none'))
    local = KIT / 'local.ini'
    if has_game:
        ok('game (binarypath)', ctx.bin64)
    else:
        missing('game (binarypath)', "'%s': set binarypath under [mdk] in %s, or SETK_BIN64" % (ctx.bin64, local))
    if has_game:
        got, _, diff = version.game_status(ctx.bin64)
        behind = update.behind(ctx.bin64)
        keen = update.keen_notice(ctx.bin64)
        extra = keen or behind
        if diff:
            warn('game version', '%s; %s' % (diff, extra) if extra else diff)
        elif extra:
            warn('game version', '%s; %s' % (got, extra) if got else extra)
        elif got:
            ok('game version', got)
        note = update.state(ctx.bin64).get('note')
        (warn if note else ok)('engine (setk sim)', note or ('works on this version of the game' if note == '' else 'new game: the first command that needs it checks it'))
    override = os.environ.get('SETK_BIN64') or os.environ.get('SETK_MODS')
    if not local.exists() and has_game and ctx.mods and not override:
        try:
            write_text(local, '; This machine only (not committed).\n[mdk]\nbinarypath=%s\noutput=%s\n' % (ctx.bin64, ctx.mods))
            ok('kit local.ini', 'written: %s' % local)
        except OSError:
            warn('kit local.ini', 'kit folder is read-only; set SETK_BIN64 / SETK_MODS or mdk.local.ini')
    else:
        (ok if local.exists() else warn)('kit local.ini', str(local) if local.exists() else 'none: the tests need binarypath there')
    (ok if ctx.config else warn)('mod (setk.ini)', str(ctx.config or 'none here; setk init writes one, setk new makes a mod'))

    if show_all:
        print('\nlive (setk live)')
    if not (ctx.mods and os.path.isdir(ctx.mods)):
        missing('Mods folder (output)', "'%s': set output in local.ini or SETK_MODS" % ctx.mods)
    elif has_game:
        ok('Mods folder (output)', ctx.mods)
        from .game import game
        running = game(ctx)
        running.doctor(ok, missing, warn)
        source = ctx.cfg('world', 'source')
        found = sorted((running.roaming / 'Saves').glob('*/' + source)) if source else []
        ok('source world', str(found[0]) if found else "the game's Empty World" + (", as no save is named '%s'" % source if source else ''))
        ok('Steam', 'running: the game signs in as you; LastSession.sbl is swapped and restored' if running.steam_running()
           else 'not running: the game plays as the offline user')
    load, gate = load_average(), float(os.environ.get('SETK_MAX_LOAD', '40'))
    ok('load', '%.1f (a full-size game, LIVE_LOW=0, waits above %g)' % (load, gate))

    summary = 'something is missing (MISS above)' if counts['MISS'] else 'ready, with warnings' if counts['warn'] else 'ready'
    print(('\n' if show_all else '') + summary)
    return 1 if counts['MISS'] else 0
