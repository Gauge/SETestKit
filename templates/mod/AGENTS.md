# {{name}}

A Space Engineers mod, tested with [SETestKit](https://github.com/Gauge/SETestKit): run `setk guide`.

- `setk test` runs every test. `python tools/validate.py` builds it and runs the unit tests only. `dotnet build {{folder}}.csproj` packs it into the game's Mods folder.
- `Source/` is the code (C# 6), `Content/` everything else that ships.
- Never rename the project `{{folder}}`: the game names every world's storage folder after it.
- `mdk.local.ini` is this machine's game path and is not committed.
