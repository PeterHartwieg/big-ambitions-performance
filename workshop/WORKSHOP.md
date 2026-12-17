# City Performance: Workshop upload

Paste-ready fields for the game's Mod Creator (Main menu > Mods > Mod Creator). This folder is not part of the package, except `preview.png`. Nothing here has been uploaded. Read `docs/release-readiness-0.5.0.md` first: the in-game checks listed there come before the upload.

## Fields

**Mod folder:** `CityPerformance`. Unzip `build/CityPerformance-0.6.0.zip` into `ModsLocal` on the PC that uploads; the Mod Creator lists the folders in `ModsLocal`.

**Title:** `City Performance`

**Target build:** `3682`, the game build the mod is compiled against. The behavior features follow the game version gate (game version `Big Ambitions (Build 3682)` plus the OS), not a file hash; see the README.

**Version:** `0.6.0`. Package: `build/CityPerformance/`; archive: `build/CityPerformance-0.6.0.zip`; file hashes: `build/CityPerformance.sha256`.

**Thumbnail:** `workshop/preview.png`, the only image in the package root. Approved artwork; the build script copies it automatically. Gallery cards stay outside the runtime package.

**Bug reports:** use the Workshop comments or discussion for the relevant item; no Discord invitation is configured here.

**Donations:** the PayPal hosted button `Q8KVURCRBFLQN` covers all of Peter's Big Ambitions projects, so the description reuses it.

**Licence:** open. The repo has no licence file. Driven Rides uses MIT for code. The package ships Harmony's own licence in `Dependencies/`.

**Description** (Steam formatting):

```
Experimental performance tools and diagnostics for Big Ambitions. All behavior features and experiments start enabled. Logging and trace tools start disabled. Existing saved choices are preserved. The mod never promises a frame-rate gain; it gives you the switches and the measurements to find out on your own city.

[h2]Works on its own[/h2]
You need no other mods. Parts made for other mods start only when those mods are loaded, in the exact versions this release was checked against:
[list]
[*][b]Bakery - V1.2[/b]: the Help menu finds its pages without searching the whole scene.
[*][b]POLYMODS HYPERREAL[/b]: its street-lamp search skips sorting the results.
[*][b]HART Free Camera[/b]: the city fills in around the recording camera, and you can listen from it.
[/list]
If one of those mods updates, that part steps aside and the mod keeps the original behavior until City Performance is updated too.

[h2]Game version[/h2]
City Performance checks your operating system and the game version before it changes anything in the game. Game versions that passed an in-game test on both Windows and Mac get the behavior features on both. On any other version, including the next game update until it has been tested, the game behavior hooks stay off. Timing and trace tools remain available when enabled, and the Hyperreal query can still run. Status and failure lines remain in Player.log even while recurring logging is off.

[h2]Options[/h2]
Under Settings > Mods > City Performance:
[list]
[*][b]Performance summaries[/b] (off): a frame-time summary in Player.log every 30 seconds.
[*][b]Smooth pedestrian refills[/b] (on): spreads a pedestrian refill over a few frames.
[*][b]Share stationary-zone spawn budget[/b] (on): limits how many street performers and standing characters appear in one frame.
[*][b]Distance-based tree detail[/b] (on): lets distant trees use their lighter mesh while keeping them visible.
[*][b]Batch midnight asset cleanups[/b] (on): runs the game's midnight memory cleanup less often, behind a loading screen where possible.
[*][b]Background autosaves[/b] (on): writes autosaves on a background thread after checking the first one byte for byte against the game's own save.
[*][b]Portrait cache[/b] (on): keeps rendered character portraits by appearance, writes save portraits on a background thread and fixes the game's portrait texture leak during saves.
[*][b]Midnight calculations and Topbar money batching[/b] (on): builds the end-of-day financial summary in one pass and combines the Topbar money animations of the midnight wage and business runs.
[*][b]Staffing, schedules and business alerts[/b] (on): faster shift, alert and HR plan lookups, and a lower-priority schedule auto-fill worker.
[*][b]Smooth sleeping and hourly building lights[/b] (on): paces the sleep time skip per frame and spreads distant buildings' hourly light updates over later frames.
[*][b]Bakery Help and Hyperreal lamp search[/b] (on): only with those mods loaded.
[*][b]Camera-aware world coverage[/b] and [b]Listen from the second camera[/b] (on): only with HART Free Camera loaded.
[*][b]Trace recording and export[/b] (off): records recent frames and the worst hitches and saves them as CSV files.
[/list]

[h2]Good to know[/h2]
[list]
[*]These are experiments. If problems occur, enable Performance summaries (logging), then disable features one by one and repeat the same route or action to find the best setup for your city.
[*]Background autosaves are the riskiest option. Keep a manual save. The mod keeps the previous autosave next to the new one as a .cityperformance-previous file.
[*]If another mod hooks the same game code, that part of City Performance steps aside instead of fighting it.
[*]Traces go to the CityPerformanceTraces folder next to Player.log, in %USERPROFILE%\AppData\LocalLow\Hovgaard Games\Big Ambitions.
[*]The mod adds nothing to your save. Unsubscribe and your saves load without it.
[/list]

[h2]Bug reports[/h2]
Post bugs in this item's Workshop comments or discussions, one post per problem. Include the mod version, the game build, your other mods and what happened. The City Performance lines in Player.log help most, especially the "Game gate" line, which shows your operating system, the game version and whether the behavior features are on.

[h2]Support[/h2]
The mod is free and stays free. If you'd like to say thanks, you can [url=https://www.paypal.com/donate/?hosted_button_id=Q8KVURCRBFLQN]support my Big Ambitions projects via PayPal[/url].
```

