"""setk test                                        run the mod's tests ([tests] command in setk.ini)
setk mutate <file> <find> <replace> [-- <command>]

A mutation check: does the test suite notice when this code is wrong? Replaces the first exact
occurrence of <find> in <file> with <replace> (plain text; it must occur), runs the tests, and ALWAYS
puts the file back, even on Ctrl-C. Reports KILLED (a test failed: good) or SURVIVED (every test still
passed: the behaviour is untested). A mutant the compiler rejects counts as killed, and says so.

The tests are [tests] command in setk.ini, run from the mod root. Exit status: 0 killed, 1 survived,
2 usage or setup error.
"""
import re
import shutil
import signal
from pathlib import Path

from .common import Context, Fail, run_configured


def command(ctx):
    found = ctx.cfg('tests', 'command')
    if not found:
        raise Fail('setk.ini has no [tests] command')
    return found


def run(cmd, cwd):
    code, output = run_configured(cmd, cwd)
    if code in (126, 127, 9009):  # the shell could not run it: not a verdict on the tests
        raise Fail('could not run: %s\n%s' % (cmd, output.strip()))
    return code, output


def interrupt(*_):
    raise KeyboardInterrupt


def test(argv):
    ctx = Context().need_mod()
    code, output = run(' '.join([command(ctx)] + argv), ctx.root)
    print(output.rstrip())
    return 1 if code else 0


def main(argv):
    if len(argv) < 3:
        print(__doc__)
        return 2
    path, find, replace = Path(argv[0]).resolve(), argv[1], argv[2]
    ctx = Context().need_mod()
    if argv[3:4] == ['--'] and argv[4:]:
        cmd, cwd = ' '.join(argv[4:]), Path.cwd()
    else:
        cmd, cwd = command(ctx), ctx.root
    if not path.is_file():
        raise Fail('no file %s' % path)
    backup = ctx.state / ('mutate.%s.original' % path.name)
    if backup.exists():
        raise Fail('%s exists: a previous mutation was not restored; compare it with %s and put it back by hand' % (backup, path))

    raw = path.read_bytes()  # bytes: the BOM and line endings stay as they are
    count = raw.count(find.encode('utf-8'))
    if not count:
        raise Fail('the text to replace does not occur in %s' % path)
    if count > 1:
        print('setk: %d occurrences; mutating the first' % count)
    shutil.copy2(path, backup)
    signal.signal(signal.SIGTERM, interrupt)
    try:
        path.write_bytes(raw.replace(find.encode('utf-8'), replace.encode('utf-8'), 1))
        print("mutated %s: '%s' -> '%s'\nrunning: %s" % (path, find, replace, cmd), flush=True)
        code, output = run(cmd, cwd)
    finally:
        shutil.copy2(backup, path)
        backup.unlink()
    log = ctx.state / 'mutate.log'
    log.write_text(output, encoding='utf-8')
    if not code:
        print('SURVIVED: every test passed with the mutation (log: %s)' % log)
        return 1
    if re.search(r'error (CS|MDK)\d+', output):
        print('KILLED (by the compiler: the mutant did not build; pick one that does)')
    else:
        print('KILLED: the tests failed, as they should')
    for line in [l for l in output.splitlines() if re.search(r'^\s+Failed |error |FAIL', l)][:8]:
        print(line)
    return 0
