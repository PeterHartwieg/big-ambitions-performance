# City Performance: Workshop upload

Fields for the game's Mod Creator (Main menu > Mods > Mod Creator). This folder is not part of the package, except `preview.png`. City Performance 0.6.0 is published on the Steam Workshop (item 3825351532). The description below is the one uploaded with 0.6.0, kept as it appears on the Workshop page; edit it here first if a later release changes it.

## Fields

**Mod folder:** `CityPerformance`. Unzip `build/CityPerformance-0.8.0.zip` into `ModsLocal` on the PC that uploads; the Mod Creator lists the folders in `ModsLocal`.

**Title:** `City Performance`

**Target build:** `3682`, the game build the mod is compiled against. The behavior features follow the game version gate (game version `Big Ambitions (Build 3682)` plus the OS), not a file hash; see the README.

**Version:** `0.8.0`. Package: `build/CityPerformance/`; archive: `build/CityPerformance-0.8.0.zip`; file hashes: `build/CityPerformance.sha256`.

**Thumbnail:** `workshop/preview.png`, the only image in the package root. Approved artwork; the build script copies it automatically. Gallery cards stay outside the runtime package.

**Bug reports:** use the Workshop comments or discussion for the relevant item; no Discord invitation is configured here.

**Donations:** the PayPal hosted button `Q8KVURCRBFLQN` covers all of Peter's Big Ambitions projects, so the description reuses it.

**Licence:** open. The repo has no licence file. Driven Rides uses MIT for code. The package ships Harmony's own licence in `Dependencies/`.

**Description** (Steam formatting):

