Sections for setk how. The heading is the name, then words it is also found by.

## report | issue, kit bug
In your SETestKit checkout, update the kit and record its version and commit.

    git pull --ff-only
    setk version
    git rev-parse HEAD

Reproduce the problem on the updated kit. Reduce it to the smallest scenario that shows a kit fault, without the mod if possible. Search https://github.com/Gauge/SETestKit/issues or use:

    gh issue list --repo Gauge/SETestKit --state all --search "short description of the problem"

Write one problem per issue. Include the version and commit above, your system, the scenario, the actual output, what you expected and how you know, and the cause or fix if you found it. A pull request is welcome too.

Issues are public. Leave out people's names, paths containing a user's name, and private mod code. Save the draft as issue.md and show it to your user. Post only with their approval.

    gh issue create --repo Gauge/SETestKit --title "Short description" --body-file issue.md

Or open https://github.com/Gauge/SETestKit/issues/new and paste the approved draft.

## setk.ini | config, mod settings, folders, worktree
At the mod's root, paths relative to it (so git worktrees work independently); paths also accept mods:<Name> for the game's Mods folder on any OS, plus ~ and environment variables. setk init writes one, guessing from the repository. Commands use the nearest one above the working directory, or SETK_CONFIG. Comments start with ; after a space.
    [mod]    name = My Mod
             project = MyMod.csproj               an MDK2 project: packed to Mods/<project name>
             folder = MyMod                       or a plain mod: copied to Mods/<folder>
             copy = Data Models metadata.mod      ...only these (default: all but a developer's own files)
             content = src/MyMod                  where its Data folder is, when not beside setk.ini
             scripts = Code                       where its .cs files are, when not in Source or Data/Scripts
             workshop = 1234567890                the published id for upgrade, LT_MOD=workshop, workshop comments and publish
             load = none                          what to load: local (default), workshop or none (LT_MOD wins)
             keep = no                            takes the mod out of the Mods folder again when the game stops
    [log]    mine = regex                         the mod's own log lines (setk sim log, setk live log)
             errors = regex                       lines that fail a run, besides compile errors and exceptions
    [world]  name = MyModLive                     the test world, built beside your saves
             source = My Save                     the save its planet and character are copied from (never changed; default: Earth)
             set = EnableSpectator=true, X=1      session settings
             copy = Storage/<mod id>_<script folder>/cfg.xml=tests/live/cfg.xml    files placed in the world
    [mods]   extra = AddOn=examples/AddOn, Other=mods:Other   local mods loaded beside it (mods:<Name> is in the game's Mods folder)
             workshop = 1234567890 1234567891     dependencies, subscribed once
    [live]   scenarios, commands                  other folders than tests/live/scenarios and tests/live/commands
    [tests]  command = python tools/validate.py   the unit tests, for setk test and setk mutate

## scenarios | keep a test, regression, live test, sim test, changed
tests/live/scenarios/<name>.txt: setk do commands, one per line, # for comments. setk test runs them in the engine (setk test <name>: just that one), setk live test in the game. Prints failures only, naming the scenario and line (FAIL <scenario> line N: ...), and failures of distance, pos, speed, altitude and gravity include the measured values and positions involved. Each starts clean. One that checks nothing fails.
Shots and looks need the game, so setk test leaves those scenarios to setk live test. A comment "# needs the game: <why>" does the same, "# needs the engine: <why>" the opposite. A comment "# known defect: <text>" marks a scenario that fails on purpose until a known bug is fixed: it passes while failing, printing the line it failed at (check that this is the bug, not a mistake in the scenario), and fails once the scenario passes so you remove the marker.
    save; reload          does it survive a save?
    upgrade               the world so far was made by the published version, from here your code runs
    setk test --changed   run only scenario files added or changed since git merge-base with the default branch (a fast loop while iterating, not a full run; same for setk live test --changed)
    setk test --repeat N [name]   run each selected scenario N times and print pass counts (same for setk live test)
Check the state before the action as well as after it, or the test cannot fail. Examples: tests/features in the kit.

## flaky | flaky failures, repeat, intermittent
To check whether a scenario is flaky, run it multiple times with --repeat N:
    setk test --repeat 5 <name>
    setk live test --repeat 5 <name>
When runs disagree (some pass and some fail), the run fails and labels the scenario FLAKY with its pass count:
    FLAKY <name>: 3/5 passed
Common causes in Space Engineers: bare expect instead of until or within= (many blocks update every 100 ticks), background airtightness or projector loads, or unwaited multiplayer replication.

## commands of a mod's own | internals, ModCommands, every tick, in-game test code, probe, custom command, custom value
For what only the mod knows. Classes in tests/live/commands/*.cs, compiled into the mod while the test game runs, so they can use its internal members. C# 6.
    [MySessionComponentDescriptor(MyUpdateOrder.NoUpdate)]
    public class MyModCommands : SETestKit.ModCommands
    {
        protected override void Register()
        {
            Adds<IMyTerminalBlock>("stored", "how many items the store holds", block => Store.Of(block).Count);
            On("fill", "fill <count>", "fills every store", words => { Store.FillAll(int.Parse(words[0])); return null; });
        }
    }
Then: setk do "fill 3; expect base/Store stored=3 within=5". Throw an exception to fail: its message is what is printed.
It is a session component: for code that runs every tick use MyUpdateOrder.AfterSimulation and override UpdateAfterSimulation.

## unit tests | offline tests, xunit, test project, SETestKit.props
For calculations, rules and many cases at once. Whatever needs blocks, players, physics or the terminal: a scenario, which runs the real thing.
setk init --tests makes a project for them (setk new has one). Its tests/Directory.Build.props imports the kit's testing/SETestKit.props via the gitignored tests/setk.local.props (or SETK_HOME): the real game assemblies on .NET 9, and SETestKit.Testing. Link the mod's code, never copy it:
    <Compile Include="$(SetkModRoot)Source/**/*.cs" LinkBase="Mod" />
    [assembly: CollectionBehavior(DisableTestParallelization = true)]      needed with FakeGame
A public method that lost its [Fact] is a build error. Keep rules free of game calls where you can.

## FakeGame | fake, mock, MyAPIGateway, Fake<T>
FakeGame.Server(), DedicatedServer() or Client() puts fakes behind MyAPIGateway: Utilities (storage, serializers, InvokeOnGameThread until Pump()), Multiplayer (Sent, Deliver), Session, Entities (World), Parallel, Players. What is not set up throws and names the member: game.Utilities.On("Name", ...). Fake<T> does any other interface. ToBinary/FromBinary/ToXml/FromXml use the game's serializers. ModPaths finds the mod's and the game's files.

## joined players | multiplayer, client, server, sync, replication, dedicated server, admin, promote
In the engine only: each player is a second engine, joined to the first by the game's own networking. Never start a real server.
    build a LargeBlockBatteryBlock share=All  at the server, shared with the joined player
    client until a/Battery exists             client before a command: on their machine, where the player joins with the first one
    move client a+0,3,3                       client is also a target: the joined player. Waits until server and client agree on position before the next line (or fails if they never agree). The server ignores what they change from over 15 m away
    client set a/Battery ChargeMode=2         client2 is a second player
    expect a/Battery ChargeMode=2
    client leave                              client ... joins again, with nothing kept
Between two machines a fifth of a second passes, enough for most changes; give a mod that syncs less often within=2. Grids over 50 m away arrive later still.
Each machine has its own copy of the mod: client with any of its commands and values shows that one. An error there fails the test too. What changes the world (build, damage, save, ...) only the server can do. A comment "# dedicated server" makes it one.
For a joined player to change a terminal property, give them the block, share it with their faction or use share=All. Older scenarios that relied on everyone having access need one of these changes.
The first join of a run takes about 10 s, later ones 2, every player 1 GB.
A joined player is no admin: set client promote=Admin at the server promotes them as the server's Players screen does (None up to Admin), and clear puts them back. Offline and when hosting, the test player is Owner.

## FakeNetwork | multiplayer unit test, messages, network
For many cases at once, in a unit test: a server and its players, each with its own copy of the mod's statics, by the game's message rules.
    var player = net.Join(); player.Do(() => Core.Ask()); net.Deliver(); net.Server.Get(() => Core.Asked)
The rules: a player's SendMessageToOthers reaches the others as if from the server (fromServer=true proves nothing). A player cannot message another player directly: SendMessageTo goes nowhere. The server's messages to itself arrive at once, with sender 0 on a dedicated server. Unreliable messages over 1024 bytes are refused. Blocks and grids are not synced: a scenario with a joined player does that.

## Cost | performance, slow, speed, profile, memory, allocation
Use `Cost.Check` in unit tests for fast offline regression checks on isolated logic with `FakeGame`, and `cost` in `setk sim` to measure a mod's real per-tick CPU time, instructions, allocations and hotspots with real grids and blocks.
Fails a unit test when mod code takes over 3% more instructions than before; a busy machine does not matter.
    Cost.Check("a tick with 100 stores", () => core.Tick());
The first run records it in tests/costs.json: commit that. Accept a new cost with SETK_ACCEPT=1.
In a scenario or `setk do` (engine only), `cost [ticks] [all]` (default 100 ticks, mod under test only; `all` includes dependency mods) profiles the mod's own code and sets `world cost.us`, `cost.insn` (steady on a busy machine; cycles on Windows), `cost.bytes` and `cost.top`; nothing is patched when not measuring.

## KnownDefect | known bug, known defect
In unit tests:
    KnownDefect.Expect("R01", () => Assert.Equal(3, store.Count));
In scenarios, add a comment line:
    # known defect: <why it fails>
The correct behaviour, as an assertion or scenario. It passes while the bug exists (printing one quiet line in scenarios) and fails once it is fixed: then remove the KnownDefect wrapper or the known defect line.

## looks | screenshot, picture, compare, visual, review visuals, HUD, rendering
looks <name> [part] compares the screen with tests/live/scenarios/looks/<name>.png. The first run saves the picture: look at it, then commit it. SETK_ACCEPT=1 accepts a new one. Compare a part, not the whole screen: the sky moves.

## effect | particles, make an effect, particle effect for a mod, new effect, board, reference board, find, show, copy, sprites, film, animation, contact sheet, play, reloaddefs, brief, review, blind review, overview, page, round
Make a particle effect for a mod:
  1. Agree        Ask what triggers it, its size (m), how it moves, and how it ends.
  2. Find         setk effect find <words>   (inspect: show, sprites)
  3. Board        setk effect board <round> <effect...> [--image <ref.png>]
                  User approves the reference board before anything is built.
  4. Copy & edit  setk effect copy <effect> <new name>   (check with setk lint)
  5. Brief        setk effect brief <round> --add "<view, t=1.0s: statement>"
  6. Film         setk effect film <effect> --round <round>   (or --do "<cmds>"; --keep reloads .sbc)
                  Write one report.md per round; keep index.md short.
  7. Blind review Give a second agent only overview.png and *_sheet.png (not brief.md), ask what each view
                  shows, and compare with brief.md. Never open *_anim.png as an image (viewers show frame 1).
  8. Wire & test  Put it in the mod with a scenario that plays it (play <effect> <place>) and run setk test.
  9. Approve      setk effect page <round>   (user approves the final film)
For space distortion/refraction effects, see setk how distortion.

Command reference:
setk effect find <words> searches the game's and the mod's particle effects by name, emitter names, colour, shape (planar, streaks, burst, stream, cloud, anim, collide), size, duration, looping and atlas cell, one line each, best first.
setk effect show <effect> prints only the values that differ from the game's defaults, with what each property really does (collapsing disabled emitters unless --all).
setk effect copy <effect> <new name> writes a trimmed copy into the mod's Data folder that plays like the original; it never overwrites files, never reuses a game effect name, and reports any lint issues present in the original.
setk effect sprites [atlas|effect] decodes the installed game's BC7 particle atlases (Atlas_D_01..G_01, or a custom atlas) into numbered PNG sprite sheets matching Array offset; given an effect name, it renders only that effect's exact atlas grid(s) with its used cells highlighted.
setk effect distort <name> [--shape ring|disc|sphere|shards|spiral] [--pattern flat|ripple|swirl|cracks|haze] generates ready-to-load SHIELD distortion assets (.mwm, .dds, .sbc) into the mod using Python standard library only. See setk how distortion.
setk effect board <round> [<effect> ...] [--image <file> ...] films a still and short loop of each candidate game effect into a round folder and builds one HTML reference board page with each candidate's name, look, size, duration, and user reference pictures for approval before building.
setk effect film <effect> films a particle effect in the real game (HUD-free, exact 1/60 s frames, normal graphics, or --low) beside a known-size reference block on dark space and a sunlit bright wall. Writes a labelled contact sheet PNG (320x180 panels by default, dropping nearly identical consecutive panels), a 24-bit APNG animation for browsers (add --still [sec] for one cropped still PNG at peak or sec), and start/peak/end, size, brightness, and flicker/jump findings. The raw frames setk's game recorded (noted by name and hash as it records) are deleted afterwards, and Recording/ too if setk made it; any other file there, the player's frames included, stays.
setk effect film --setup "<cmds>" --do "<cmds>" films what a mod does while setk do commands run. The --do commands start at t=0, and their waits are filmed; the clip is --duration long from t=0, so make it cover them. Pass --round <name> to write each round into its own folder with manifest.json (views, times, settings, mod commit), overview.png (one labelled key frame per view), and a short index.md listing rounds; sheets are cropped to what changed plus the middle of the frame, so aim the view at the block; a view named X_off is cropped exactly like X (and X like X_off), whichever was filmed first, so on/off twins show the same area (film X first: an X_off filmed first is not cropped, and to re-film a pair, remove both from manifest.json); write one report.md per round next to its films and keep index.md short so nobody rereads a growing report. Pass --moments <t1,t2,...> to choose exact contact-sheet timestamps in seconds (all kept; without it, nearly identical panels are dropped), --panel <WxH> for panel size, --still [sec] for one still PNG, or --realtime to capture live window frames without SyncRendering/-video_record (works on planet worlds; sheet and output state that frames are not exact and report interval variation). With --keep, edited .sbc effect files reload in-world (reloaddefs) without restarting the game or reloading the world. In scenarios, play <effect> <place> [scale=1] [vel=x,y,z] starts an effect in both the engine and the game.
setk effect brief <round> --add "<view, t=1.0s: statement>" writes plain-text checkable visual statements to <round>/brief.md before filming.
setk effect overview <round> [--at <sec|view=sec,...>] builds one labelled overview contact sheet (peak or given times, 320x180 panels); open per-view *_sheet.png files only when needed.
For a blind review, give a second agent only the round's overview and sheets (not brief.md), ask what each view shows, and then compare its description against the brief. A visual is called right only after a blind review.
setk effect page <round> builds a self-contained HTML + H.264 MP4 grid folder (picking an available ffmpeg H.264 encoder such as libx264 or libopenh264) for a person to watch; pass --image <file> to include reference pictures.
Do not open APNG (*_anim.png) films as images: image viewers show only frame 1, which looks like the whole animation.

## distortion | refraction, shield, shockwave, heat haze, lens, hologram, glass, TextureChanges, distort
A mod can bend space behind any custom 3D .mwm mesh using draw technique SHIELD and its own <TransparentMaterial> (no vanilla SafeZone edits, works at Normal and Low graphics, visible out to 1000 m and from inside).

1. Generate assets (pure Python stdlib, writes Models/<name>.mwm, Textures/<name>_{alpha,ng}.dds, Data/TransparentMaterials_<name>.sbc):
    setk effect distort ShockRing --shape ring --pattern flat --band 0.85 --strength 0.055
    shapes:   ring (--band 0.85 thin, 0.45 wide), disc (flat, pure normal-map pattern), sphere, shards, spiral
    patterns: flat, ripple, swirl, cracks, haze (add --scroll 0.2 for ripple, 0.65 for haze)

2. Material numbers in Data/TransparentMaterials_<name>.sbc (measured in game 1.211):
    Texture (.r):         glow mask; black_alpha.dds gives pure distortion with zero glow
    GlossTexture:         tangent-space normal map (bend direction); its alpha * Fresnel = IOR (spatial alpha: code only)
    ReflectionShadow:     bend strength — 0.008 barely visible, 0.04 clean lens, 0.06-0.08 upper clean limit, 0.10+ dark TIR rim, 0.35 black-hole pinch
    Fresnel:              IOR — -1.5 diverges, +1.5 converges, |Fresnel| < 1.0 (e.g. 0.65) avoids dark grazing-angle TIR rims
    ShadowMultiplier:     X = UV tiling per unit Y-scale: trunc(scale*X + 0.5) (code only); Y = U-axis UV scroll speed (0.2 ripple, 0.65 haze)
    LightMultiplier:      X = glow (0 for pure distortion); Y/Z = rim + geometry-intersection contour falloff/strength with SoftParticleDistanceScale (e.g. 6.0)
    Reflectivity, Gloss:  environment cubemap sheen (e.g. 0.85 / 0.9 gives zero-glow liquid glass)
    TriangleFaceCulling:  true = front only, false = double-sided; back faces discard past 2*radius regardless (Pixel.hlsl)

3. Script pattern (client-side, whitelisted, 60 Hz):
    var ent = new MyEntity();
    ent.Init(null, Path.Combine(ModContext.ModPath, "Models", "ShockRing.mwm"), null, null, null);
    ent.Save = false; ent.SyncFlag = false; ent.NeedsWorldMatrix = true;
    ent.Render.CastShadows = false; ent.Render.FadeIn = false; ent.Render.FadeOut = false;
    ent.PositionComp.SetWorldMatrix(ref worldMatrix);   // uniform or non-uniform scale works
    MyEntities.Add(ent, true);
    // Per tick: SetWorldMatrix(ref m) to expand/rotate/billboard; fade with Transparency (0..0.999f) + UpdateTransparency().
    // Hologram mode: Transparency < 0 (-0.12 scanlines + flicker + 1.5x brighten, -0.45 8x8 Bayer dither, -0.80 nearly gone).
    // Live texture swap: set ent.Render.EnableColorMaskHsv = true, then
    //   ent.Render.TextureChanges = new Dictionary<MyStringId, MyTextureChange> {
    //       { MyStringId.GetOrCompute("ShockRing"), new MyTextureChange { NormalGlossFileName = Path.Combine(ModContext.ModPath, "Textures", "other_ng.dds") } }
    //   };
    // Cleanup: ent.Close() when finished and in UnloadData().

4. Traps:
    - Transparency = 1.0f does NOT hide the entity (CustomAlphaToOpacityInternal(1.0) returns 2.0, code only): clamp to <= 0.999f before Close().
    - uvScale = trunc(modelScale * ShadowMultiplier.x + 0.5) (code only): if scale * X < 0.5, UVs collapse to one pixel. modelScale uses the Y column only (code only).
    - TextureChanges silently does nothing unless EnableColorMaskHsv = true, and a mod-relative path ("Textures\\...") resolves against game Content/ and goes flat: always pass Path.Combine(ModContext.ModPath, ...).
    - Spawning with Render.Visible = false before MyEntities.Add prevents the entity from showing when Visible is later set to true: for flip-books, keep Visible = true and hide inactive frames with Transparency = 0.999f.
    - Crossfading two distortion strengths with Transparency alpha-blends a double exposure rather than interpolating the bend.
    - |Fresnel| > 1.0 causes dark Total Internal Reflection crescents at high ReflectionShadow (>= 0.08).

5. Limits:
    - Workshop mods cannot ship HLSL shaders (MyShaderCompiler.ShadersPath loads game Content/Shaders only; ShieldLit is not compiled — code only, invisibility confirmed live).
    - MyTransparentMaterials and MyRenderProxy are prohibited by the whitelist (setk check), so material numbers cannot change at runtime.
    - GPU particles (both behind and in front) and overlapping distortions are not bent (SHIELD samples the pre-transparent opaque buffer m_lastFrameSrv).
    - Single refraction sample per pixel: no blur, no colour fringes, no per-frame procedural noise, no full-screen warp (code only).
    - UV scrolling is U-axis only; no V scrolling (code only).
    - It shows only what is behind it: in front of black sky, or beyond about 500 m, players hardly notice it. Let glow (particles) carry the effect and the distortion add to it.
    - A wide band at a large radius copies pieces of what is behind it into open space; thin bands (--band 0.85) or fast rings hide this.
    - The entity exists only on the machine that spawns it: spawn it on every client (not on a dedicated server), like particle effects.

## live options | environment, LT_MOD, SETK_MAX_LOAD, LIVE_LOW, resources, load, cleanup, interrupted, restore
LT_MOD=workshop the published version, none no mod. LT_COLD=1 restarts on reload. LT_IDLE=30 minutes until an unused game stops. setk how live lists the rest.
The game runs hidden (Linux: gamescope, Windows: a small window behind yours) at the lowest settings and priority on 8 cores, so it starts on a busy machine too. LIVE_LOW=0 runs it full size, and waits up to SETK_LOAD_WAIT seconds (3600) for the load to drop under SETK_MAX_LOAD (40). Builds run at SETK_NICE (10).
There is one game: setk commands take turns with it, whoever runs them.
It never touches other saves, puts the player's settings and last session back, and takes test code out of the Mods folder when it stops. Unless LIVE_LOW=0, it plays with the game's default field of view (70), so looks pictures match whatever the player set.

## live recovery | interrupted, killed, leftover, restore, lease, stale
Only one mod folder can use the real game at a time: setk records a lease (folder, pid, command, since when). A second `setk live` from another folder while the lease's process is alive refuses in one line naming the holder. A lease whose process is gone is stale.
If a `setk live` or `setk effect film` run is interrupted or killed (for example SIGKILL), leftovers (`SpaceEngineers.cfg` backup, `LastSession.sbl` backup, `SETestKitBridge` and test code in `Mods/`, recording state) are restored automatically at the start of `setk live`, `setk live deploy`, `setk publish`, and `setk doctor`, which prints one line saying what was restored.
Only items that are still exactly as setk left them (matching recorded file hash or link target) are restored automatically. If the player changed a file or link in the meantime, automatic restore leaves it alone, keeps the backup, and prints one line naming what differs and `setk live down --force` to restore it anyway. A kept `SpaceEngineers.cfg` backup moves aside: a plain `setk live down` or a later session never puts it back over the player's newer settings, only `--force` does.
If Space Engineers is running and setk did not start it (the player is playing), setk restores nothing, touches nothing, and says so. While a game setk started still runs without a live lease (an interrupted run, or another setk copy's game), automatic recovery also touches nothing and says so in one line; only `setk live down` stops it.
`setk live status` prints one line without modifying anything: whether the lease is free or held (by whom and since when), whether the game is running and who started it, and any leftovers waiting to be restored.

## this machine | install, local.ini, paths, Windows, Linux
Python 3.8+, .NET SDK 9+, the game; on Linux also gamescope and Proton. setk doctor says what is missing and writes local.ini (binarypath: Bin64, output: the Mods folder). SETK_BIN64 and SETK_MODS win over it. On Linux link setk into ~/.local/bin, on Windows add the kit to PATH. PowerShell runs setk.ps1 (Windows PowerShell 5.1 needs Set-ExecutionPolicy -Scope CurrentUser RemoteSigned; setk doctor warns when blocked), cmd.exe runs setk.cmd.
Windows: all commands and engine scenarios have been tried under Wine, except that the setk publish preview failed there. On Windows 11 itself, setk live runs every live feature scenario (tests/features), with shots and looks; the game window comes forward for each click, key and shot, and stays in front from a hold until its release (the game lets go of all input while it is behind), so keep typing elsewhere out of those moments.

## game updates | new game version, patch, engine broke, keeps working
Tests always run on the installed game. `setk version`, `setk doctor` and `setk guide` show when the installed game is newer than `GAME_VERSION` (with the engine state, change report path, and "tell the kit's owner") and when Keen has released a newer version on Steam (cached for 6 hours, 3 s timeout, skipped offline; `SETK_NO_NEWS=1` disables it); `setk test` prints the notice once per game version. The first `setk sim` command after an update checks the engine on it, once, and always writes a change report (including REWRITTEN patched methods, missing string-looked-up members, and script whitelist differences vs MDK2 analyzers), keeping the previous report findable. `setk update --status` prints a one-line summary for scripts and coordinators; `setk update --notes [version]` prints and saves Keen's plain-text patch notes. To repair the engine: `setk update help`.

## MDK2 | mdk, convert, plain mod, Visual Studio, project, csproj
Recommended, not needed: every command works on a plain mod (a Data folder) and on an MDK2 project (github.com/malforge/mdk2) alike. MDK2 shows forbidden calls while you write, and packs the mod at every build. setk new makes such a project.
setk mdk tries whether a plain mod can become one and changes nothing; setk mdk --yes does it. Not for mods with several script folders, or .cs files directly in Data/Scripts: MDK2 packs one folder.

## published mods | rename, script folder, publishing, upgrade
Never rename an MDK2 project or a script folder after publishing: the game names each world's Storage/<mod id>_<script folder> after it, so every world would lose its settings. setk lint compares it with the published copy. An upgrade scenario proves old worlds still load.
