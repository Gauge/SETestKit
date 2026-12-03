# {{name}}

A Space Engineers mod, tested in the real game with SETestKit: run `setk guide` (or `{{kit}}/setk guide`).

- `python tools/validate.py` builds it and runs the unit tests. `dotnet build {{folder}}.csproj` packs it into the game's Mods folder.
- `Source/` is the code (C# 6), `Content/` everything else that ships.
- Never rename the project `{{folder}}`: the game names every world's storage folder after it.
- `mdk.local.ini` is this machine's game path and is not committed.
