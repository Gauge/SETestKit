"""setk selftest [--quick] [--live]: the kit's own tests.

  always   ini parsing; folder links; screenshots; world building from a synthetic save; lint finds each
           planted mistake in a broken mod and nothing else; setk do's script handling, log faults, scenario names
  default  also: the test library's own tests; setk new scaffolds a mod into out/selftest, whose tests, lint and check pass; init reads
           it back; check catches a whitelist violation; mutate kills a mutant
  --quick  skip the scaffold (no dotnet builds)
  --live   also: setk live e2e on the scaffold (boots the game; waits for the load gate), then removes
           the scaffold's Mods folder and test world
Exit 1 on any failure.
"""
import os
import re
import subprocess
import sys
import zlib
from pathlib import Path
from types import SimpleNamespace

from . import control, faults, png, scenarios, screen, world
from .common import KIT, Context, is_link, link_folder, load_average, read_ini, read_text, remove, heavy, run_configured, write_text

SECTOR = '''<MyObjectBuilder_Sector xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <SectorObjects>
    <MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_CubeGrid"><DisplayName>PlayerShip</DisplayName></MyObjectBuilder_EntityBase>
    <MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_Character">
      <PositionAndOrientation><Position x="100" y="200" z="300" /><Forward x="0" y="0" z="-1" /><Up x="0" y="1" z="0" /><Orientation><X>0</X><Y>0</Y><Z>0</Z><W>1</W></Orientation></PositionAndOrientation>
    </MyObjectBuilder_EntityBase>
  </SectorObjects>
</MyObjectBuilder_Sector>
'''
CHECKPOINT = '''<MyObjectBuilder_Checkpoint>
  <SessionName>Old</SessionName>
  <Settings>
    <EnableSpectator>false</EnableSpectator>
  </Settings>
  <Mods />
</MyObjectBuilder_Checkpoint>
'''
GRIDS = '''def grids(kit):
    a = kit.grid('Rig', [kit.block(kit.LARGE_ARMOUR, (0, 0, 0)), kit.block('LargeRotor', (1, 0, 0), xsi='MyObjectBuilder_MotorRotor', key='r')], kit.at(), static=True)
    b = kit.grid('Ship', [kit.block('LargeStator', (0, 0, 0), extra=lambda: '<TopBlockId>%d</TopBlockId>' % kit.id('r'))], kit.at((0, 2, 0)), size='Small')
    return [a, b]
'''
BLOCKS = r'''<?xml version="1.0"?>
<Definitions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <CubeBlocks>
    <Definition xsi:type="MyObjectBuilder_UpgradeModuleDefinition">
      <Id><TypeId>UpgradeModule</TypeId><SubtypeId>Box</SubtypeId></Id>
      <CubeSize>Large</CubeSize><BlockPairName>Box</BlockPairName>
      <Model>Models\box.mwm</Model>
      <Icon>Textures\GUI\Icons\Cubes\nothing_here.dds</Icon>
    </Definition>
    <Definition>
      <Id><TypeId>MyObjectBuilder_UpgradeModule</TypeId><SubtypeId>Box</SubtypeId></Id>
      <CubeSize>Large</CubeSize><BlockPairName>Crate</BlockPairName>
      <Model>Models\BOX.mwm</Model>
    </Definition>
    <Definition>
      <Id><TypeId>UpgradeModule</TypeId><SubtypeId>Crate</SubtypeId></Id>
      <CubeSize>Large</CubeSize><BlockPairName>Crate</BlockPairName>
      <BuildProgressModels><Model BuildPercentUpperBound="1.0" File="Models\gone.mwm" /></BuildProgressModels>
    </Definition>
  </CubeBlocks>
  <EntityContainers>
    <Container><Id><TypeId>UpgradeModule</TypeId><SubtypeId>Box</SubtypeId></Id></Container>
  </EntityContainers>
</Definitions>
'''
COMPONENT = '''[MyEntityComponentDescriptor(typeof(MyObjectBuilder_UpgradeModule), false, "Box", "NoSuchBlock")]
public class Comp { static readonly Guid Key = new Guid("0f8a7c55-1111-2222-3333-444455556666"); void Save() { Entity.Storage[Key] = "x"; } }
'''
passed = failed = 0


