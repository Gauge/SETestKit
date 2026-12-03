"""What setk do can do besides the bridge's commands: the screen, a mod's files in the world, expected errors."""
from . import faults, screen
from .common import Fail, read_text, write_text


def place(live, name):
    """Where the mod reads and writes a file of world storage: Storage/<mod>_<script folder>."""
    storage = live.world / 'Storage'
    there = sorted(storage.glob('%s_*/%s' % (live.folder, name)))
    scripts = live.mods / live.folder / 'Data' / 'Scripts'
    folders = sorted(d.name for d in scripts.iterdir() if d.is_dir()) if scripts.is_dir() else []
    if not there and not folders:
        raise Fail('the mod has no scripts, so no files in the world')
    return there[0] if there else storage / ('%s_%s' % (live.folder, folders[0])) / name


def said(words):
    return ' '.join(words).strip('"')


def put(live, name, *words):
    text = said(words)
    source = live.ctx.path(text) if text else None
    write_text(place(live, name), read_text(source) if source and source.is_file() else text)
    live.changed.touch()


def wrote(live, name, *words):
    file, wanted = place(live, name), said(words)
    if not file.is_file():
        return 'fail', '%s was not written; there are %s' % (name, ', '.join(sorted(f.name for f in file.parent.glob('*'))) or 'none')
    found = read_text(file)
    if not wanted:
        return 'say', found.strip()
    return ('pass', '') if wanted in found else ('fail', '%s has no %s: %s' % (name, wanted, ' '.join(found.split())[:300]))


def throws(live, *words):
    """An error the mod is meant to log. Any other still fails."""
    wanted = said(words)
    found = live.new_errors()
    meant = [f for f in found if wanted.lower() in ' '.join([f[0]] + f[1]).lower()]
    others = faults.describe([f for f in found if f not in meant], command=live.command)
    if meant and not others:
        return 'pass', ''
    return 'fail', '\n'.join((['no error with "%s" since the last command' % wanted] if not meant else []) + others)


STEPS = dict(screen.STEPS, put=put, wrote=wrote, throws=throws)
