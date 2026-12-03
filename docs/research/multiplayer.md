# Multiplayer and saving

Multiplayer is tested synthetically only, with `FakeNetwork` (`testing/`). That was the user's decision on 2026-12-02,
because it cannot be tested locally. Do not start a server, upload test mods, or look for ways around the game's checks:

- The game refuses mods without a Workshop id in multiplayer, on the server and on the joining client.
- A dedicated server lists itself publicly on Steam with this machine's address.
- The client takes plugins only with a secret passphrase.

## How mod messages travel

Read from the game's code (1.211: `MyModAPIHelper.MyMultiplayer`, `MyReplicationServer`). `FakeNetwork` does the same.

| Sent by | Call | Who gets it | Sender they see |
|---|---|---|---|
| a player | `SendMessageToServer` | the server | the player |
| a player | `SendMessageTo` another player | **nobody**: the server sends it back to the sender, who ignores it | |
| a player | `SendMessageToOthers` | the server | the player |
| | | the other players | **the server**, `fromServer` true: not proof that the server said it |
| the server | `SendMessageToOthers` | every player, not itself | the server |
| the server | to itself | itself, at once, inside the call | itself; **0** on a dedicated server |

Unreliable messages over 1024 bytes are refused: the call returns false.

**Not covered:** the game's own syncing of blocks, grids and terminal values between machines.

## Saving and reloading

- **A scripted save is synchronous** (`IMySession.Save`), so a save can be followed by a reload at once.
- **`MyVisualScriptLogicProvider.SessionReloadLastCheckpoint`** reloads the world in the running game, and scripts
  are compiled again on every load. Run: changed code was picked up.
- **A mod that throws while the world loads ends the game**: the log says `MyInitializer.OnCrash`, and the process
  stays behind with a dialog. Run.

No test framework for mods exists to build on: the game ships none a mod can use, and a web search found none.