**Change log** (current release), also in `workshop/CHANGENOTE-0.6.0.txt`:

```
[h2]City Performance 0.6.0[/h2]
[b]The focus of this update is less work at midnight and when saving, especially in large saves with many businesses.[/b]
[list]
[*][b]Midnight.[/b] The end-of-day financial summary no longer scans every transaction once per business. Expenses are gathered in one pass. Topbar money animations during the midnight wage and business runs are combined into one gain and one loss; the game's own money events still fire. Ad logo checks are remembered, and product market demand and weekly export lookups use an index instead of repeated scans.
[*][b]Saving.[/b] Background autosaves and midnight saves now use a faster compression setting when City Performance compresses the save itself (not when Persistent City handles compression), and a larger capture time limit before falling back to the game's own save. Character portraits are cached by appearance and age, so an unchanged portrait is not rendered again, and the portrait files written for a save go out on a background thread. This also fixes the portrait texture leak during saves. Manual and quick saves still use the game's own save writer.
[*][b]Four new options[/b] under Settings > Mods > City Performance, all on by default: portrait cache, midnight calculations and Topbar money batching, staffing/schedules/business alerts, and smooth sleeping with deferred hourly building lights. Like the other behavior features, they run on game versions proven on both Windows and Mac.
[/list]
[b]Also in this update[/b]
[list]
[*][b]Staffing and alerts.[/b] Shift lookups, the business alerts list sort and HR plan lookups avoid repeated scans, and the schedule auto-fill worker runs at lower priority.
[*][b]Sleeping and lights.[/b] The sleep time skip is paced per frame, and during normal play (not during an active sleep or time skip) hourly light updates for distant buildings are spread over the following frames. Turning the option off applies any that are still waiting.
[*][b]Persistent City and Food Trucks.[/b] Background autosaves, midnight optimization, staffing, alerts and smooth sleep now work alongside both mods. CP checks which methods each mod hooks, not its file hash, so a Food Trucks update with the same hooks keeps working. The log names every other mod's patch a feature saw and whether it was accepted. Pedestrian refill hands over to Persistent City whichever mod loads first.
[*][b]Real Life Overhaul 1.0.5.[/b] While RLO's district save holds records, that save uses the game's own save writer instead of a background save.
[*][b]Windows and Mac.[/b] City Performance now checks the operating system and the game version instead of a single build file. Game versions that passed an in-game test on both Windows and Mac get the behavior features on both.
[*][b]Business logos on the Mac.[/b] A new option, on by default, skips a GPU readback the Mac cannot do when the game draws a business logo and uses the game's own fallback directly. The logos look the same, and Player.log no longer fills with "B8G8R8A8_SRGB doesn't support ReadPixels" errors, three per new logo.
[/list]
[i]This version was checked in game on a large save on both Windows and Mac, in a minimal setup and with the HART mod pack. If something misbehaves, turn on Performance summaries and disable features one by one. Each new option can be switched off on its own.[/i]
```
