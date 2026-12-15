# City Performance changelog

## 0.6.0

- The focus of this release is less main-thread work at midnight and during saves in large saves with many businesses. Four new options cover it, all on by default and each switchable on its own: portrait cache, midnight optimization, staffing and alerts optimization, and smooth sleep and lights. Like the other behavior features they install only on the audited game build and step aside on a conflicting patch. Offline checks: `tests/Tests.csproj` (456 checks), `tools/DetailCheck --vanilla` (68 checks), `tools/SaveCheck --hooks`. A 64-minute soak and baseline-off comparison ran on the agent rig before review fixes; live verification of the final code is still pending a playtest pass.
- Midnight optimization: the end-of-day financial summary gathers each business's salary, rent, marketing and licensing expenses in one pass over the day's transactions instead of one pass per business. Topbar money animations during the midnight wage and business runs are combined into one gain and one loss; the game's money change events and sounds still fire. `AdManager.HasLogoKey` results are remembered, and product market demand and weekly export lookups use an index built once per update.
- Portrait cache: character portraits are cached as JPEG bytes by appearance and visual age. A save whose portrait is unchanged writes the cached bytes on a background thread instead of rendering again, and an unchanged midnight HUD portrait is not redrawn. Render textures are reused and a texture and sprite are only created when a caller needs one, which fixes the texture leak in the game's save portrait path. Leaving the city and quitting wait up to 2 seconds for pending portrait writes.
- Background autosaves: the capture time limit is now 6,000 ms for the first, validating capture and 3,500 ms after that (was 1,500 and 500 ms). Background compression uses gzip's fastest setting. Manual and quick saves still use the native path. Background saves now run alongside the save hooks of the exact audited Food Trucks and Persistent City builds, with complete hook groups required; Persistent City's compression hand-off runs on CP's save worker. Any other foreign save hook still sends saves to native saving, and the disable log line now names the reason.
- Staffing and alerts optimization: building shift lookups use a cached index that schedule edits invalidate, the business alerts list uses one O(T log T) sort instead of O(T² log T), unchanged dirty-floor alerts skip their text rebuild, alert completion checks run only for the event types that fired, and HR plan and vehicle lookups use a checked index. Indoor workstations skip one redundant mesh merge, and the schedule auto-fill worker runs below normal priority.
- Smooth sleep and lights: while the time machine runs, the time step per frame is capped, with a smaller cap after a game tick that took 14 ms or more. Hourly light updates for buildings more than 120 units from the camera are spread over later frames (up to 32 per frame); turning the option off applies the ones still waiting.
- Real Life Overhaul 1.0.5: while RLO's district save holds records, CP sends that save to native serialization so RLO can put its records back on the game's save line. If the RLO assembly is loaded but that flag cannot be read, CP also stays native. Without RLO nothing changes. Audit: `docs/rlo-1.0.5-compatibility.md`. In-game verification is pending.
- Build: SHA-256 verification in `tools/build.sh` falls back to `sha256sum` when `shasum` is missing, for Git Bash.
- Ownership handoff preserves the full target of a refill call already in flight, while newer requests prevent stale restoration. Failed mod teardown now cancels pending refill and retains the observed Persistent City ownership decision even if CP's hooks remain installed.
- General pedestrian refill smoothing now stands down when Persistent City's assembly is present, including when it loads after City Performance. Pending refill work is cancelled without flushing, and one status line identifies Persistent City as the owner. Without Persistent City, the existing audited-build and conflict guards and refill behavior remain unchanged. Offline checks cover both load orders; native gameplay validation is still pending.
- The agent rig's patched copy of build 3682 (`095db579…28ed`) now counts as an audited build, so CP's behavioral features, BackgroundSaves included, run in rig tests. The live-game digest is unchanged, and any other digest still keeps them off. Audit: `docs/reviews/2026-11-07-agent-rig-3682.md`. Offline check: `tools/SaveCheck --rig-guard`.

## 0.5.1

- Slider value labels now show the value (for example, 150% and 5 min) instead of a literal {0}. Offline check: `tools/DetailCheck --slider-labels`.
- The trace export button now reads Export instead of the game's placeholder "Your Text Here". The row keeps its title, and other mods' captions are left alone. On an unaudited game build, the startup message now also names the presentation-only button-caption hook. Offline check: `tools/DetailCheck --button-captions`.

## 0.5.0 (22 October 2026), first Workshop candidate

- Experimental first Workshop release. All behavior features and experiments now default on; performance summaries, trace recording, automatic trace export and extra diagnostics default off. Existing saved choices are preserved.
- If problems occur, turn on Performance summaries (logging), then disable features one by one and repeat the same route or action to find the best setup for your city.
- Audited-build and conflict guards remain active. Bakery, Hyperreal and HART Free Camera features require their supported dependencies.

- Camera-aware world coverage now starts only when the HART Free Camera bridge is loaded. Without it the game keeps its own coverage, camera far clip, decal distance, traffic observers and pedestrians. Before this, a game without HART Free Camera still got wider main-camera coverage at 150%.
- Each setup step runs on its own. If a game update breaks one feature, the log names it and the other features still load. Before this, one failing step skipped every step after it and switched off pedestrian refill.
- If a feature's per-frame tick, city start or city stop fails to load after a game update, that feature stops for the session and logs once instead of throwing every frame. Game exceptions still propagate as before.
- A HART Free Camera bridge that throws is dropped for the session, and coverage returns to vanilla.
- Saved choices are read per feature, so one broken feature cannot block the settings of the others.
- When the game build is not the audited one, the version line in the log says that only timing and trace hooks run.
- The 30-second summaries no longer print camera lines in a game without HART Free Camera.
- The option label says coverage needs HART Free Camera.
- Packaging reads the version from the project file, refuses a mismatch with the source and ships this changelog.
- New offline check: `tools/DetailCheck --vanilla` runs the installers for CP's main Harmony owner with no other mod loaded, on the audited build and on another build. `--button-captions` covers the separate caption hook.

Release defaults approved 23 October: all behavior features and experiments are on. Logging and trace tools are off. Existing stored choices and all audited-build/dependency/conflict guards remain in force.

## Earlier versions

0.1.0 to 0.4.4 were local test builds for the HART series pack. 0.4.2 is the one installed on the series PC. 0.4.3 added the Hyperreal lamp query and 0.4.4 took over Bakery Help from Hard Mode Patch; neither was installed. The README and `docs/reviews/` hold their notes.
