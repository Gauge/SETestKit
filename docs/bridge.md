# The bridge

`bridge/` is the in-game mod that runs `setk do` commands. It must compile as C# 6 against the game's mod script whitelist (`cd bridge && ../setk check`; inspect game types with `setk decompile <Type>`).

## Rules

- Prefer a value to a command: `Adds("name", "explanation", read, write)` works in `get`, `set`, `expect` and `until` at once. Saved fields are readable without any code.
- A command does one thing: `On("verb", "usage", "explanation", args => ...)`. Both texts are plain one-line strings; `setk do help` reads them directly from the source.
- Say nothing on success. Fail by throwing, with what would have worked (`Close(wanted, names)`). Mistakes in the command itself (bad usage, unknown names) throw `Mistake`: `fails` never passes on one.
- When the game finishes work later, hold the next command: `WaitFor(() => done, seconds, "what")` or `resumeAt = tick + n`.
- Anything a command leaves behind, `clear` must undo (`Clean.cs`).

## Helpers and files

- Helpers: `Find` (targets), `Items` (what a target holds), `Site` (places), `BlockDefinition`, `Item`, `Give`, `Number`, `Bool`, `Vector`, `Choice<T>`, `Some`, `NameOf`.
- Files under `bridge/Data/Scripts/SETestKitBridge/`: `Bridge.cs` (queue and registration), `Commands.cs` (basics), `Targets.cs`, `Values.cs`, `Saved.cs`, `Building.cs`, `Terminal.cs`, `Clean.cs`, `FromMods.cs`, then one file per area (`Grids.cs`, `Industry.cs`, `World.cs`, `Modding.cs`).
- `bridge/ModCommands.cs` is the base class compiled into a mod for its own `tests/live/commands/*.cs`.
