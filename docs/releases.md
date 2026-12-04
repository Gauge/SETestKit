# Releases

The kit's version and the game version it last passed a full selftest on (`GAME_VERSION`) are in `setkit/version.py`.

- Raise the version once per release, compared with the last release: the first number when users must change their mods' `setk.ini`, scenarios or test code, the second for new features, the third for fixes.
- Release only with `GAME_VERSION` up to date for the installed game.
- A release is a git tag `v<version>` and a GitHub release that tells users what they need to know.
