# {{name}}

A Space Engineers MDK2 mod. `Source/` holds the mod scripts (C# 6); `Content/` holds everything else that ships.

## Test

- `setk test` runs lint, script whitelist (`setk check`), unit tests, and engine scenarios.
- `setk test <name>` runs one scenario from `tests/live/scenarios/`.
- `python tools/validate.py` builds the mod and runs the unit tests only.
- `dotnet build {{folder}}.csproj` packs the mod into the game's `Mods/` folder.

## Rules

- Never rename `{{folder}}` after publishing: every world stores this mod's data under that folder name.
- Keep `Source/` valid C# 6 and within the game's mod script whitelist (`setk check`).
- Do not commit `mdk.local.ini` or `tests/setk.local.props` (machine-local paths).

## Reference

Tested with [SETestKit](https://github.com/Gauge/SETestKit): run `setk guide` for the workflow, `setk how <topic>` for game features and kit options, and `setk search` / `setk decompile` for game code.
