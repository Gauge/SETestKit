"""Offline CLI scenarios for the kit itself."""
import re
import subprocess
import sys
import unittest
from pathlib import Path

KIT = Path(__file__).resolve().parents[2]


def setk(*args):
    result = subprocess.run([sys.executable, str(KIT / 'setk'), *args], cwd=KIT,
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, encoding='utf-8')
    return result.returncode, result.stdout


class Version(unittest.TestCase):
    def test_version(self):
        code, out = setk('version')
        self.assertEqual(code, 0, out)
        self.assertIsNotNone(re.fullmatch(r'\d+\.\d+\.\d+\n', out), out)
        _, doctor = setk('doctor')
        self.assertEqual(doctor.splitlines()[0], 'SETestKit ' + out.strip(), doctor)


if __name__ == '__main__':
    unittest.main()
