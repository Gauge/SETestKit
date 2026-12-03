# Adding to the bridge

The bridge is the mod that runs `setk do` commands in the game. C# 6, and only what the game's mod whitelist allows.

1. Prefer a **value** to a command. `get`, `set`, `expect` and `until` already work on any value, so `Adds("temperature", ...)`
   is worth more than a new verb. Any saved field can already be read by its saved name, and `rebuild` can change it.
2. A **command** does one thing: `On("verb", "usage", "explanation", args => ...)`. Both texts are plain one-line strings:
   `setk do help` reads them from the source. Say what it does, not how.
3. **Say nothing on success.** `Say` only what was asked for.
4. **Fail by throwing**, saying what was wrong and what would have worked: `Close(wanted, names)` lists near misses.
5. **Never answer too early.** When the game does it later, hold the next command: `WaitFor(() => done, seconds, "what")`
   or `resumeAt = tick + n`. Never return a value the game has not computed yet, or one you are not sure of.
6. Every command and value has a **scenario** in `tests/features/<area>/`, checked against the plain game. It must be able
   to fail: check the state before the command as well as after it.

Helpers: `Find` (targets), `Items` (what a target holds), `Site` (places), `BlockDefinition`, `Item`, `Give`, `Number`, `Bool`,
`Vector`, `Choice<T>`, `Some`, `Close`, `NameOf`. Files: `Bridge.cs` (queue, registration), `Commands.cs` (basics), `Targets.cs`,
`Values.cs`, `Saved.cs`, `Building.cs`, `Terminal.cs`, `Clean.cs` (what `clear` puts back), `FromMods.cs` (commands a mod
adds), then one file per area.
