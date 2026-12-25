"""setk selftest [--quick] [--live]: the kit's own tests.

  always   ini parsing; folder links; screenshots; world building from a synthetic save; lint finds each
           planted mistake in a broken mod and nothing else; setk do's script handling, log faults, scenario names;
           taking turns; nothing left in the Mods folder; every command, value and setting has a scenario or a text
           Workshop comments and discussions are tested offline.
  default  also: game code search; the test library's own tests; every scenario of tests/features in the engine, some on a game that changed; tests/plugins, and tests/torch when SIM_TORCH is set; setk new scaffolds a mod into
           out/selftest, whose tests, lint, check and scenario pass, and fail when it throws; init reads it back; check catches a
           whitelist violation; mutate kills a mutant
  --quick  skip those (no dotnet builds)
  --live   also: setk live test on the scaffold (boots the game; waits for the load gate), then removes
           the scaffold's Mods folder and test world
Exit 1 on any failure.
"""
import os
import re
import shutil
import struct
import subprocess
import sys
import time
import zlib
from pathlib import Path
from types import SimpleNamespace

from . import control, faults, how, lint, live as livegame, png, scenarios, screen, sim, update, version, world
from .common import KIT, WINDOWS, Context, Fail, alone, hidden_options, hidden_popen, hidden_run, is_link, is_relative_to, kit_out, link_folder, load_average, read_ini, read_text, remove, heavy, run_configured, steamapps_of, write_text
from .game import Game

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
  <Settings xsi:type="MyObjectBuilder_SessionSettings">
    <EnableSpectator>false</EnableSpectator>
  </Settings>
  <Mods />
</MyObjectBuilder_Checkpoint>
'''
BLOCKS = r'''<?xml version="1.0"?>
<Definitions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <CubeBlocks>
    <Definition xsi:type="MyObjectBuilder_UpgradeModuleDefinition">
      <Id><TypeId>UpgradeModule</TypeId><SubtypeId>Box</SubtypeId></Id>
      <CubeSize>Large</CubeSize><BlockPairName>Box</BlockPairName>
      <Model>Models\box.mwm</Model>
      <Components><Component Subtype="SteelPlate" Count="70000" /></Components>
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
      <FuelInfos><FuelInfo><FuelId /><Id><TypeId>Ingot</TypeId><SubtypeId>Fuel</SubtypeId></Id></FuelInfo>
        <FuelInfo><Id><TypeId>Ingot</TypeId><SubtypeId>Fuel</SubtypeId></Id></FuelInfo></FuelInfos>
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


