"""The test world's grids (setk.ini [world] grids). Positions count cells from a point 15 m in
front of the player and 3 m up: +X right, +Y up, +Z back toward the player. See SETestKit's
setkit/world.py (class Kit) for kit.block and kit.grid."""


def grids(kit):
    floor = [kit.block(kit.LARGE_ARMOUR, (x, 0, z)) for x in range(-2, 3) for z in range(-4, 1)]
    return [kit.grid('TestRig', floor, kit.at((0, 0, 0)), static=True)]
