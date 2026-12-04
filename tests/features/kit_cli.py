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


class Search(unittest.TestCase):
    def test_names_and_limits(self):
        code, out = setk('search', 'MY CUBE', 'grid', '--limit', '1')
        self.assertEqual(code, 0, out)
        self.assertEqual(len(out.splitlines()), 2, out)
        self.assertIn('type Sandbox.Game.Entities.MyCubeGrid\n', out)
        self.assertRegex(out, r'\d+ matches \(showing 1, .*--all\)')
        code, out = setk('search', 'MyCubeGrid::AddBlock', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Game.Entities.MyCubeGrid::AddBlock\n', out)
        self.assertEqual(out.splitlines()[-1], f'{len(out.splitlines()) - 1} matches')

    def test_member_uses(self):
        code, out = setk('search', 'uses', 'MyCubeGrid.AddBlock', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Game.Entities.MyCubeGrid::BuildBlock\n', out)
        code, out = setk('search', 'uses', 'MyCubeGrid::GridSize', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Engine.Utils.MyThirdPersonSpectator::Update\n', out)

    def test_type_uses(self):
        code, out = setk('search', 'uses', 'Sandbox.Game.Entities.MyCubeGrid', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('field Sandbox.Definitions.MySpawnGroupDefinition::OnSpawnGroupGridsCreated\n', out)

    def test_descendants(self):
        code, out = setk('search', 'derives', 'Sandbox.ModAPI.IMyDoor', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('type Sandbox.Game.Entities.MyAirtightDoorGeneric\n', out)
        self.assertIn('type Sandbox.Game.Entities.MyAirtightHangarDoor\n', out)
        self.assertNotIn('type Sandbox.ModAPI.IMyDoor\n', out)
        code, out = setk('search', 'derives', 'MyAirtightDoorGeneric', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('type Sandbox.Game.Entities.MyAirtightHangarDoor\n', out)

    def test_suggestions(self):
        code, out = setk('search', 'MyCubeGird')
        self.assertEqual(code, 1, out)
        self.assertIn('Try Sandbox.Game.Entities.MyCubeGrid', out)
        code, out = setk('search', 'MyCubeGrid::AddBlok')
        self.assertEqual(code, 1, out)
        self.assertIn('Try Sandbox.Game.Entities.MyCubeGrid::AddBlock', out)
        code, out = setk('search', 'uses', 'MyCubeGrid::AddBlok')
        self.assertEqual(code, 2, out)
        self.assertIn('Try Sandbox.Game.Entities.MyCubeGrid::AddBlock', out)
        code, out = setk('search', 'derives', 'IMyDoor')
        self.assertEqual(code, 2, out)
        self.assertIn('Sandbox.ModAPI.IMyDoor', out)
        self.assertIn('Sandbox.ModAPI.Ingame.IMyDoor', out)


if __name__ == '__main__':
    unittest.main()
