"""GridGarage's test grids, as its tools/live-game/world.py builds them, written for SETestKit.

GarageRig     static: a 9 x 7 armour floor with the garage (GridStorageBlock) at its back centre
ProbeShip     three armour blocks, a cockpit and a stator, one cell above the floor's right half
ProbeShipHead the stator's rotor head and two blocks: joined by TopBlockId, one mechanical group
ProbeStation  static: a 2 x 2 armour pad on the left
"""


def grids(kit):
    A = kit.LARGE_ARMOUR
    rig = [kit.block(A, (x, 0, z)) for x in range(-4, 5) for z in range(-6, 1)]
    rig.append(kit.block('GridStorageBlock', (0, 1, -5), xsi='MyObjectBuilder_UpgradeModule'))

    stator = ('\n          <TopBlockId>%d</TopBlockId>'
              '\n          <ShareInertiaTensor>false</ShareInertiaTensor>'
              '\n          <Displacement>0</Displacement>')
    ship = [kit.block(A, (x, 0, 0)) for x in range(0, 3)]
    ship += [kit.block('LargeBlockCockpitSeat', (0, 1, 0), xsi='MyObjectBuilder_Cockpit'),
             kit.block('LargeStator', (2, 1, 0), xsi='MyObjectBuilder_MotorStator',
                       extra=lambda: stator % kit.id('head rotor'))]
    head = [kit.block('LargeRotor', (0, 0, 0), xsi='MyObjectBuilder_MotorRotor', key='head rotor'),
            kit.block(A, (0, 1, 0)),
            kit.block(A, (1, 1, 0))]
    station = [kit.block(A, (x, 0, z)) for x in range(0, 2) for z in range(0, 2)]

    ship_at = kit.at((2, 1, -2), lift=0.2)
    return [kit.grid('GarageRig', rig, kit.at(), static=True),
            kit.grid('ProbeShip', ship, ship_at),
            kit.grid('ProbeShipHead', head, kit.offset(ship_at, (2, 2, 0))),
            kit.grid('ProbeStation', station, kit.at((-4, 1, -2)), static=True)]
