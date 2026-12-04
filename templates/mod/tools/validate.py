"""Offline validation: build the mod (compiled against the game, checked against its script whitelist,
not packed) and the tests, then run the tests. Low priority, one build node.

  python tools/validate.py [--build-only]
"""
import os
import subprocess
import sys

os.chdir(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..'))
WINDOWS = os.name == 'nt'


def run(*cmd, quiet=False):
    """quiet: what it prints is kept back, up to the first failure; a pass prints its last line."""
    prefix = [] if WINDOWS else ['nice', '-n', '10']
    env = dict(os.environ, DOTNET_CLI_UI_LANGUAGE='en')
    done = subprocess.run(prefix + list(cmd), env=env, creationflags=0x4000 if WINDOWS else 0,  # BELOW_NORMAL
                          **(dict(stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding='utf-8', errors='replace') if quiet else {}))
    if quiet:
        out = done.stdout.strip()
        print(out[max(0, out.find('  Failed ')):] if done.returncode else out.splitlines()[-1])
    if done.returncode:
        sys.exit(done.returncode)


run('dotnet', 'build', '{{pascal}}.slnx', '-m:1', '-nr:false', '-v', 'quiet', '-clp:NoSummary', '-p:MdkBuildConfiguration=NoPackage')
if '--build-only' not in sys.argv:
    run('dotnet', 'test', 'tests/{{pascal}}.Tests', '--no-build', '--nologo', '--results-directory', 'out/validation', quiet=True)