def check(ok, what, detail=''):
    global passed, failed
    passed, failed = passed + bool(ok), failed + (not ok)
    print('  %s %s' % ('PASS' if ok else 'FAIL', what), flush=True)
    if not ok and detail:
        print('\n'.join('       ' + line for line in str(detail).splitlines()[:15]))


def setk(*args, cwd=None):
    """Runs setk as its own process, so each test sees what a person would."""
    env = {k: v for k, v in os.environ.items() if k != 'SETK_CONFIG'}
    p = subprocess.run([sys.executable, str(KIT / 'setk')] + [str(a) for a in args], cwd=cwd and str(cwd), env=env,
                       stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    return p.returncode, p.stdout.decode('utf-8', 'replace').replace('\r\n', '\n')


def test_basics(work):
    print('basics')
    write_text(work / 't.ini', '; comment\n[mod]\nname = Grid Garage        ; trailing comment\nproject=gridstorage.csproj\n'
                               '[world]\nset = A=1, B = two\nname =   ; none\n')
    ini = read_ini(work / 't.ini')
    check(ini['mod']['name'] == 'Grid Garage' and ini['mod']['project'] == 'gridstorage.csproj', 'ini: trailing comments, spaces around =', ini)
    check(ini['world'] == {'set': 'A=1, B = two', 'name': ''}, 'ini: values containing =, empty values', ini)

    real = work / 'real folder'
    write_text(real / 'kept.txt', 'x')
    link_folder(work / 'link', real)
    check(is_link(work / 'link') and (work / 'link' / 'kept.txt').is_file() and not is_link(real), 'links: a folder link works')
    link_folder(work / 'link', real)
    remove(work / 'link')
    check(not (work / 'link').exists() and (real / 'kept.txt').is_file(), 'links: removing one keeps what it points to')

    code, out = run_configured('python -c "print(6*7)"', work)
    check(code == 0 and out.strip() == '42', 'commands: python in setk.ini is this Python', out)
    check(load_average() >= 0, 'load: measured')

    size = png.shrink(4, 2, bytes([10, 20, 30] * 4 + [30, 40, 50] * 4), .5)
    png.save(work / 'a.png', *size)
    data = (work / 'a.png').read_bytes()
    pixels = zlib.decompress(data[data.index(b'IDAT') + 4:data.index(b'IEND') - 8])
    check(size[:2] == (2, 1) and pixels == b'\0' + bytes([20, 30, 40] * 2), 'screenshots: shrunk and written as PNG', pixels)
    check(png.load(work / 'a.png') == size, 'screenshots: read back')
    frame = (4, 2, bytes(range(24)))
    check(screen.part(frame, '25%,50%,50%,50%') == screen.part(frame, '1,1,2,1') == (2, 1, bytes(range(15, 21))), 'screenshots: a part')
    check(screen.changed((2, 1, bytes(6)), (2, 1, bytes([0, 0, 0, 0, 99, 0]))) == 50, 'screenshots: compared')


def test_world(work):
    print('world')
    src = work / 'save' / 'Source'
    write_text(src / 'SANDBOX_0_0_0_.sbs', SECTOR)
    for f in ('Sandbox.sbc', 'Sandbox_config.sbc'):
        write_text(src / f, CHECKPOINT)
    write_text(src / 'planet.vx2', 'planet')
    write_text(work / 'cfg.json', '{}')
    write_text(work / 'grids.py', GRIDS)

    def build(name):
        world.build(src, work / 'save' / name, ['ModA', 'LT.123'], work / 'grids.py',
                    ['TrashRemovalEnabled=false', 'EnableSpectator=true'], ['Storage/x/cfg.json=%s' % (work / 'cfg.json')])
        return work / 'save' / name
    w = build('World')
    s, c = read_text(w / 'SANDBOX_0_0_0_.sbs'), read_text(w / 'Sandbox.sbc')
    check('PlayerShip' not in s, "drops the save's grids")
    check('<DisplayName>Rig</DisplayName>' in s and '<GridSizeEnum>Small</GridSizeEnum>' in s, 'adds the test grids')
    rotor = re.search(r'LargeRotor</SubtypeName>\s*<EntityId>(\d+)', s)
    check(rotor and '<TopBlockId>%s</TopBlockId>' % rotor.group(1) in s, 'kit.id(key) links blocks across grids')
    check('<Position x="100.0" y="203.0" z="285.0" />' in s, 'places grids 15 m ahead, 3 m up', re.findall('<Position[^>]*>', s))
    check('<Name>ModA</Name>' in c and '<Name>LT.123</Name>' in c, 'loads exactly the given mods')
    check('<SessionName>World</SessionName>' in c and '<EnableSpectator>true</EnableSpectator>' in c, 'sets existing settings')
    check('<TrashRemovalEnabled>false</TrashRemovalEnabled>' in c and '<AutoSaveInMinutes>0</AutoSaveInMinutes>' in c, 'adds missing settings')
    check((w / 'planet.vx2').is_file() and (w / 'Storage/x/cfg.json').is_file(), 'copies the planet and extra files')
    check((w / 'SANDBOX_0_0_0_.sbs').read_bytes() == (build('Again') / 'SANDBOX_0_0_0_.sbs').read_bytes(), 'the same world every build')


def test_lint(work):
    print('lint')
    m = work / 'broken'
    write_text(m / 'setk.ini', '[mod]\nname = Broken\nfolder = Broken\n')
    write_text(m / 'Data/Blocks.sbc', BLOCKS)
    write_text(m / 'Data/Unbound.sbc', '<Definitions><Bad xsi:type="X"></Bad></Definitions>')
    write_text(m / 'Models/box.mwm', 'mwm')
    write_text(m / 'Data/Scripts/Loose.cs', 'class Loose {}')
    write_text(m / 'Data/Stray.cs', 'class Stray {}')
    write_text(m / 'Data/Scripts/Broken/Comp.cs', COMPONENT)
    code, out = setk('lint', '--no-game', cwd=m)
    check(code == 1, 'fails the broken mod', out)
    for want in ('Unbound.sbc: not well-formed', 'Definition UpgradeModule/Box is also in', 'both have BlockPairName Crate',
                 'nothing_here.dds is not in', 'gone.mwm is not in', 'Data/Scripts/Loose.cs: directly in Data/Scripts',
                 'Data/Stray.cs: outside Data/Scripts', 'subtype "NoSuchBlock"', 'Guid 0f8a7c55-1111-2222-3333-444455556666', 'no metadata.mod'):
        check(want in out, 'finds: ' + want, out)
    check('subtype "Box"' not in out, 'a defined subtype is not reported')
    check('BOX.mwm' not in out, 'asset paths ignore case, as the game does')
    check(out.count('ERROR ') == 7 and out.count('WARN ') == 3, 'exactly the 7 errors and 3 warnings planted', out)


LOG = """2026-12-02 10:00:00.100 - Thread:   1 ->  Loading
2026-12-02 10:00:01.100 - Thread:   1 ->  Exception: System.NullReferenceException: Object reference 7
   at Sandbox.Game.World.MySession.Update()
   at MyMod.Core.Tick()
2026-12-02 10:00:02.100 - Thread:   1 ->  Exception: System.NullReferenceException: Object reference 8
   at Sandbox.Game.World.MySession.Update()
   at MyMod.Core.Tick()
2026-12-02 10:00:03.100 - Thread:   1 ->  a plain line
"""


def test_control(work):
    print('control')
    check(control.split('build a "B; C" ; expect a x=1;;') == ['build a "B; C"', 'expect a x=1'], 'commands split on ; outside quotes')
    verbs = {verb for verb, _, _ in control.commands()}
    check({'build', 'set', 'expect', 'until', 'reload'} <= verbs, "help finds the bridge's commands", sorted(v for v in verbs if v))
    results = [('pass', 1, ''), ('fail', 2, 'charge is 3'), ('say', 3, '42')]
    check(control.report(results, True) == ['FAIL line 2: charge is 3', '42', '1 passed, 1 failed'], 'prints answers and failures only',
          control.report(results, True))
    check(control.Control.patience(['until a working=true within=5', 'wait 10']) == 75, 'waits three times the game time asked for, and 30 s')

    found = faults.find(LOG)
    check(len(found) == 1 and found[0][1:3] == (['MyMod.Core.Tick'], 2), "faults: one per problem, with the mod's own method", found)
    check(faults.find(LOG[:60]) == [], 'faults: none in a clean log')

    for name in ('a/one.txt', 'a/two.txt', 'b/three.txt', 'out/report.txt'):
        write_text(work / 'scenarios' / name, 'expect player exists=true')
    live = SimpleNamespace(ctx=SimpleNamespace(path=lambda p: work / 'scenarios', cfg=lambda *a: '.', state=work / 'scenarios/out'))
    names = lambda *wanted: [f.stem for f in scenarios.find(live, wanted)]
    check(names() == ['one', 'two', 'three'], 'scenarios: all but its own report', names())
    check(names('a') == ['one', 'two'] and names('three') == ['three'], 'scenarios: by folder or by name')


def test_library():
    print('test library (dotnet)')
    code, out = heavy(['dotnet', 'test', str(KIT / 'testing/SETestKit.Testing.Tests'), '-m:1', '-nr:false', '--nologo', '-v', 'q'])
    check(code == 0 and 'Passed!' in out, 'the test library passes its own tests', out[-1500:])


def test_scaffold(work, live):
    print('scaffold (setk new); builds run at low priority')
    mod = work / 'SetkSelftest'
    code, out = setk('new', 'Setk Selftest', '--dir', work)
    check(code == 0, 'new', out)
    for command in ('test', 'lint', 'check'):
        code, out = setk(command, cwd=mod)
        check(code == 0, command, out)

    def keys():
        ini = read_ini(mod / 'setk.ini')
        return [ini.get(s, {}).get(k) for s, k in (('mod', 'project'), ('probe', 'dir'), ('probe', 'mode'), ('probe', 'tag'), ('tests', 'command'))]
    original, written = read_text(mod / 'setk.ini'), keys()
    code, out = setk('init', mod, '--force')
    check(code == 0 and keys() == written, 'init reads the scaffold back', '%s\n%s\n%s' % (out, written, keys()))
    write_text(mod / 'setk.ini', original)

    probe = mod / 'tests/live/probe/Data/Scripts/SetkSelftest/SetkSelftestProbe/Probe.cs'
    original = read_text(probe)
    write_text(probe, original.replace('Ready("rig");', 'Ready("rig"); System.IO.File.Exists("x");'))
    code, out = setk('check', cwd=mod)
    write_text(probe, original)
    check(code == 1 and 'MDK01' in out, 'check catches a whitelist violation in the probe', out)

    rules = mod / 'Source/Rules.cs'
    original = rules.read_bytes()
    code, out = setk('mutate', 'Source/Rules.cs', '"host"', '"hots"', cwd=mod)
    check(code == 0 and 'KILLED: the tests failed' in out, 'mutate: the tests kill a mutant', out)
    code, out = setk('mutate', 'Source/Rules.cs', 'Decisions', 'Choices', cwd=mod)
    check(code == 1 and 'SURVIVED' in out, 'mutate: a change to a comment survives', out)
    check(rules.read_bytes() == original, 'mutate puts the file back')

    if live:
        print('live (setk live e2e on the scaffold)')
        code, out = setk('live', 'e2e', cwd=mod)
        print('\n'.join('       ' + line for line in out.splitlines()))
        check(code == 0 and 'E2E PASSED' in out and 'PASS the session component loaded' in out, 'the probe ran inside the mod and passed')
        mods = Path(Context(mod).mods)
        check(not (mods / 'SetkSelftest/Data/Scripts/SetkSelftest/SETestKit').exists()
              and not (mods / 'SetkSelftest/Data/Scripts/SetkSelftest/SetkSelftestProbe').exists(), 'the probe is gone from the Mods folder')
        remove(mods / 'SetkSelftest')
        for left in (mods.parent / 'Saves').glob('*/SetkSelftestLive'):
            remove(left)


def main(argv):
    if set(argv) - {'--quick', '--live'}:
        print(__doc__)
        return 2
    work = KIT / 'out' / 'selftest'
    remove(work)
    work.mkdir(parents=True)
    test_basics(work)
    test_world(work)
    test_lint(work)
    test_control(work)
    if '--quick' not in argv:
        test_library()
        test_scaffold(work, '--live' in argv)
    print('\nselftest: %d passed, %d failed' % (passed, failed))
    return 1 if failed else 0
