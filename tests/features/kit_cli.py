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


class Report(unittest.TestCase):
    def test_report(self):
        _, guide = setk('guide')
        self.assertIn('setk how report', guide)
        code, out = setk('how', 'report')
        self.assertEqual(code, 0, out)
        self.assertIn('gh issue list --repo Gauge/SETestKit', out)
        self.assertIn('gh issue create --repo Gauge/SETestKit', out)
        self.assertIn('Post only with their approval.', out)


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

    def test_exact_member_comes_before_types(self):
        code, out = setk('search', 'GridSize', '--limit', '1')
        self.assertEqual(code, 0, out)
        self.assertRegex(out.splitlines()[0], r'::GridSize$')

    def test_member_uses(self):
        code, out = setk('search', 'uses', 'MyCubeGrid.AddBlock', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Game.Entities.MyCubeGrid::BuildBlock\n', out)
        code, out = setk('search', 'uses', 'MyCubeGrid::GridSize', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Engine.Utils.MyThirdPersonSpectator::Update\n', out)

    def test_inherited_member_uses(self):
        code, out = setk('search', 'uses', 'MyDoor.UpdateAfterSimulation', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Game.Entities.MyParallelEntityUpdateOrchestrator::UpdateAfterSimulation\n', out)
        self.assertIn('VRage.Game.Entity.MyEntity', out.splitlines()[-1])
        code, out = setk('search', 'uses', 'Sandbox.ModAPI.IMyDoor.OpenDoor')
        self.assertEqual(code, 0, out)
        self.assertIn('method Sandbox.Game.Entities.MyDoor::Sandbox.ModAPI.Ingame.IMyDoor.OpenDoor\n', out)
        self.assertIn('declared in Sandbox.ModAPI.Ingame.IMyDoor', out.splitlines()[-1])

    def test_multiple_targets(self):
        code, out = setk('search', 'uses', 'IMyCubeGrid')
        self.assertEqual(code, 0, out)
        self.assertIn('for VRage.Game.ModAPI.IMyCubeGrid, VRage.Game.ModAPI.Ingame.IMyCubeGrid', out.splitlines()[-1])
        code, out = setk('search', 'uses', 'MyVisualScriptLogicProvider.ShowNotification')
        self.assertIn(code, (0, 1), out)
        summary = out.splitlines()[-1]
        self.assertIn('Sandbox.Game.MyVisualScriptLogicProvider::ShowNotification', summary)
        self.assertIn('VRage.Game.VisualScripting.MyVisualScriptLogicProvider::ShowNotification', summary)
        code, out = setk('search', 'uses', 'OnBlockAdded')
        self.assertEqual(code, 0, out)
        summary = out.splitlines()[-1]
        self.assertEqual(summary.count('::OnBlockAdded'), 3, out)
        self.assertRegex(summary, r'\+[1-9]\d* more')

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

    def test_descendant_aliases(self):
        code, out = setk('search', 'derives', 'IMyDoor', '--all')
        self.assertEqual(code, 0, out)
        self.assertIn('for Sandbox.ModAPI.IMyDoor, Sandbox.ModAPI.Ingame.IMyDoor', out.splitlines()[-1])
        self.assertIn('type Sandbox.Game.Entities.MyDoor\n', out)
        for alias in ('implements', 'inherits'):
            self.assertEqual(setk('search', alias, 'IMyDoor', '--all'), (code, out))

    def test_types_before_members(self):
        code, out = setk('search', 'safe', 'zone')
        self.assertEqual(code, 0, out)
        answers = out.splitlines()[:-1]
        self.assertIn('type Sandbox.Game.Entities.MySafeZone', answers)
        self.assertTrue(all(line.startswith('type ') for line in answers), out)

    def test_accessors_hidden(self):
        for name, kind, prefixes in (('GridSize', 'property', ('get_', 'set_')),
                                     ('OnBlockAdded', 'event', ('add_', 'remove_'))):
            code, out = setk('search', 'Sandbox.Game.Entities.MyCubeGrid', name, '--all')
            self.assertEqual(code, 0, out)
            self.assertIn(f'{kind} Sandbox.Game.Entities.MyCubeGrid::{name}\n', out)
            for prefix in prefixes:
                self.assertNotIn(f'::{prefix}{name}\n', out)
        code, out = setk('search', 'MyCubeGrid::get_GridSiz')
        self.assertEqual(code, 1, out)
        self.assertIn('Try Sandbox.Game.Entities.MyCubeGrid::GridSize', out)
        self.assertNotIn('::get_GridSize', out)
        code, out = setk('search', 'uses', 'MyCubeGrid::get_GridSiz')
        self.assertEqual(code, 2, out)
        self.assertNotIn('::get_GridSize', out.split('. Try ')[-1])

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
        code, out = setk('search', 'derives', 'IMyDoro')
        self.assertEqual(code, 2, out)
        self.assertIn('Try Sandbox.ModAPI.IMyDoor', out)


if __name__ == '__main__':
    unittest.main()