```
[b]Disclaimer:[/b] For some of its optimizations, such as background saving, City Performance goes deep into the game's save file logic. That comes with a risk, so we strongly recommend keeping a backup of your save files.

City Performance is a performance and diagnostics mod for Big Ambitions. It reduces slowdowns and stutters, especially at midnight and when saving in large cities with many businesses. Every feature can be switched on or off on its own under Settings > Mods > City Performance. The performance features start on, and logging and trace tools start off. Your saved choices are kept.

[h2]Saving and portraits[/h2]
[list]
[*][b]Background autosaves[/b] (on): recovery and midnight autosaves are written in the background, so the game has less to do while you play. The first autosave in each loaded city is still saved the normal way and checked against the game's own save; later autosaves use the background writer only if that check matches exactly. When City Performance compresses the save itself, it uses a faster compression setting. Manual and quick saves always use the game's own save. The previous autosave is kept next to the new one as a .cityperformance-previous file, for recovery.
[*][b]Portrait cache[/b] (on): character portraits are kept by appearance and age, so an unchanged portrait is not drawn again when saving, and portrait files for a save are written in the background. This also fixes the game's portrait texture leak during saves.
[*][b]Business logos on the Mac[/b] (on): when the game draws a business logo, it skips a graphics step the Mac cannot do and uses the game's own fallback right away. The logos look the same, and Player.log no longer fills with error lines about that step.
[/list]

[h2]Midnight[/h2]
[list]
[*][b]Midnight calculations and Topbar money[/b] (on): the end-of-day financial summary gathers each business's expenses in one pass instead of scanning every transaction once per business. The Topbar money animations during the midnight wage and business runs are combined into one gain and one loss. Ad logo checks are remembered, and product market demand and weekly export lookups are faster.
[*][b]Batch midnight asset cleanups[/b] (on): the game's midnight memory cleanup runs less often, behind a loading screen where possible. [b]Maximum cleanup wait[/b] sets how long a cleanup can wait: 5 minutes by default, from 1 to 10 minutes.
[/list]

[h2]Staffing, schedules and alerts[/h2]
[list]
[*][b]Staffing, schedules and business alerts[/b] (on): shift, alert, HR plan and vehicle lookups avoid repeated searches, the business alerts list is sorted more efficiently, and the schedule auto-fill worker runs at a lower priority so it takes less time from the game.
[/list]

[h2]Sleeping and lights[/h2]
[list]
[*][b]Smooth sleeping and hourly building lights[/b] (on): the time skip while sleeping is spread evenly over frames. During normal play, the hourly light updates of distant buildings are spread over the following frames.
[/list]

[h2]City and streets[/h2]
[list]
[*][b]Smooth pedestrian refills[/b] (on): spreads a pedestrian refill over a few frames.
[*][b]Share stationary-zone spawn budget[/b] (on): limits how many street performers and standing characters appear in one frame.
[*][b]Distance-based tree detail[/b] (on): lets distant trees use their lighter model while keeping them visible.
[/list]

[h2]Diagnostics[/h2]
[list]
[*][b]Performance summaries[/b] (off): writes a frame-time summary to Player.log every 30 seconds of city play. Useful for comparing settings or finding the cause of a problem.
[*][b]Record per-frame hitch trace[/b] (off): keeps recent frames and the session's worst hitches in memory.
[*][b]Automatically save trace[/b] (off): saves the recorded trace when you leave the city or quit normally.
[*][b]Extra diagnostics[/b] (off): adds more timing and memory measurements; needs trace recording.
[*][b]Export current trace[/b] (button): saves the current trace as CSV files on request.
[/list]
Traces go to the CityPerformanceTraces folder next to Player.log, in %USERPROFILE%\AppData\LocalLow\Hovgaard Games\Big Ambitions.

[h2]Features for other mods[/h2]
You need no other mods. These parts start only when the matching mod is loaded, in a version this release was checked against:
[list]
[*][b]Bakery - V1.2[/b]: the Help menu finds its pages without searching the whole scene.
[*][b]POLYMODS HYPERREAL[/b]: its street-lamp search skips sorting the results.
[*][b]HART Free Camera[/b]: the city fills in around the recording camera, and you can listen from it. [b]Cinematic view distance[/b] (150% by default, from 100% to 200%) sets how far the city fills in.
[/list]

[h2]Compatibility[/h2]
[list]
[*][b]Windows and Mac:[/b] City Performance checks your operating system and the game version. Game versions that passed an in-game test on both Windows and Mac, such as the current Build 3682, get the performance features on both. On any other version, including the next game update until it has been tested, those features stay off; timing and trace tools remain available.
[*][b]Persistent City and Food Trucks:[/b] background autosaves, midnight optimization, staffing, alerts and smooth sleep work alongside both mods. With Persistent City, pedestrian refills are handled by Persistent City.
[*][b]Real Life Overhaul:[/b] while Real Life Overhaul is holding district records for a save, that save uses the game's own save writer instead of a background save.
[*]If another mod changes the same game code in a way City Performance has not checked, that part steps aside and the game keeps its original behavior.
[/list]

[h2]Good to know[/h2]
[list]
[*]If something misbehaves, turn on Performance summaries, then disable features one by one and repeat the same route or action to find the best setup for your city.
[*]The mod adds nothing to your save. If you unsubscribe, your saves load without it.
[/list]

[h2]Bug reports[/h2]
Post bugs in this item's Workshop comments or discussions, one post per problem. Include the mod version, the game build, your other mods and what happened. The City Performance lines in Player.log help most, especially the "Game gate" line, which shows your operating system, the game version and whether the performance features are on.

[h2]Support[/h2]
The mod is free and stays free. If you'd like to say thanks, you can [url=https://www.paypal.com/donate/?hosted_button_id=Q8KVURCRBFLQN]support my Big Ambitions projects via PayPal[/url].
```

**Change log** (current release), also in `workshop/CHANGENOTE-0.8.0.txt`:

```
[h2]City Performance 0.8.0[/h2]
[b]This update reduces how many items the game looks through during hourly business updates, stock counts and restocking.[/b]
[list]
[*][b]Building item index.[/b] Nine game methods used to go through every item in a building to find a few shelves, containers or workstations. They now go through only the items they use, in the same order. The game's own rules still decide what happens to each item.
[*][b]New option.[/b] Find "Skip irrelevant items in hourly business and stock checks" under Settings > Mods > City Performance. It is on by default. Turning it off brings back the game's full search at once.
[*][b]Other mods.[/b] If another mod has a conflicting patch on one of the nine methods, only that method goes back to the game's own search. Persistent City's shelf refill patch works alongside the index. The index stays off in multiplayer.
[/list]
[i]This version passed offline checks against the game's code, but it has not been tested in the game yet. An in-game test is planned after 29 December 2026. Please keep a backup of your saves. If something misbehaves, turn the new option off first and report it in the comments.[/i]
```
