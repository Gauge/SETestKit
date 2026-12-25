# The engine and game updates

## The engine

`SETestKit.Engine` runs the game's own assemblies in a plain .NET 9 process, hosted by `SETestKit.Sim`. What is missing is replaced, not imitated:

- Native wrappers: `Natives.cs`
- Havok physics replaced by BepuPhysics: `Physics*.cs`
- Windows and .NET Framework differences: `Platform.cs`, `Patches.cs`
- Null renderer: `Screens.cs`, `Particles.cs`
- Simulation loop: `Host.cs` (time passes only while a command runs, by the mods' clock too in `Clock.cs`)
- Joined players: a second process (`Guest.cs`) that ticks when the server does, using the game's own replication over `Network*.cs`
- Client plugins (`SIM_PLUGINS`): `Engine.Assemblies`, `Start`, `Tick` and `Stop`, loaded as the dedicated server loads its plugins; `tests/features` loads none, `tests/plugins` only the test plugin in `testing/SETestKit.FeaturePlugin`. Torch server plugins among them (`SIM_TORCH`): `Torch.cs`; `tests/torch` loads only `testing/SETestKit.TorchPlugin`, built against `SIM_TORCH`

Rules:

- A difference from the game is a bug: fix the cause for every mod, never a special case for one.
- Never make the engine own, unlock or skip what the game checks for (DLC, skins, developer keys, Steam).
- Logs live in `out/sim/<mod>-<hash>/` (`output.txt` and `game.log`; a joined player's under `players/`). For a hang: `dotnet-stack report -p <pid>`.

## Game updates

The engine uses the game's private members, so a game update can break it. Run `setk update help` for the repair workflow. What keeps it working:

- `Changes.cs` finds what is gone or new and writes an engine that does without it. `Changes.cs` and `Program.cs` may not reference the game's types.
- A patch that no longer fits is skipped, and so is a bridge command that no longer compiles: both are named in `output.txt`. Do not make one depend on another.
- The precompiled copies of the game (`Natives.cs`) have small methods inlined in their callers, which a patch of such a method misses. Patch what it calls instead, as `Patches.NamesAddedTwice` does.
- Tests run on the newest game only: players have no other. `out/game/fitted` holds the assemblies of the last game all scenarios passed on, to build and compare with, never to run.
- `Next.cs` fabricates a game update for `setk selftest`. When a real update breaks something in a new way, add that case there.
- New code: prefer members that mods may use, then public ones. Nothing the engine can do without may stop it: use `?.` after reflection, and `Idle.Of<T>` to fit any version of an interface.
