"""Offline validation: build the mod (compiled against the game, checked against its script whitelist,
not packed) and the tests, then run the tests. Low priority, one build node.

  python tools/validate.py [--build-only]
"""
import os
import subprocess
import sys

os.chdir(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..'))
WINDOWS = os.name == 'nt'


def run(*cmd):
    prefix = [] if WINDOWS else ['nice', '-n', '10']
    status = subprocess.run(prefix + list(cmd), creationflags=0x4000 if WINDOWS else 0).returncode  # BELOW_NORMAL
    if status:
        sys.exit(status)


run('dotnet', 'build', '{{pascal}}.slnx', '-m:1', '-nr:false', '-v', 'quiet', '-clp:NoSummary', '-p:MdkBuildConfiguration=NoPackage')
if '--build-only' not in sys.argv:
    run('dotnet', 'test', 'tests/{{pascal}}.Tests', '--no-build', '-v', 'quiet', '--results-directory', 'out/validation')
