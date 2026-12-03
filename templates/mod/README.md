# {{name}}

A Space Engineers mod (MDK2 project `{{folder}}.csproj`), tested with [SETestKit]({{kit}}/README.md).

| | |
|---|---|
| `python tools/validate.py` | build against the game, check the script whitelist, run the offline tests |
| `setk lint` | definitions: XML, duplicate ids, missing models and icons, script placement |
| `setk check` | the scripts and the probe compiled as the game compiles them |
| `setk live e2e` | the real game, headless: build the test world, load the mod and probe, report |
| `dotnet build {{folder}}.csproj` | pack the mod into the game's Mods folder (`output` in mdk.local.ini) |

- `Source/` is the mod's code, `Content/` everything else it ships (Data/, Models/, Textures/, metadata.mod).
- Keep the project named `{{folder}}`: the name is the script folder, and the game names every world's
  storage folder after it.
- `mdk.local.ini` is this machine's game path and Mods folder; it is not committed.