def setk(*args, cwd=None, **more):
    """Runs setk as its own process, so each test sees what a person would."""
    env = dict({k: v for k, v in os.environ.items() if k != 'SETK_CONFIG'}, SETK_NO_NEWS='1', **more)
    p = hidden_run([sys.executable, str(KIT / 'setk')] + [str(a) for a in args], cwd=cwd and str(cwd), env=env,
                       stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    return p.returncode, p.stdout.decode('utf-8', 'replace').replace('\r\n', '\n')


def test_basics(work):
    print('basics')
    write_text(work / 't.ini', '; comment\n[mod]\nname = My Mod        ; trailing comment\nproject=mymod.csproj\n'
                               '[world]\nset = A=1, B = two\nname =   ; none\n')
    ini = read_ini(work / 't.ini')
    check(ini['mod']['name'] == 'My Mod' and ini['mod']['project'] == 'mymod.csproj', 'ini: trailing comments, spaces around =', ini)
    check(ini['world'] == {'set': 'A=1, B = two', 'name': ''}, 'ini: values containing =, empty values', ini)

    real = work / 'real folder'
    write_text(real / 'kept.txt', 'x')
    link_folder(work / 'link', real)
    check(is_link(work / 'link') and (work / 'link' / 'kept.txt').is_file() and not is_link(real), 'links: a folder link works')
    link_folder(work / 'link', real)
    remove(work / 'link')
    check(not (work / 'link').exists() and (real / 'kept.txt').is_file(), 'links: removing one keeps what it points to')

    ro = work / 'readonly' / 'file.txt'
    write_text(ro, 'locked')
    os.chmod(ro, 0o444)
    remove(ro.parent)
    check(not ro.parent.exists(), 'remove: deletes read-only files')

    dangling = work / 'dangling-target'
    dangling.mkdir()
    link_folder(work / 'dangling-link', dangling)
    dangling.rmdir()
    remove(work / 'dangling-link')
    check(not is_link(work / 'dangling-link'), 'links: removes a dangling folder link')

    check(is_relative_to(work / 'a' / 'b', work) and not is_relative_to(work.parent, work), 'paths: is_relative_to works on Python 3.8+')
    check(steamapps_of(Path('/se/Bin64')).name in ('se', ''), 'paths: shallow Bin64 does not crash')
    ctx_dir = work / 'path_mod'
    ctx_dir.mkdir(exist_ok=True)
    ctx = Context(ctx_dir, detect_output=False)
    ctx.mods = str(work / 'GameMods')
    check(ctx.path('mods:Deployed') == Path(os.path.normpath(work / 'GameMods' / 'Deployed')), 'paths: mods:<Name> resolves into the Mods folder')
    check(ctx.path('mods:/Deployed/Data') == Path(os.path.normpath(work / 'GameMods' / 'Deployed' / 'Data')), 'paths: mods: strips leading slashes')
    check(ctx.path('~/sub') == Path(os.path.normpath(Path.home() / 'sub')), 'paths: ~ expands to the home folder')
    saved_env = os.environ.get('SETK_TEST_ENV_DIR')
    os.environ['SETK_TEST_ENV_DIR'] = str(work / 'env_target')
    try:
        check(ctx.path('$SETK_TEST_ENV_DIR/Mod') == Path(os.path.normpath(work / 'env_target' / 'Mod')), 'paths: environment variables expand')
        check(ctx.path('$SETK_NO_SUCH_VAR_XYZ/Mod') == Path(os.path.normpath(ctx_dir / '$SETK_NO_SUCH_VAR_XYZ' / 'Mod')), 'paths: unset variables stay literal')
    finally:
        if saved_env is None:
            os.environ.pop('SETK_TEST_ENV_DIR', None)
        else:
            os.environ['SETK_TEST_ENV_DIR'] = saved_env
    ctx.mods = ''
    try:
        ctx.path('mods:Deployed')
        no_mods_err = ''
    except Fail as e:
        no_mods_err = str(e)
    check('Mods folder' in no_mods_err, 'paths: mods: fails clearly when Mods is not configured', no_mods_err)

    code, out = run_configured('python -c "print(6*7)"', work)
    check(code == 0 and out.strip() == '42', 'commands: python in setk.ini is this Python', out)
    code, out = run_configured('python -c "print(\'naïve (ok)\')"', work)
    check(code == 0 and out.strip() == 'naïve (ok)', 'commands: quotes, parens and non-ASCII survive', out)
    loaded = hidden_run([sys.executable, '-c', 'import runpy, sys; runpy.run_path(sys.argv[1], run_name="__mp_main__")', str(KIT / 'setk')], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    check(loaded.returncode == 0 and not loaded.stdout, 'commands: a helper process that loads setk does not run it again', loaded.stdout.decode('utf-8', 'replace'))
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

    def build(name, ids=True):
        world.build(src, work / 'save' / name, ['ModA', 'LT.123'], ['TrashRemovalEnabled=false', 'EnableSpectator=true'], ['Storage/x/cfg.json=%s' % (work / 'cfg.json')], ids)
        return work / 'save' / name
    w = build('World')
    s, c = read_text(w / 'SANDBOX_0_0_0_.sbs'), read_text(w / 'Sandbox.sbc')
    check('PlayerShip' not in s, "drops the save's grids")
    check('<Name>ModA</Name>' in c and '<Name>LT.123</Name>' in c, 'loads exactly the given mods')
    no_ids = read_text(build('NoIds', ids=False) / 'Sandbox.sbc')
    check(c.count('<PublishedFileId>123</PublishedFileId>') == 1 and c.count('<IsDependency>true</IsDependency>') == 1 and '<PublishedFileId>' not in no_ids and '<IsDependency>' not in no_ids,
          "names a dependency's Workshop item with IsDependency=true in live and sim")
    check(livegame.Live.workshop_ids is True, 'Live writes Workshop PublishedFileId by default')
    check('<SessionName>World</SessionName>' in c and '<EnableSpectator>true</EnableSpectator>' in c, 'sets existing settings')
    check('<TrashRemovalEnabled>false</TrashRemovalEnabled>' in c and '<AutoSaveInMinutes>0</AutoSaveInMinutes>' in c, 'adds missing settings')
    check((w / 'planet.vx2').is_file() and (w / 'Storage/x/cfg.json').is_file(), 'copies the planet and extra files')


def model(lods=(), textures=(), dummies=(), sections=()):
    """A model file with nothing to see in it, as the game's importer reads one."""
    def text(t): return bytes([len(t)]) + t.encode()
    def num(n): return struct.pack('<i', n)
    def pairs(d): return num(len(d)) + b''.join(text(k) + text(v) for k, v in d.items())
    tags = {'LODs': num(len(lods)) + b''.join(num(0) + text(l) + text('') for l in lods),
            'MeshParts': num(len(textures)) + b''.join(num(0) + num(1) + num(0) + b'\1' + text('m') + pairs({'ColorMetalTexture': t}) + pairs({}) + text('MESH') for t in textures),
            'Dummies': num(len(dummies)) + b''.join(text(n) + bytes(64) + pairs(d) for n, d in dummies),
            'Sections': num(len(sections)) + b''.join(text(n) + num(1) + text('m') + num(0) + num(0) for n in sections)}
    head = text('Debug') + num(1) + text('Version:01157002')
    at = len(head) + 4 + sum(len(text(n)) + 4 for n in tags)
    index, body = num(len(tags)), b''
    for name, data in tags.items():
        index += text(name) + num(at + len(body))
        body += text(name) + data
    return head + index + body


def test_models(work):
    print('lint: models')
    mod, game = work / 'models', work / 'content'
    for path, data in {
            'Models/ok.mwm': model(['Models\\OK_LOD1', 'Models\\vanilla.mwm'], ['Textures\\a.dds', 'Textures\\game.dds'],
                                   [('subpart_door', {'file': 'Door'}), ('detector_x', {'highlight': 'x_section;subpart_door'})], ['x_section']),
            'Models/ok_LOD1.mwm': model(dummies=[('detector_x', {'highlight': 'x_section'}), ('subpart_door', {'file': 'Gone'})]),
            'Models/Door.mwm': model(),
            'Models/bad.mwm': model(['Models\\far.mwm'], ['Textures\\none.dds'], [('subpart_lid', {'file': 'lid'}), ('detector_y', {'highlight': 'y_section'})], ['x_section']),
            'Models/cut.mwm': model(['Models\\far.mwm'])[:60]}.items():
        (mod / path).parent.mkdir(parents=True, exist_ok=True)
        (mod / path).write_bytes(data)
    write_text(mod / 'Textures/A.dds', '')
    write_text(game / 'Textures/game.dds', '')
    write_text(game / 'Models/vanilla.mwm', '')
    del lint.errors[:], lint.warnings[:]
    lint.lint_models(str(mod), str(game), lint.CaseInsensitiveFs())
    said = '\n'.join(lint.errors + lint.warnings)
    for want in ('bad.mwm: its LOD far.mwm', 'bad.mwm: subpart subpart_lid', 'bad.mwm: texture Textures\\none.dds', 'bad.mwm: highlight of detector_y', 'cut.mwm: the game cannot read'):
        check(want in said, 'finds: ' + want, said)
    check(len(lint.errors) == 3 and len(lint.warnings) == 2, 'and nothing else: files of the game, another case, and the dummies of LODs are fine', said)


def test_lint(work):
    print('lint')
    m = work / 'broken'
    write_text(m / 'setk.ini', '[mod]\nname = Broken\nfolder = Broken\n')
    write_text(m / 'Data/Blocks.sbc', BLOCKS)
    write_text(m / 'Data/Unbound.sbc', '<Definitions><Bad xsi:type="X"></Bad></Definitions>')
    (m / 'Models').mkdir()
    (m / 'Models/box.mwm').write_bytes(model())
    write_text(m / 'Data/Scripts/Second/Late.cs', '[MySessionComponentDescriptor(MyUpdateOrder.NoUpdate)] class Late : MySessionComponentBase {}')
    write_text(m / 'Data/Stray.cs', 'class Stray {}')
    write_text(m / 'Data/Scripts/Broken/Comp.cs', COMPONENT)
    code, out = setk('lint', '--no-game', cwd=m)
    check(code == 1, 'fails the broken mod', out)
    for want in ('Unbound.sbc: not well-formed', 'Definition UpgradeModule/Box is also in', 'both have BlockPairName Crate',
                 'nothing_here.dds is not in', 'gone.mwm is not in', 'Data/Scripts/Second/Late.cs: its session component never starts',
                 'Data/Stray.cs: outside Data/Scripts', 'Count="70000" is not', 'subtype "NoSuchBlock"', 'Guid 0f8a7c55-1111-2222-3333-444455556666', 'no metadata.mod'):
        check(want in out, 'finds: ' + want, out)
    check('subtype "Box"' not in out, 'a defined subtype is not reported')
    check('Ingot/Fuel' not in out, 'an id that only refers to a definition is not one')
    check('BOX.mwm' not in out, 'asset paths ignore case, as the game does')
    check(out.count('ERROR ') == 8 and out.count('WARN ') == 3, 'exactly the 8 errors and 3 warnings planted', out)


def test_lint_refs(work):
    print('lint: definition references')
    game = work / 'fake_game'
    (game / 'Bin64').mkdir(parents=True)
    gdata = game / 'Content' / 'Data'
    write_text(gdata / 'Components.sbc', '''<Definitions><Components>
      <Component><Id><TypeId>Component</TypeId><SubtypeId>SteelPlate</SubtypeId></Id></Component>
      <Component><Id><TypeId>Component</TypeId><SubtypeId>Construction</SubtypeId></Id></Component>
      <Component><Id><TypeId>Component</TypeId><SubtypeId>Superconductor</SubtypeId></Id></Component>
    </Components></Definitions>''')
    write_text(gdata / 'Ammos.sbc', '''<Definitions><Ammos>
      <Ammo><Id><TypeId>AmmoDefinition</TypeId><SubtypeId>LargeCaliber</SubtypeId></Id></Ammo>
    </Ammos></Definitions>''')
    write_text(gdata / 'AmmoMagazines.sbc', '''<Definitions><AmmoMagazines>
      <AmmoMagazine><Id><TypeId>AmmoMagazine</TypeId><SubtypeId>NATO_25x184mm</SubtypeId></Id><AmmoDefinitionId Subtype="LargeCaliber" /></AmmoMagazine>
    </AmmoMagazines></Definitions>''')
    write_text(gdata / 'Weapons.sbc', '''<Definitions><Weapons>
      <Weapon><Id><TypeId>WeaponDefinition</TypeId><SubtypeId>GatlingGun</SubtypeId></Id><AmmoMagazines><AmmoMagazine Subtype="NATO_25x184mm" /></AmmoMagazines></Weapon>
      <Weapon><Id><TypeId>WeaponDefinition</TypeId><SubtypeId>SmallMissileLauncher</SubtypeId></Id></Weapon>
    </Weapons></Definitions>''')
    write_text(gdata / 'PhysicalItems.sbc', '''<Definitions><PhysicalItems>
      <PhysicalItem><Id><TypeId>Ingot</TypeId><SubtypeId>Iron</SubtypeId></Id></PhysicalItem>
      <PhysicalItem><Id><TypeId>Ore</TypeId><SubtypeId>Scrap</SubtypeId></Id></PhysicalItem>
      <PhysicalItem><Id><TypeId>OxygenContainerObject</TypeId><SubtypeId>OxygenBottle</SubtypeId></Id></PhysicalItem>
      <PhysicalItem><Id><TypeId>GasContainerObject</TypeId><SubtypeId>HydrogenBottle</SubtypeId></Id></PhysicalItem>
    </PhysicalItems></Definitions>''')
    write_text(gdata / 'GasProperties.sbc', '''<Definitions><GasProperties>
      <Gas><Id><TypeId>GasProperties</TypeId><SubtypeId>Hydrogen</SubtypeId></Id></Gas>
      <Gas><Id><TypeId>GasProperties</TypeId><SubtypeId>Oxygen</SubtypeId></Id></Gas>
    </GasProperties></Definitions>''')

    dep = work / 'dep_mod'
    write_text(dep / 'Data/Components.sbc', '''<Definitions><Components>
      <Component><Id><TypeId>Component</TypeId><SubtypeId>DepPlate</SubtypeId></Id></Component>
    </Components></Definitions>''')

    m = work / 'refs_mod'
    write_text(m / 'setk.ini', '[mod]\nname = Refs\nfolder = Refs\n[mods]\nextra = DepMod=../dep_mod\n')
    write_text(m / 'metadata.mod', '<ModMetadata />')
    write_text(m / 'Data/Refs.sbc', '''<?xml version="1.0"?>
<Definitions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <Components>
    <Component><Id><TypeId>Component</TypeId><SubtypeId>ModPlate</SubtypeId></Id></Component>
  </Components>
  <Ammos>
    <Ammo><Id><TypeId>AmmoDefinition</TypeId><SubtypeId>ModAmmo</SubtypeId></Id></Ammo>
  </Ammos>
  <AmmoMagazines>
    <AmmoMagazine><Id><TypeId>AmmoMagazine</TypeId><SubtypeId>ModMag</SubtypeId></Id><AmmoDefinitionId Subtype="ModAmmo" /></AmmoMagazine>
    <AmmoMagazine><Id><TypeId>AmmoMagazine</TypeId><SubtypeId>BadMag</SubtypeId></Id><AmmoDefinitionId Subtype="LargeCalibre" /></AmmoMagazine>
  </AmmoMagazines>
  <Weapons>
    <Weapon><Id><TypeId>WeaponDefinition</TypeId><SubtypeId>ModWeapon</SubtypeId></Id><AmmoMagazines><AmmoMagazine Subtype="ModMag" /><AmmoMagazine Subtype="NATO_25x184mm" /></AmmoMagazines></Weapon>
    <Weapon><Id><TypeId>WeaponDefinition</TypeId><SubtypeId>BadWeapon</SubtypeId></Id><AmmoMagazines><AmmoMagazine Subtype="NATO_25x184" /></AmmoMagazines></Weapon>
  </Weapons>
  <CubeBlocks>
    <Definition>
      <Id><TypeId>CubeBlock</TypeId><SubtypeId>GoodBlock</SubtypeId></Id>
      <Components>
        <Component Subtype="SteelPlate" Count="1"><DeconstructId><TypeId>Ore</TypeId><SubtypeId>Scrap</SubtypeId></DeconstructId></Component>
        <Component Subtype="DepPlate" Count="1" />
        <Component Subtype="ModPlate" Count="1" />
      </Components>
      <CriticalComponent Subtype="Construction" Index="0" />
      <WeaponDefinitionId Subtype="ModWeapon" />
      <StoredGasId><TypeId>GasProperties</TypeId><SubtypeId>Hydrogen</SubtypeId></StoredGasId>
      <FuelInfos><FuelInfo><Id><TypeId>Ingot</TypeId><SubtypeId>Iron</SubtypeId></Id></FuelInfo></FuelInfos>
    </Definition>
    <Definition>
      <Id><TypeId>CubeBlock</TypeId><SubtypeId>BadBlock</SubtypeId></Id>
      <Components><Component Subtype="SteelPlat" Count="1" /></Components>
      <CriticalComponent Subtype="Constructon" Index="0" />
      <WeaponDefinitionId Subtype="SmallMissileLauncherReload" />
      <StoredGasId><TypeId>GasProperties</TypeId><SubtypeId>Hydrogn</SubtypeId></StoredGasId>
    </Definition>
    <Definition Enabled="false">
      <Id><TypeId>CubeBlock</TypeId><SubtypeId>DisabledBlock</SubtypeId></Id>
      <Components><Component Subtype="NoSuchDisabledComp" Count="1" /></Components>
    </Definition>
  </CubeBlocks>
  <Blueprints>
    <Blueprint>
      <Id><TypeId>BlueprintDefinition</TypeId><SubtypeId>GoodBP</SubtypeId></Id>
      <Prerequisites><Item Amount="1" TypeId="Ingot" SubtypeId="Iron" /><Item Amount="1" TypeId="MyObjectBuilder_Component" SubtypeId="SteelPlate" /></Prerequisites>
      <Result Amount="1" TypeId="Component" SubtypeId="ModPlate" />
    </Blueprint>
    <Blueprint>
      <Id><TypeId>BlueprintDefinition</TypeId><SubtypeId>BadBP</SubtypeId></Id>
      <Prerequisites><Item Amount="1" TypeId="Component" SubtypeId="Superconducter" /></Prerequisites>
      <Result Amount="1" TypeId="GasContainerObject" SubtypeId="OxygenBottle" />
    </Blueprint>
    <Blueprint Enabled="false">
      <Id><TypeId>BlueprintDefinition</TypeId><SubtypeId>DisabledBP</SubtypeId></Id>
      <Result Amount="1" TypeId="GasContainerObject" SubtypeId="OxygenBottle" />
    </Blueprint>
  </Blueprints>
</Definitions>''')
    code, out = setk('lint', cwd=m, SETK_BIN64=str(game / 'Bin64'))
    check(code == 1, 'fails the mod with unknown definition references', out)
    for want in ("BadBlock: unknown Component 'SteelPlat' (not in the mod, its dependencies or the game); close to it: SteelPlate",
                 "BadBlock: unknown Component 'Constructon' (not in the mod, its dependencies or the game); close to it: Construction",
                 "BadBlock: unknown WeaponDefinition 'SmallMissileLauncherReload' (not in the mod, its dependencies or the game); close to it: SmallMissileLauncher",
                 "BadBlock: unknown GasProperties 'Hydrogn' (not in the mod, its dependencies or the game); close to it: Hydrogen",
                 "BadWeapon: unknown AmmoMagazine 'NATO_25x184' (not in the mod, its dependencies or the game); close to it: NATO_25x184mm",
                 "BadMag: unknown AmmoDefinition 'LargeCalibre' (not in the mod, its dependencies or the game); close to it: LargeCaliber",
                 "BadBP: unknown Component 'Superconducter' (not in the mod, its dependencies or the game); close to it: Superconductor",
                 "BadBP: unknown GasContainerObject 'OxygenBottle' (not in the mod, its dependencies or the game); close to it: OxygenContainerObject/OxygenBottle"):
        check(want in out, 'finds: ' + want.split(' (')[0], out)
    for ok_name in ('GoodBlock', 'GoodBP', 'DepPlate', 'ModPlate', 'DisabledBlock', 'DisabledBP'):
        check(ok_name not in out, 'does not flag: ' + ok_name, out)
    check(out.count('ERROR ') == 8 and out.count('WARN ') == 0, 'exactly the 8 unknown references planted', out)
    code_ng, out_ng = setk('lint', '--no-game', cwd=m, SETK_BIN64=str(game / 'Bin64'))
    check(code_ng == 0, '--no-game skips definition reference checks', out_ng)


def _dds_bytes(w, h, mips, dxgi=99):
    hdr = bytearray(148)
    hdr[0:4] = b'DDS '
    struct.pack_into('<I', hdr, 4, 124)
    struct.pack_into('<II', hdr, 12, h, w)
    struct.pack_into('<I', hdr, 28, mips)
    hdr[84:88] = b'DX10'
    struct.pack_into('<I', hdr, 128, dxgi)
    return bytes(hdr)


def test_lint_particles(work):
    print('lint: particle effects')
    game = work / 'fake_particle_game'
    (game / 'Bin64').mkdir(parents=True)
    gcontent = game / 'Content'
    (gcontent / 'Textures/Particles').mkdir(parents=True)
    (gcontent / 'Textures/Particles/Atlas_D_01_ca.dds').write_bytes(_dds_bytes(8192, 8192, 14, 99))
    write_text(gcontent / 'Data/TransparentMaterials.sbc', '''<Definitions><TransparentMaterials>
      <TransparentMaterial><Id><TypeId>TransparentMaterialDefinition</TypeId><SubtypeId>Atlas_D_01</SubtypeId></Id>
        <Texture>Textures\\Particles\\Atlas_D_01_ca.dds</Texture></TransparentMaterial>
    </TransparentMaterials></Definitions>''')

    m = work / 'particle_mod'
    write_text(m / 'setk.ini', '[mod]\nname = Particles\nfolder = Particles\n')
    write_text(m / 'metadata.mod', '<ModMetadata />')
    (m / 'Textures/Particles').mkdir(parents=True)
    (m / 'Textures/Particles/GoodAtlas.dds').write_bytes(_dds_bytes(8192, 8192, 14, 98))  # BC7_UNORM: loads as BC7_UNORM_SRGB
    (m / 'Textures/Particles/SmallIcon.dds').write_bytes(_dds_bytes(256, 256, 9, 99))
    write_text(m / 'Data/Materials.sbc', '''<Definitions><TransparentMaterials>
      <TransparentMaterial><Id><TypeId>TransparentMaterialDefinition</TypeId><SubtypeId>GoodAtlas</SubtypeId></Id>
        <Texture>Textures\\Particles\\GoodAtlas.dds</Texture></TransparentMaterial>
      <TransparentMaterial><Id><TypeId>TransparentMaterialDefinition</TypeId><SubtypeId>BadAtlas</SubtypeId></Id>
        <Texture>Textures\\Particles\\SmallIcon.dds</Texture></TransparentMaterial>
    </TransparentMaterials></Definitions>''')
    # MaterialProperties uses <ParticleEffect> as a reference tag, not a definition: must not be flagged
    write_text(m / 'Data/MaterialProperties.sbc', '''<Definitions><MaterialProperties>
      <MaterialProperty><Id><TypeId>MaterialProperties</TypeId><SubtypeId>MatA</SubtypeId></Id>
        <ParticleEffect>Collision_Sparks</ParticleEffect></MaterialProperty>
    </MaterialProperties></Definitions>''')
    write_text(m / 'Data/Particles.sbc', '''<?xml version="1.0"?>
<Definitions xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <ParticleEffects>
    <ParticleEffect>
      <Id Type="MyObjectBuilder_ParticleEffect" Subtype="GoodEffect" />
      <DistanceMax>500</DistanceMax>
      <ParticleGenerations>
        <ParticleGeneration Name="Sparks">
          <GenerationType>GPU</GenerationType>
          <Properties>
            <Property Name="Material" Type="MyTransparentMaterial" AnimationType="Const"><ValueString>GoodAtlas</ValueString></Property>
            <Property Name="Rotation reference" Type="Enum" AnimationType="Const"><ValueInt>0</ValueInt></Property>
            <Property Name="Direction" Type="Vector3" AnimationType="Const"><ValueVector3><X>1</X><Y>0</Y><Z>-1</Z></ValueVector3></Property>
            <Property Name="Direction cone" Type="Float" AnimationType="Animated"><Keys><Key><Time>0</Time><ValueFloat>360</ValueFloat></Key></Keys></Property>
            <Property Name="Radius" Type="Float" AnimationType="Animated2D"><Keys><Key><Time>0</Time><Value2D><Keys>
              <Key><Time>0</Time><ValueFloat>0.1</ValueFloat></Key>
              <Key><Time>0.3</Time><ValueFloat>0.2</ValueFloat></Key>
              <Key><Time>0.7</Time><ValueFloat>0.2</ValueFloat></Key>
              <Key><Time>1</Time><ValueFloat>0</ValueFloat></Key>
            </Keys></Value2D></Key></Keys></Property>
          </Properties>
        </ParticleGeneration>
      </ParticleGenerations>
      <ParticleLights>
        <ParticleLight Name="Glow"><Properties>
          <Property Name="Intensity" Type="Float" AnimationType="Animated"><Keys><Key><Time>0</Time><ValueFloat>5</ValueFloat></Key></Keys></Property>
        </Properties></ParticleLight>
      </ParticleLights>
    </ParticleEffect>
    <ParticleEffect>
      <Id Type="MyObjectBuilder_ParticleEffect" Subtype="TrapsA" />
      <ParticleGenerations>
        <ParticleGeneration Name="LowerGpu"><GenerationType>gpu</GenerationType></ParticleGeneration>
        <ParticleGeneration Name="Main">
          <GenerationType>GPU</GenerationType>
          <Properties>
            <Property Name="Velocitty" Type="Float" AnimationType="Animated"><Keys><Key><Time>0</Time><ValueFloat>5</ValueFloat></Key></Keys></Property>
            <Property Name="Velocity" Type="Float" AnimationType="Const"><ValueFloat>8</ValueFloat></Property>
            <Property Name="Radius" Type="Float" AnimationType="Const"><ValueFloat>0.8</ValueFloat></Property>
            <Property Name="Color intensity" Type="Float" AnimationType="Animated2D"><Keys><Key><Time>0</Time><ValueFloat>2</ValueFloat></Key></Keys></Property>
            <Property Name="Life" Type="Int" AnimationType="Const"><ValueInt>2</ValueInt></Property>
            <Property Name="Acceleration" Type="Vector3" AnimationType="Const"><Keys><Key><Time>0</Time><ValueVector3><X>0</X><Y>1</Y><Z>0</Z></ValueVector3></Key></Keys></Property>
            <Property Name="Material" Type="MyTransparentMaterial" AnimationType="Const"><ValueString>BadAtlas</ValueString></Property>
            <Property Name="Direction" Type="Vector3" AnimationType="Const"><ValueVector3><X>1</X><Y>0</Y><Z>-1</Z></ValueVector3></Property>
            <Property Name="Radius var" Type="Float" AnimationType="Const"><ValueFloat>2.0</ValueFloat></Property>
            <Property Name="Color" Type="Vector4" AnimationType="Animated2D"><Keys><Key><Time>0</Time><Value2D><Keys>
              <Key><Time>0</Time><ValueVector4><X>0.2</X><Y>0.9</Y><Z>1</Z><W>1</W></ValueVector4></Key>
              <Key><Time>0.3</Time><ValueVector4><X>0.2</X><Y>0.9</Y><Z>1</Z><W>1</W></ValueVector4></Key>
              <Key><Time>0.7</Time><ValueVector4><X>0.2</X><Y>0.9</Y><Z>1</Z><W>0.5</W></ValueVector4></Key>
              <Key><Time>1</Time><ValueVector4><X>0.2</X><Y>0.9</Y><Z>1</Z><W>0</W></ValueVector4></Key>
            </Keys></Value2D></Key></Keys></Property>
            <Property Name="Streaks" Type="Bool" AnimationType="Const"><ValueBool>true</ValueBool></Property>
            <Property Name="Rotation reference" Type="Int" AnimationType="Const"><ValueInt>1</ValueInt></Property>
            <Property Name="Particles per second" Type="Float" AnimationType="Animated"><Keys><Key><Time>0</Time><ValueFloat>0</ValueFloat></Key></Keys></Property>
          </Properties>
        </ParticleGeneration>
      </ParticleGenerations>
      <ParticleLights>
        <ParticleLight Name="BadLight"><Properties>
          <Property Name="Intensitty" Type="Float" AnimationType="Animated"><Keys><Key><Time>0</Time><ValueFloat>1</ValueFloat></Key></Keys></Property>
        </Properties></ParticleLight>
      </ParticleLights>
    </ParticleEffect>
    <ParticleEffect>
      <Id Type="MyObjectBuilder_ParticleEffect" Subtype="TrapsB" />
      <DistanceMax>0</DistanceMax>
      <ParticleGenerations>
        <ParticleGeneration Name="Curves">
          <GenerationType>GPU</GenerationType>
          <Properties>
            <Property Name="Material" Type="MyTransparentMaterial" AnimationType="Const"><ValueString>NoSuchMat</ValueString></Property>
            <Property Name="Direction" Type="Vector3" AnimationType="Const"><ValueVector3><X>0</X><Y>0</Y><Z>0</Z></ValueVector3></Property>
            <Property Name="Array size" Type="Vector3" AnimationType="Const"><ValueVector3><X>64</X><Y>16</Y><Z>0</Z></ValueVector3></Property>
            <Property Name="Array modulo" Type="Int" AnimationType="Const"><ValueInt>4</ValueInt></Property>
            <Property Name="Animation frame time" Type="Float" AnimationType="Const"><ValueFloat>0</ValueFloat></Property>
            <Property Name="Life" Type="Float" AnimationType="Const"><ValueFloat>0</ValueFloat></Property>
            <Property Name="Radius" Type="Float" AnimationType="Animated2D"><Keys><Key><Time>0</Time><Value2D><Keys>
              <Key><Time>0</Time><ValueFloat>0.2</ValueFloat></Key>
              <Key><Time>1</Time><ValueFloat>0.2</ValueFloat></Key>
            </Keys></Value2D></Key></Keys></Property>
            <Property Name="Thickness" Type="Float" AnimationType="Animated2D"><Keys><Key><Time>0</Time><Value2D><Keys>
              <Key><Time>0</Time><ValueFloat>1</ValueFloat></Key>
              <Key><Time>0.5</Time><ValueFloat>1</ValueFloat></Key>
              <Key><Time>1</Time><ValueFloat>1</ValueFloat></Key>
            </Keys></Value2D></Key></Keys></Property>
            <Property Name="Emissivity" Type="Float" AnimationType="Animated2D"><Keys><Key><Time>0</Time><Value2D><Keys>
              <Key><Time>0</Time><ValueFloat>0</ValueFloat></Key>
              <Key><Time>0.4</Time><ValueFloat>1</ValueFloat></Key>
              <Key><Time>0.2</Time><ValueFloat>1</ValueFloat></Key>
              <Key><Time>0.8</Time><ValueFloat>1</ValueFloat></Key>
              <Key><Time>1</Time><ValueFloat>0</ValueFloat></Key>
            </Keys></Value2D></Key></Keys></Property>
          </Properties>
        </ParticleGeneration>
      </ParticleGenerations>
    </ParticleEffect>
  </ParticleEffects>
</Definitions>''')
    code, out = setk('lint', cwd=m, SETK_BIN64=str(game / 'Bin64'))
    check(code == 1, 'fails the mod with particle traps', out)
    for want in (
            'TrapsA: missing <DistanceMax>',
            "TrapsA/LowerGpu: GenerationType 'gpu' is skipped",
            "TrapsA/Main: unknown property 'Velocitty'", "write 'Velocity'",
            'TrapsA/Main/Velocity: written without <Keys>',
            'TrapsA/Main/Radius: written without <Keys>',
            'TrapsA/Main/Color intensity: <Key> is missing <Value2D>',
            "TrapsA/Main/Life: Type='Int' (expected \"Float\")",
            'TrapsA/Main/Acceleration: Const property has <Keys>',
            "TrapsA/Main/Material: 'BadAtlas' texture Textures\\Particles\\SmallIcon.dds is 256x256",
            'TrapsA/Main/Direction: diagonal (1,0,-1) flips Z',
            'TrapsA/Main/Radius var: 2 is not random variation',
            'TrapsA/Main/Color: key has alpha 0 with non-zero RGB',
            'TrapsA/Main/Streaks: ignored when Rotation reference is 1',
            'TrapsA/Main: emits 0 particles',
            "TrapsA/BadLight: unknown property 'Intensitty'",
            'TrapsB: DistanceMax is 0',
            "TrapsB/Curves/Material: unknown TransparentMaterial 'NoSuchMat'",
            'TrapsB/Curves/Direction: (0,0,0) normalizes to NaN',
            'TrapsB/Curves/Array size: (64,16) is out of 1..63',
            'TrapsB/Curves/Animation frame time: 0 divides by zero',
            'TrapsB/Curves/Life: 0 kills particles on birth',
            'TrapsB/Curves/Radius: curve has 2 inner keys',
            'TrapsB/Curves/Thickness: curve has 3 inner keys',
            'TrapsB/Curves/Emissivity: curve has 5 inner keys',
            'TrapsB/Curves/Emissivity: inner curve keys are not in time order'):
        check(want in out, 'finds: ' + want, out)
    check('GoodEffect' not in out and 'MaterialProperties' not in out, 'does not flag valid effect or MaterialProperties', out)
    check(out.count('ERROR ') == 17 and out.count('WARN ') == 8, 'exactly the 17 errors and 8 warnings planted', out)


LOG = """2026-12-02 10:00:00.100 - Thread:   1 ->  Loading
2026-12-02 10:00:01.100 - Thread:   1 ->  Exception: System.NullReferenceException: Object reference 7
   at Sandbox.Game.World.MySession.Update()
   at MyMod.Core.Tick()
2026-12-02 10:00:02.100 - Thread:   1 ->  Exception: System.NullReferenceException: Object reference 8
   at Sandbox.Game.World.MySession.Update()
   at MyMod.Core.Tick()
2026-12-02 10:00:03.100 - Thread:   1 ->  a plain line
"""
BROKEN = """2026-12-02 10:00:04.100 - Thread:   1 ->     MOD_CRITICAL_ERROR: My Mod
2026-12-02 10:00:04.100 - Thread:   1 ->       in file: C:\\Mods\\MyMod\\Data\\Blocks.sbc
2026-12-02 10:00:04.100 - Thread:   1 ->       MOD SKIPPED, Following Error occured:
There is an error in XML document (3, 4).
   at System.Xml.Read()
2026-12-02 10:00:05.100 - Thread:   1 ->     mod_warning: My Mod
"""
UNCOMPILED = """2026-12-02 10:00:06.100 - Thread:   1 ->  MOD_ERROR: MyMod
2026-12-02 10:00:06.100 - Thread:   1 ->    in file: Unknown
2026-12-02 10:00:06.100 - Thread:   1 ->    Compilation of C:\\Space Engineers\\Mods\\MyMod_MyMod failed:
2026-12-02 10:00:06.100 - Thread:   1 ->     MOD_ERROR: MyMod
2026-12-02 10:00:06.100 - Thread:   1 ->       in file: Unknown
2026-12-02 10:00:06.100 - Thread:   1 ->       C:\\Space Engineers\\Mods\\MyMod\\Data\\Scripts\\MyMod\\Core.cs(12): Invalid expression term ';'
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
    check(len(found) == 1 and found[0][1:3] == (['MyMod.Core.Tick'], 2) and faults.from_mod(found), "faults: one per problem, with the mod's own method", found)
    found = faults.find(LOG + BROKEN)
    check(len(found) == 2 and found[1][0] == 'MOD_ERROR: Blocks.sbc of My Mod: MOD SKIPPED, Following Error occured: There is an error in XML document (3, 4).',
          'faults: a definition file the game rejected, by name', found)
    found = [f[0] for f in faults.find(UNCOMPILED)]
    check(found == ["MOD_ERROR: MyMod: Core.cs(12): Invalid expression term ';'"], 'faults: a compile error, in one line', found)
    check(faults.find(LOG[:60]) == [], 'faults: none in a clean log')

    for name in ('a/one.txt', 'a/two.txt', 'b/three.txt', 'out/report.txt'):
        write_text(work / 'scenarios' / name, 'expect player exists=true')
    live = SimpleNamespace(ctx=SimpleNamespace(path=lambda p: work / 'scenarios', cfg=lambda *a: '.', state=work / 'scenarios/out'))
    names = lambda *wanted: [f.stem for f in scenarios.find(live, wanted)]
    check(names() == ['one', 'two', 'three'], 'scenarios: all but its own report', names())
    check(names('a') == ['one', 'two'] and names('three') == ['three'], 'scenarios: by folder or by name')


def test_no_console_window():
    print('no console window')
    if not WINDOWS:
        check(hidden_options({'cwd': '.'}) == {'cwd': '.'}, 'other systems start programs as before')
        return
    code = 'from setkit.common import hidden_options as h; print(h({}), h({"creationflags": 0x4000}), h({"creationflags": 0x208}))'

    def seen(flags):
        return subprocess.run([sys.executable, '-c', code], cwd=str(KIT), creationflags=flags, stdout=subprocess.PIPE, stdin=subprocess.DEVNULL).stdout.decode().strip()

    found = seen(subprocess.CREATE_NO_WINDOW)
    check(found == "{} {'creationflags': 16384} {'creationflags': 520}", 'a setk with a console but no window is left as it was', found)
    found = seen(subprocess.DETACHED_PROCESS)
    check(found == "{'creationflags': 134217728} {'creationflags': %d} {'creationflags': 520}" % (0x4000 | subprocess.CREATE_NO_WINDOW),
          'a setk with no console hides its programs, keeping their flags, and leaves a detached one alone', found)


def test_mods_folder(work):
    print('the Mods folder')
    mods, kept = work / 'Mods', work / 'source'
    run = object.__new__(livegame.Live)
    run.mods, run.added = mods, work / 'added'
    for name in ('Mod/Data/Scripts/Mod/Core.cs', 'Other/mine.txt'):
        write_text(mods / name, 'the player\'s')
    for name in ('Test.cs', 'Edited.cs'):
        write_text(kept / name, 'test code')
        run.put(kept / name, mods / 'Mod/Data/Scripts/Mod/Tests' / name)
    write_text(kept / 'Test.cs', 'changed since the game started')
    write_text(mods / 'Mod/Data/Scripts/Mod/Tests/Edited.cs', 'changed by someone')
    run.note(mods / 'Link')
    link_folder(mods / 'Link', kept)
    run.note(mods / 'Fixture')
    write_text(mods / 'Fixture/Data/x.sbc', 'x')
    run.note(kept)
    run.take_out()
    left = sorted(p.relative_to(mods).as_posix() for p in mods.rglob('*') if p.is_file())
    check(left == ['Mod/Data/Scripts/Mod/Core.cs', 'Mod/Data/Scripts/Mod/Tests/Edited.cs', 'Other/mine.txt'], 'holds only what was there before a run', left)
    check((kept / 'Test.cs').is_file() and not run.added.exists(), 'nothing outside it is removed')

    write_text(work / 'Dep/README.md', 'the source of a mod, without its Data')
    run.which, run.with_bridge = 'none', False
    run.ctx = SimpleNamespace(cfg_list=lambda *a: ['Dep=Dep'], path=lambda p: work / p, cfg=lambda *a: '')
    try:
        run.link_dependencies()
        said = 'linked'
    except Fail as e:
        said = str(e)
    check('MDK2' in said and not (mods / 'Dep').exists(), 'an extra with no Data folder is refused, naming MDK2', said)

    write_text(mods / 'Deployed/Data/x.sbc', 'deployed')
    write_text(work / 'OtherReal/Data/x.sbc', 'other')
    write_text(work / 'LinkSrc/Data/x.sbc', 'linked')
    dep_ctx = Context(work, detect_output=False)
    dep_ctx.mods = str(mods)
    dep_ctx.ini = {'mods': {'extra': 'Deployed=mods:Deployed, mods:Deployed'}}
    run.ctx = dep_ctx
    run.link_dependencies()
    check(not is_link(mods / 'Deployed') and (mods / 'Deployed/Data/x.sbc').is_file() and not run.added.exists(),
          'a real extra folder already in Mods is skipped without linking or noting')
    run.take_out()
    check((mods / 'Deployed/Data/x.sbc').is_file(), 'a skipped real extra folder survives take_out')

    dep_ctx.ini = {'mods': {'extra': 'Deployed=OtherReal'}}
    try:
        run.link_dependencies()
        said = 'linked'
    except Fail as e:
        said = str(e)
    check('real folder' in said and not is_link(mods / 'Deployed'), 'a different folder with the same name as a real Mods folder is still refused', said)

    link_folder(mods / 'Linked', work / 'LinkSrc')
    dep_ctx.ini = {'mods': {'extra': 'Linked=LinkSrc'}}
    run.link_dependencies()
    check(is_link(mods / 'Linked'), 'an existing link in Mods is not treated as a real folder')
    remove(mods / 'Linked')

    holder = hidden_popen([sys.executable, '-c', 'import sys, time; sys.path.insert(0, %r)\nfrom setkit.common import alone\nfrom pathlib import Path\n'
                               'with alone(Path(%r), "a long test"):\n    print("held", flush=True); time.sleep(60)' % (str(KIT), str(work / 'busy'))],
                              stdout=subprocess.PIPE)
    holder.stdout.readline()
    with alone(work / 'busy', 'x', 0) as free:
        check(free is False, 'one setk at a time: a second one is told')
    check('a long test' in read_text(work / 'busy'), 'one setk at a time: it says which', read_text(work / 'busy'))
    holder.kill()
    holder.wait()
    with alone(work / 'busy', 'x', 5) as free:
        check(free, 'one setk at a time: the next goes on when the first was killed')


def test_pulsar(work):
    print('Pulsar (LIVE_PULSAR=1)')
    run = object.__new__(Game)
    run.bin64, run.roaming, run.low = work / 'SE/Bin64', work / 'AppData/Roaming/SpaceEngineers', True
    saved = {k: os.environ.pop(k, None) for k in ('LIVE_PULSAR', 'LIVE_VIDEO_RECORD')}
    os.environ['LIVE_PULSAR'] = '1'
    try:
        run.command()
        said = 'started without it'
    except Fail as e:
        said = str(e)
    check(str(work / 'AppData/Roaming/Pulsar') in said, 'none found fails, naming where it looked', said)
    write_text(work / 'AppData/Roaming/Pulsar/Legacy.exe', '')
    check(run.command()[0] == str(work / 'AppData/Roaming/Pulsar/Legacy.exe'), 'found where its installer puts it', run.command())
    for k, v in saved.items():
        os.environ.pop(k, None)
        if v is not None:
            os.environ[k] = v


def test_knowledge():
    print('what is tested and written down')
    code = '\n'.join(read_text(f) for f in sorted((KIT / 'setkit').glob('*.py')) if f.name != 'selftest.py')
    texts = '\n'.join(read_text(f) for f in sorted((KIT / 'docs').iterdir())) + '\n'.join(re.findall(r'^"""(.*?)"""', code, re.S | re.M))
    scripts = {f.relative_to(how.SCENARIOS).with_suffix('').as_posix(): read_text(f) for f in how.SCENARIOS.glob('*/*.txt')}
    steps = [re.sub(r'^client\d* ', '', line).split() for text in scripts.values() for line in text.splitlines() if line.strip() and not line.startswith('#')]
    used = {words[0].lower() for words in steps}
    named = {re.split('[=<>!~]', word)[0].lower() for words in steps for word in words[1:]}
    ours = [c for c in control.commands() if (c[0] or c[1][6:]).lower() not in ('',)]
    missing = sorted({verb for verb, _, _ in ours if verb and verb.lower() not in used})
    check(not missing, 'every command has a scenario', missing)

    def seen(value):
        return any(n.startswith(value) for n in named) if value.endswith(':') else value in named
    missing = sorted({usage[6:] for verb, usage, _ in ours if not verb and not seen(usage[6:].lower())})
    check(not missing, 'every value has a scenario', missing)

    rows = how.features()
    linked = {s for _, scenarios_, _ in rows for s in scenarios_}
    check(linked <= set(scripts), 'setk how: every scenario it names exists', sorted(linked - set(scripts)))
    check(set(scripts) <= linked, 'setk how: every scenario is named', sorted(set(scripts) - linked))
    lost = [names for names, _, _ in rows if names not in [r[0] for _, r in how.ranked(re.split(r'[\s,]+', names.split(', ')[0]), rows)[:how.SHOWN]]
            and not names.startswith('every test')]
    check(not lost, 'setk how: every feature is found by its name', lost)
    settings = set(re.findall(r"cfg(?:_path|_list)?\('(\w+)', '(\w+)'", code))
    section = dict(how.reference())[next(n for n, _ in how.reference() if n.startswith('setk.ini'))]
    check(len(settings) > 15 and all(re.search(r'\b%s\b' % key, section) for _, key in settings), 'every setting of setk.ini is explained',
          sorted(key for _, key in settings if not re.search(r'\b%s\b' % key, section)))
    variables = set(re.findall(r"(?:env|environ\.get)\('((?:LT|LIVE|SETK|SIM)_\w+)'", code)) | {'SETK_ACCEPT', 'SIM_IDLE'}
    check(all(v in texts for v in variables), 'every environment variable is explained', sorted(v for v in variables if v not in texts))


def test_library():
    print('test library (dotnet)')
    bin64 = Context(KIT).bin64
    env = {'SETK_BIN64': bin64} if bin64 and not os.environ.get('SETK_BIN64') else None
    code, out = heavy(['dotnet', 'test', str(KIT / 'testing/SETestKit.Testing.Tests'), '-m:1', '-nr:false', '--nologo', '-v', 'q'], env=env)
    check(code == 0 and 'Passed!' in out, 'the test library passes its own tests', out[-1500:])
    code, out = update.build(Path(bin64)).run('--names', env=env)
    check(code == 0 and 'names: ' in out, 'threads that name the same definition at once do not wait forever', out[-1500:])
    code, out = update.build(Path(bin64)).run('--changes', bin64, bin64, env=env)
    check(code == 0 and not out.strip(), 'the change report finds nothing in a game that did not change', out[-1500:])


def test_engine():
    print('the engine (tests/features)')
    features = KIT / 'tests/features'
    code, out = setk('update', cwd=features)
    done = re.search(r'all (\d+) scenarios pass', out)
    check(code == 0 and done and int(done.group(1)) > 100, 'every scenario that needs no picture passes', out)
    code, out = setk('do', 'status', cwd=features)
    check(code == 0 and re.search('^sim=1 ', out, re.M), 'setk do reaches it', out)
    for command in ('fails nonsense', 'fails build b NoSuchBlock', 'fails remove nothing', 'fails set world nosuch=1', 'expect nothing exists=true'):
        code, out = setk('sim', 'do', command, cwd=features)
        check(code == 1 and 'passed' not in out, 'a name that does not exist fails a test: ' + command, out)
    code, out = setk('sim', 'do', 'build distchk LargeBlockBatteryBlock at=here+0,0,-20; expect distchk distance:player<5; expect distchk speed>5; expect distchk pos=0,0,0; remove distchk', cwd=features)
    check(code == 1 and 'distance:player is' in out and 'at ' in out and 'speed is 0m/s (vel' in out and 'm from 0,0,0)' in out,
          'distance, speed and pos failures print measured values and positions', out)
    setk('sim', 'down', cwd=features)
    code, out = setk('sim', 'status', cwd=features)
    check('not running' in out, 'down stops it', out)


def test_plugins():
    print('client plugins (tests/plugins, apart from tests/features: there no plugin loads)')
    folder = KIT / 'tests/plugins'
    code, out = setk('sim', 'test', cwd=folder)
    setk('sim', 'down', cwd=folder)
    check(code == 0 and re.search(r'^(\d+) of \1 scenarios passed', out, re.M), "the kit's test plugin loads, runs every tick and patches the game, for joined players too", out)
    code, out = setk('sim', 'do', 'modmsg 5354446978 failopen; dialog plugin FeaturePlugin', cwd=folder)
    setk('sim', 'down', cwd=folder)
    check(code == 1 and 'config dialog failed on purpose' in out and 'target of an invocation' not in out,
          "what a plugin's OpenConfigDialog() throws is reported as the plugin's own error", out)
    code, out = setk('sim', 'do', 'dialog plugin FeaturePlugin; dialog press Apply feature', cwd=folder)
    setk('sim', 'down', cwd=folder)
    check(code == 1 and 'needs quotes' in out and 'dialog press "Apply feature"' in out,
          'dialog press with a label of several unquoted words is a usage mistake that says to quote it, as dialog set takes its label', out)
    engine = sim.Engine(Context(folder))
    setk('sim', 'do', 'expect player exists=true', cwd=folder, SIM_IDLE='0.05')
    for _ in range(240):
        if not engine.running():
            break
        time.sleep(.25)
    log = read_text(engine.roaming / 'game.log') if (engine.roaming / 'game.log').is_file() else ''
    check(not engine.running() and re.search(r'SETestKit plugin: Dispose after [1-9]', log), 'a plugin gets Dispose when the engine stops by itself', log[-1500:])


def test_torch():
    print('Torch server plugins (tests/torch, with Torch\'s own DLLs from SIM_TORCH)')
    if not os.environ.get('SIM_TORCH'):
        print('  NOT RUN: set SIM_TORCH to a copy of the Torch folder (Torch.dll, Torch.API.dll, NLog.dll)', flush=True)
        return
    folder = KIT / 'tests/torch'
    code, out = setk('sim', 'test', cwd=folder)
    setk('sim', 'down', cwd=folder)
    check(code == 0 and re.search(r'^(\d+) of \1 scenarios passed', out, re.M),
          "the kit's test Torch plugin gets Init, Loaded and Updates, patches the game through PatchManager, and answers ! commands by promote level", out)
    engine = sim.Engine(Context(folder))
    setk('sim', 'do', 'expect player exists=true', cwd=folder, SIM_IDLE='0.05')
    for _ in range(240):
        if not engine.running():
            break
        time.sleep(.25)
    log = read_text(engine.roaming / 'game.log') if (engine.roaming / 'game.log').is_file() else ''
    check(not engine.running() and re.search(r'Torch Info SETestKit\.TorchPlugin\.Plugin: SETestKit Torch plugin: Dispose after [1-9]\d* updates, session gone, probe detached at Unloading', log),
          "a Torch plugin's NLog lines reach the game log, and when the engine stops by itself the session unloads before its Dispose", log[-1500:])


def test_update(work):
    print('a game update (builds a made-up next version of the game)')
    real, game, features = Path(Context(KIT).bin64), work / 'game/Bin64', KIT / 'tests/features'
    shutil.copytree(real, game)
    link_folder(game.parent / 'Content', real.parent / 'Content')
    code, out = update.build(real).run('--next', real, game)
    check(code == 0, 'the game changes', out)
    code, out = setk('sim', 'test', 'power', 'keys', 'physics', 'movement', 'screens', cwd=features, SETK_BIN64=str(game))
    setk('sim', 'down', cwd=features)
    check('did not build' in read_text(update.found(game, '.txt')) and update.state(game).get('use') == 'adapted', 'the engine no longer builds', read_text(update.found(game, '.txt')))
    check('4 of 5 scenarios passed' in out and 'screen.gentex' in out, 'it works all the same, but for what is gone', out)
    check('SETestKit: missing game members: Game.m_targetMs' in out, 'a string-looked-up member disappearing is reported instead of crashing', out)

    # Subtle update: builds cleanly and scenarios pass, but a patched method body changed and a whitelist entry was removed.
    subtle = work / 'game_subtle/Bin64'
    shutil.copytree(real, subtle)
    link_folder(subtle.parent / 'Content', real.parent / 'Content')
    code, out = update.build(real).run('--next', real, subtle, 'subtle')
    check(code == 0, 'a subtle game update builds', out)
    code, out = setk('sim', 'test', 'power', cwd=features, SETK_BIN64=str(subtle))
    setk('sim', 'down', cwd=features)
    check(code == 0 and '1 of 1 scenarios passed' in out, 'scenarios pass on the subtle update', out)
    orig_scenarios, orig_fit = update.scenarios, update.fit
    try:
        update.scenarios = lambda b, *n: (1, [], '1 of 1 scenarios passed\n')
        update.fit = lambda b: None    # keep FITTED on the real game
        update.check(subtle)
    finally:
        update.scenarios, update.fit = orig_scenarios, orig_fit
    subtle_report = read_text(update.found(subtle, '.txt'))
    check('all 1 scenarios pass' in subtle_report and 'REWRITTEN ' in subtle_report, 'change report still written with REWRITTEN when all scenarios pass', subtle_report)
    check('REMOVED Sandbox.Game.MyExplosionFlags' in subtle_report, 'change report lists removed script whitelist entry', subtle_report)
    check('previous report:' in subtle_report, 'change report keeps the previous report findable', subtle_report)
    code, out = setk('check', cwd=work / 'SetkSelftest', SETK_BIN64=str(subtle))
    check('script whitelist differs' in out, 'setk check warns in one line when whitelist differs', out)

    (game / 'Sandbox.Graphics.dll').unlink()
    code, out = setk('sim', 'do', 'expect player exists=true', cwd=work / 'SetkSelftest', SETK_BIN64=str(game))
    check(code == 2 and 'passed' not in out and 'does not run on the installed game' in out, 'a game it cannot run on: commands fail and say so', out)
    for file in update.HOME.glob('*.*'):
        if file.stem not in (update.game(real), 'latest', 'keen_news', 'noticed'):
            remove(file)


def test_plain_mod(work):
    print('a plain mod, in a folder of its own, and its way to MDK2 (setk mdk)')
    top, usings = work / 'plain', 'using VRage.Game.Components;\n'
    mod = top / 'src/My [Mod]'
    code = 'namespace Plain { [MySessionComponentDescriptor(MyUpdateOrder.NoUpdate)] public class Core : MySessionComponentBase { public const string At = @"a\\b"; } }\n'
    write_text(mod / 'data/scripts/Plain Mod/Core.cs', code)
    write_text(mod / 'data/Blocks.sbc', '<Definitions></Definitions>')
    write_text(mod / 'metadata.mod', '<ModMetadata />')
    write_text(top / 'README.md', 'not part of the mod')
    result, out = setk('init', top)
    check(result == 0 and read_ini(top / 'setk.ini')['mod']['content'] == 'src/My [Mod]', 'init finds it', out)
    result, out = setk('check', cwd=top)
    check(result == 0 and 'PASS scripts-Plain Mod' in out, 'check adds the usings that the game adds', out)
    result, out = setk('mdk', '--yes', cwd=top)
    check(result and 'nothing is changed' in out and 'using VRage.Game.Components;' in out and (mod / 'data').is_dir(), 'mdk changes nothing when MDK2 cannot build it', out)
    write_text(mod / 'data/scripts/Plain Mod/Core.cs', usings + code)
    result, out = setk('mdk', cwd=top)
    check(result == 0 and 'it works' in out and (mod / 'data').is_dir(), 'mdk tries it on a copy', out)
    result, out = setk('mdk', '--yes', cwd=top)
    check(result == 0 and (top / 'Plain Mod.csproj').is_file() and (top / 'Source/Core.cs').is_file() and (top / 'Content/Data/Blocks.sbc').is_file(), 'mdk --yes converts it', out)
    result, out = setk('test', cwd=top)
    setk('sim', 'down', cwd=top)
    check(result == 0, 'and it still passes its tests', out)


def test_scaffold(work, live):
    print('scaffold (setk new); builds run at low priority')
    mod = work / 'SetkSelftest'
    code, out = setk('new', 'Setk Selftest', '--dir', work)
    check(code == 0, 'new', out)
    for command in ('test', 'lint', 'check'):
        code, out = setk(command, cwd=mod)
        check(code == 0, command, out)

    core = mod / 'Source/SetkSelftestSession.cs'
    original = read_text(core)
    write_text(core, original.replace('Started = true;', 'throw new System.Exception("planted");'))
    code, out = setk('test', 'loads', cwd=mod)
    write_text(core, original)
    check(code and 'planted' in out and 'SetkSelftestSession.LoadData' in out and 'kit fault' not in out, 'a mod that throws while loading fails, by its own method', out)
    setk('sim', 'down', cwd=mod)

    def keys():
        ini = read_ini(mod / 'setk.ini')
        return [ini.get(s, {}).get(k) for s, k in (('mod', 'project'), ('tests', 'command'))]
    original, written = read_text(mod / 'setk.ini'), keys()
    code, out = setk('init', mod, '--force')
    check(code == 0 and keys() == written, 'init reads the scaffold back', '%s\n%s\n%s' % (out, written, keys()))
    write_text(mod / 'setk.ini', original)

    commands = mod / 'tests/live/commands/SetkSelftestCommands.cs'
    original = read_text(commands)
    write_text(commands, original.replace('Register()\n\t\t{', 'Register()\n\t\t{ System.IO.File.Exists("x");'))
    code, out = setk('check', cwd=mod)
    write_text(commands, original)
    check(code == 1 and 'MDK01' in out, "check catches a whitelist violation in the mod's own commands", out)

    rules = mod / 'Source/Rules.cs'
    original = rules.read_bytes()
    code, out = setk('mutate', 'Source/Rules.cs', '"host"', '"hots"', cwd=mod)
    check(code == 0 and 'KILLED: the tests failed' in out, 'mutate: the tests kill a mutant', out)
    code, out = setk('mutate', 'Source/Rules.cs', 'Decisions', 'Choices', cwd=mod)
    check(code == 1 and 'SURVIVED' in out, 'mutate: a change to a comment survives', out)
    check(rules.read_bytes() == original, 'mutate puts the file back')

    shutil.rmtree(next(mod.glob('tests/*.Tests')))
    write_text(mod / 'setk.ini', re.sub(r'(?ms)^\[tests\].*?(?=^\[|\Z)', '', read_text(mod / 'setk.ini')))
    code, out = setk('init', '--tests', cwd=mod)
    again, refused = setk('init', '--tests', cwd=mod)
    check(code == 0 and again and 'it has unit tests' in refused, 'init --tests adds unit tests, once', out + refused)
    code, out = setk('test', cwd=mod)
    setk('sim', 'down', cwd=mod)
    check(code == 0, 'and they run', out)

    run = object.__new__(livegame.Live)
    run.mods, run.added, run.which, run.with_bridge = work / 'ExtraMods', work / 'extra-added', 'none', False
    run.ctx = SimpleNamespace(cfg_list=lambda *a: ['Extra=SetkSelftest'], path=lambda p: work / p, cfg=lambda *a: '', state=work / 'state')
    run.mods.mkdir()
    run.link_dependencies()
    check((run.mods / 'Extra/Data/Scripts').is_dir(), 'an MDK2 project as an extra is packed, then linked')
    run.take_out()

    if live:
        print('live (setk live test on the scaffold)')
        code, out = setk('live', 'test', cwd=mod)
        setk('live', 'down', cwd=mod)
        print('\n'.join('       ' + line for line in out.splitlines()))
        check(code == 0 and '1 of 1 scenarios passed' in out, 'its first scenario passes')
        mods = Path(Context(mod).mods)
        check(not (mods / 'SetkSelftest/Data/Scripts/SetkSelftest/SETestKitCommands').exists(), 'its commands are gone from the Mods folder')
        remove(mods / 'SetkSelftest')
        for left in (mods.parent / 'Saves').glob('*/SetkSelftestLive'):
            remove(left)


def main(argv):
    if set(argv) - {'--quick', '--live'}:
        print(__doc__)
        return 2
    work = kit_out() / 'selftest'
    remove(work)
    work.mkdir(parents=True)
    test_basics(work)
    test_world(work)
    test_lint(work)
    test_lint_refs(work)
    test_lint_particles(work)
    test_models(work)
    test_control(work)
    test_no_console_window()
    test_mods_folder(work)
    test_pulsar(work)
    test_knowledge()
    for cases, what in (('Version Report', 'version and reporting instructions are available'),
                        ('Doctor', 'doctor warns when PowerShell execution policy blocks setk.ps1'),
                        ('Workshop', 'Workshop comments and discussions read public pages and report failures'),
                        ('Publish', 'publish previews and verifies updates with stand-in Steam answers'),
                        ('Workspaces', 'workspace layouts, local props, and init edge cases work'),
                        ('How Decompile', 'setk how ranking, capping, deduplication and decompile members work'),
                        ('EffectFilm', 'effect film analysis, APNG, contact sheets, and cfg restore work'),
                        ('EffectTools', 'effect find, show, copy, and BC7 sprites sheets work'),
                        ('EffectVisualReview', 'effect round folders, overview sheets, plain briefs, and review pages work'),
                        ('TestRunner', 'known defects, --repeat, --changed, --help, failure names, and client move sync work'),
                        ('LiveRecovery', 'live lease, status, and automatic recovery from interrupted runs work')):
        code, out = run_configured('python kit_cli.py ' + cases, KIT / 'tests/features')
        check(code == 0, what, out)
    if '--quick' not in argv:
        code, out = run_configured('python kit_cli.py Search', KIT / 'tests/features')
        check(code == 0, 'game code search finds names, references and descendants', out)
        test_library()
        test_engine()
        test_plugins()
        test_torch()
        test_plain_mod(work)
        test_scaffold(work, '--live' in argv)
        test_update(work)
    print('\nselftest: %d passed, %d failed' % (passed, failed))
    if not failed and '--quick' not in argv:
        hint = version.selftest_update_hint()
        if hint:
            print(hint)
    return 1 if failed else 0
