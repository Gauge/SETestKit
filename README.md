# SETestKit

Tests Space Engineers mods, any mod, with the game's own code but without starting the game. Seconds, not minutes. What only the real game can show, it tests there.

    build a LargeBlockBatteryBlock
    until a/Battery working=true
    expect a/Battery charge>0

It is made for AI agents: every command answers in a line or two and says what would have worked. People can use it just as well.

## Install

Needs Space Engineers, Python 3.8+ and the .NET SDK 9+. To test in the real game on Linux, also gamescope and Proton.

    git clone https://github.com/Gauge/SETestKit
    cd SETestKit
    ./setk doctor          what is missing on this machine (Windows: setk doctor)

Put `setk` on your PATH: on Linux link it into `~/.local/bin`, on Windows add this folder. PowerShell then runs `setk.ps1`, which needs scripts allowed (`Set-ExecutionPolicy -Scope CurrentUser RemoteSigned`, already the default in PowerShell 7); cmd.exe runs `setk.cmd`.

## Use

    cd path/to/your/mod
    setk init              writes setk.ini and a first test
    setk test              checks the mod's files, scripts, whitelist and tests
    setk guide             everything else, on one page (point your AI agent here)

Any mod works as it is. New to modding, or tired of copying files? We recommend [MDK2](https://github.com/malforge/mdk2): `setk new "My Mod"` starts a mod with it, and `setk mdk` converts one you have, after checking on a copy that the result is the same.

## Report a problem

Run `setk how report` for the [reporting instructions](docs/reference.md#report--issue-kit-bug).

## Good to know

- `setk sim` and `setk test` run a mod's code outside the game's sandbox, with your permissions. Only use them on mods you trust.
- It is developed on Linux. On Windows, all commands and engine scenarios have been tried under Wine, except that the `setk publish` preview failed there. Controlling the real game has not been tested on Windows itself. Reports are welcome.
- It contains no game files. It uses the copy you own, and does not unlock DLC or get around any of the game's checks.

To change the kit itself, read AGENTS.md. Licence: MIT. Not affiliated with Keen Software House.
