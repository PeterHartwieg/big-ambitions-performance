# Foreign-patch guards in City Performance 0.6.0

Date: 16 December 2026. Branch: `harness/cp-060-version-gate` (PR #13). Scope: every CP guard that steps aside when another mod has a Harmony patch on the methods it changes, plus the post-midnight NRE and the corrupted background after reload seen in the `cp-060-version-gate-rig` run (`$HOME/Coding_Projects/.agent-logs/cp-060-version-gate-rig.md`).

This is an offline source and IL review. Nothing here was run in Unity. The rig still has to confirm each decision from the new log lines.

## What changed

Before this change most guards refused on any foreign owner, and AUTOSAVE accepted Food Trucks and Persistent City only at one exact file SHA-256. The rig run showed the cost. The rig's Food Trucks build (`7771637d…`) and the current Workshop build (`90b90d80…`, item 3822355169) both carry version 0.10.12 with the same patches as the audited build. AUTOSAVE still refused them, and midnight, alerts, staffing, smooth sleep and cinematic traffic all stood down at city start without saying which owner tripped them.

Now every guard goes through `ForeignPatches.Conflict`/`Decide` (`src/ForeignPatches.cs`), which applies `ForeignPatchPolicy` from `src/ForeignPatchCore.cs`:

- Foreign hooks on the guard's watched methods are grouped by Harmony owner id and patch assembly name.
- A group is accepted only when its set of (target method, patch method, patch kind) equals an `AcceptedHookSet` in `ForeignPatchCatalog.All` for that guard exactly. A set may also carry rig-only hooks; the set plus those hooks is accepted only while the `AgentTestRuntime` assembly is loaded. A set with no required hooks is a rig-only owner.
- Anything else refuses the guard: an unknown owner or assembly, an extra or missing hook, a changed patch kind, a duplicate, a transpiler or inner patch that is not in the set, a null method, or unreadable Harmony data.
- There is no hash check. A mod update that keeps the same hooks keeps composing. One that changes them refuses until someone audits the new set.

Every decision logs one summary line and one line per foreign hook, once per distinct decision per guard:

```
Foreign patches [AUTOSAVE]: compose; accepted: foodtrucks.mod (FoodTrucks 0.10.12.0) CP calls …; agent rig runtime absent.
Foreign patch [AUTOSAVE]: target=SaveGameSerializationHelper.SerializeBinaryData owner=foodtrucks.mod asm=FoodTrucks 0.10.12.0 method=FoodTrucks.SaveGuard.SerializePrefix kind=prefix -> accepted (CP calls …)
```

The refusal reason names the difference, for example `hook set differs from the audited set; unexpected …; missing …` or `rig-only hooks present without the agent rig runtime`.

Midnight optimization used to skip install entirely when any of its four groups had a foreign patch. It now installs, and each group (financial, moneyUi, adLogo, market) is switched on or off by its own decision at install and at each city start. A Food Trucks patch on the wage run no longer turns off the market index.

Bakery Help, Hyperreal lamp discovery and the Odin formatter check keep their own rules, which refuse every foreign patch on purpose (legacy HMP conflict refusal and shared generic code). Their disable reason now names each patch in the same format. No decision changed there.

## How owners were identified

A throwaway Mono.Cecil scanner, kept outside the repo, listed every `Harmony.Patch`/`PatchAll` target and patch method in the rig's ModsLocal DLLs and in the Workshop `FoodTrucks.dll`. I then decompiled the patch methods with ilspycmd and read them against the game's methods. The rig install was only read.

Mods with no Harmony use at all: RetailCapacityUpgrades, DynamicRivals, AlcwareSeasons, InternetCafe, Bakery, PolyModsHyperreal, CameraTools, BigCopilotLink, CampaignObjectives, HARTFreeCamera, AgentOverlay.

Owners with patches, but none on any CP-watched method:

- HART Mod Pack: `TasksUI.GetTodoDescription`, `EstimatedWeeklyIncomeHelper.GetEstimatedWeeklyIncome`.
- HART Rival Balance: `GetEstimatedWeeklyIncome` and rival helpers.
- Roadster (`roadster.mod`): dealer stock methods on `Buildings.VehicleContractSettings`.
- Real Life Overhaul: patches only through Going Public's Harmony (owner `reallifeoverhaul.sharedcity`), only when that multiplayer mod is present. AUTOSAVE already refuses multiplayer.
- AgentRigInput: transpilers on CharacterZoom, CharacterEditorScene and CityMapCam.
- Other agent-rig owners (`agent-rig.gate`, `agent-rig.modwork`, probe-checkpoint, vendor-hold, shop-log, new-game-start, unrentable-fixture-load) have no entry and refuse if they ever land on a watched method. `agent-rig.gate` in particular has a bool hold prefix that can skip originals.

Third-party mods outside the modpack have no entries and stay refused.

## Harmony prefix rules used below

From Harmony 2.4.2 `MethodCreator.AddPrefixes`: once a prefix sets `runOriginal` to false, later prefixes are skipped only if they "affect the original", which means they return bool or take an out, ref or reference-type injected argument. `__instance`, `__originalMethod` and `__state` do not count. A void prefix that takes nothing else always runs. Postfixes and finalizers always run. Ordering is priority, then registration order.

## Guards

### Midnight financial (`FinancialSummaryHelper.CreateFinancialSummary`)

Food Trucks: postfix `FoodTrucks.StreetFoodBooks.DaySummary`. It adds the day's street-food profit to `__result.totalProfit` after the summary is built. CP indexes the day's transactions by address before the per-business statements and replaces `CreateBusinessIncomeStatement` with the same totals and the same `stolenItemsCost` reset as vanilla. The postfix sees the finished summary either way. **Accept.**

### Midnight money UI (`EmployeeHelper.PayDailyWages`, `BusinessHelper.RunDaily`)

Food Trucks: prefixes `FoodTrucks.Patches.CloseCrewDay` (calls `HireCrew.BeforePayroll`) and `FoodTrucks.Patches.SettleSalesTakings` (calls `CartSelling.SettleClosingDay`). Both are void with no arguments, so they run whatever order CP's prefix takes. They pay through `GameManager.ChangeMoneySafe`. CP only coalesces Topbar money animations during these calls; the money change itself, its events and sounds are untouched. Food Trucks' "already credited" check reads `Transactions.Last()`, which CP's front dequeue does not touch. **Accept.**

### Midnight adLogo and market

No foreign owner found on `AdManager.HasLogoKey` or `ProductMarketHelper.UpdateMarketDemands`. No entries; any foreign patch refuses that group.

### Alerts (`TasksUI.SortTodoTasks`, `UpdateTask`, `LateUpdate`, `CheckForCompletedTodoTasks`, HR plan lookup)

Food Trucks: prefix `VehicleTodos.CompletionCheckPrefix` and finalizer `CompletionCheckFinalizer` on `CheckForCompletedTodoTasks`. The prefix (void, `out __state`) takes the Food Trucks to-dos out of the list and the finalizer puts them back. Their task types sit above the game's enum range, so CP's `CategoryFor` returns All and `IsHandledTaskType` is false. While Food Trucks to-dos are in the list CP falls back to the full check. If Food Trucks' prefix runs first, CP sees a list without them. The prefix always runs (it does not affect the original), and the finalizer always runs. Safe in either order. **Accept.**

### Staffing (shift index brackets on schedule edits)

Food Trucks: prefix `VehicleSchedule.DayTogglePrefix` on `ScheduleDayButton.OnOpenToggleChange`. It is a bool prefix and may skip the original for a food truck's stand-in registration. CP's bracket is a void no-argument Begin, which still runs, plus a finalizer that always runs, so the bracket stays balanced and the index version is bumped. Food Trucks edits the stand-in registration's `openingHourSlots` and its own route state; CP's shift headers check `isOpen` and the shifts, so the rebuilt index reflects the edit. **Accept.**

Persistent City (`persistentcity.food-authority`): prefix `NativeFoodOwnership.ResetRegistration` on `BuildingRegistration.Reset`, priority 800. It drains simulator work and records the reset before the native Reset runs, with the schedule not yet changed. CP's bracket invalidates the index around the whole call. **Accept.**

### Smooth sleep and lights (`GameManager.RunMainGameTick`, `CityBuildingController.UpdateIndoorOutdoorLight`)

CP caps the tick step only while the time machine runs. Its clamp is a minimum, so it commutes with any other minimum.

- Food Trucks: `ServingWork.TickPrefix` uses `ServingTime.Advance`, which is `Math.Min(requested, floor(now)+1-now)`. `ServingWork.TickPostfix` reads the finished tick. `Patches.EnterGameTick`/`LeaveGameTick` (prefix, finalizer) are counters. **Accept.** The test bridge's `TestBridgeCommands.ClampTickPrefix` (priority 800) is also a minimum; accepted as a rig-only hook.
- Persistent City `hart.persistentcity.cityclock.v1`: `NativeCityClock.TickPrefix` (priority 801) scales the step only on an ordinary tick, which means the time machine is off. `AccountingPrefix` (priority 0) only lowers or zeroes the step. Both sets seen in the wild are accepted: both prefixes, or the armed accounting prefix alone. **Accept.**
- Persistent City `hart.persistentcity.clockobserver.v1`: postfix `NativeTravelPace.ObserveTickPostfix`, observes only when the time machine is off. **Accept.**
- Persistent City `persistentcity.food-authority`: postfix `NativeFoodOwnership.AfterNativeTick`, reads the finished hourly boundary. **Accept.**
- Driven Rides: prefix `DrivenRides.Patches.TickPrefix` scales the step during a ride only when the time machine is off, and its turn tests zero the step only when the time machine is off. **Accept.**

No CP priority change was needed. The lights queue depends on CP's own in-main-tick flag set by the tick hook, so the feature cannot be split into a tick part and a lights part; it stands down as one.

### Cinematic traffic (`TrafficManager.FixedUpdate` and the density, visibility and update hooks)

Driven Rides: prefix `TrafficFixedPrefix`, postfix `TrafficFixedPostfix`, and when parking hold is on, prefix `ParkingTrafficPrefix` and finalizer `ParkingTrafficFinalizer`. These steer the player's car (`SteerArcs`, `TurnAboutMiddle`) and hold parked traffic (`ParkingTraffic.Frame`, `SetVehicleIgnored`). None of them read or swap `activeCameras`, the camera positions, the grid or density, which are what CP replaces. Both sets are accepted. **Accept.**

### Cinematic world, decals, population, audio zones; tree detail; stationary scheduling; midnight cleanup; pedestrian refill

No foreign owner found on their watched methods in the rig set. No entries; any foreign patch refuses, now with a log line naming it.

### Portrait cache (`PortraitGenerator.Create`)

`agent-rig.save-campaign` (AgentRigOps): prefix `SaveWorld.PhasePrefix(__originalMethod)` and finalizer `SaveWorld.PhaseFinalizer`, both timing only. The prefix takes only `__originalMethod`, so it runs even when CP's bool prefix serves a cached portrait and skips the original. The finalizer always runs. **Accept, rig-only.** This was the "Portrait cache disabled: foreign patch detected" line in the rig run.

### AUTOSAVE (save, serialize, compress, load and policy methods)

The guarded methods are `SaveGameManager.Save`, `SerializeSaveGame`, `CompressSaveGame`, `JoinSaveGameThreads`, the `SavingGameInProgress` getter, `Load`, `LoadAsync`, `CreateSaveSnapshot`, `SaveGameSerializationHelper.SerializeBinaryData`, `CompressBinaryData`, `DeserializeBinaryData`, `DeserializeBinaryDataAsync`, and `SaveGameSerializationPolicy.ShouldSerializeMember`.

- Food Trucks: prefix `SaveGuard.SerializePrefix`, prefix `VehicleTodos.SerializePrefix`, finalizer `VehicleTodos.SerializeFinalizer`, all on `SerializeBinaryData`. CP's capture replaces that call site, so CP calls these three itself around the snapshot capture: the guard, then the to-do strip, then the restore with the same state object, also on failure. The source is unchanged since the original audit. Signatures are still checked when binding, and the VehicleTodos pair must be complete with matching state types. **Accept.**
- Food Trucks test bridge: finalizers `TestBridgeCommands.SerializeFinalizer` (on `SerializeBinaryData`) and `CompressFinalizer` (on `CompressBinaryData`). They only record save results for the bridge, and CP calls them from its worker. They are installed only with the `-foodtrucks-test` command-line flag, in the Workshop build too. **Accept, rig-only.**
- Persistent City `persistentcity.save-handoff`: prefix `NativeSaveHandOff.SavePrefix` and postfix `SavePostfix` on `Save` (they stay native), and prefix `CompressPrefix` on `CompressBinaryData`, which CP invokes on its worker to splice Persistent City's population payload. All three must be present. **Accept.**
- `agent-rig.save-campaign` (AgentRigOps): 14 timing hooks on Save, SerializeSaveGame, CompressSaveGame, DeserializeBinaryData, Load, LoadAsync and DeserializeBinaryDataAsync. They swallow their own errors and change no argument or result. `SavePrefix(object __0, string __1)` counts as affecting the original, but CP's own `Begin` prefix is void, so ordering does not matter. **Accept, rig-only.** Note for rig ops: CP background saves rewrite the `SerializeSaveGame` and `CompressSaveGame` call sites, so the rig's phase timings and its serialize/compress hold points are not reached during a CP background save. Ops that depend on those holds need CP AUTOSAVE off.

Background autosave remains gated on the snapshot shape checks, the Odin formatter check and the multiplayer check, unchanged.

## Post-midnight NRE in `GetEstimatedWeeklyIncome_Patch2`

Observed three times after the day 3 00:05 arrival:

```
NullReferenceException
  at (wrapper dynamic-method) …EstimatedWeeklyIncomeHelper.GetEstimatedWeeklyIncome_Patch2(BuildingRegistration,BusinessLayoutSet,int)
  at Helpers.CompetitionHelper.UpdateDailyValuation (BuildingRegistration, int)
  at Helpers.CompetitionHelper.ProcessPendingDailyValuationUpdates ()
  at GameManager.Update ()
```

Conclusion: not caused by CP, on the evidence available. CP does not patch any method in this path.

- Path: the daily competition update queues registrations that have a `businessOwnerRivalId`. `ProcessPendingDailyValuationUpdates` handles 10 per frame and calls `GetEstimatedWeeklyIncome(registration, null, day)`.
- `_Patch2` is MonoMod's wrapper name for the second patched version. Its two owners are HART Rival Balance (`EnterEstimate`/`LeaveEstimate`) and HART Mod Pack (RentRebalance `EstimatePrefix`/finalizer). Their prefixes would appear as their own frames, so the throw is in the copied vanilla body.
- In the vanilla body, `BuildingHelper.GetBuilding(registration.Address)` returns null when `BuildingCached` is null, meaning the street name or number is not in `AllBuildingDictionary`. The next step, `new BuildingSizeInfo(building)` or the `GetBuildingDailyMarketRent` call, dereferences it. Small callees like that constructor can be inlined into the wrapper frame.
- So a rival-owned registration has no building. The likely source is mod-added buildings whose asset bundles are missing on the Mac rig. The same Player.log shows Bakery and PolyModsHyperreal bundles not found and "Couldn't find AI business logo" lines. DynamicRivals' rival rebuild is a second candidate.
- CP never creates, relinks or removes registrations or buildings. Its market index only adds `ProductMarketEntries` inside `UpdateMarketDemands`, as vanilla does.

No CP fix applied. Rig A/B: load the same day 2 save with the same mods, cross midnight once with the version gate forced and once with it off (no marker), and compare the count of this NRE. If it appears in both, optionally repeat without Bakery and Hyperreal, or with their bundles present.

## Corrupted background after reload

The reload frame shows the HUD and the CampaignObjectives Campaigns dialog over noise. Conclusion: not shown to be CP-caused.

- The reload was a cold restart, so no CP state carried over from the earlier session.
- The rig took the frame through its `render_texture` fallback (`ops_view_capture_background`, batch mode) at frame 3693, 8 frames after load finished at 3685, with the modal open. The HUD capture at frame 3704 was clean. The noise looks like uninitialized Metal render-texture memory read before the first full scene render.
- CP candidates checked: the portrait cache renders only through `PortraitGenerator`'s own camera and the game-owned `_cachedRenderTexture`, and sets `targetTexture = null` after `Render`. The lights queue is cleared at city start and exit. Midnight cleanup only defers vanilla `UnloadUnusedAssets`. Cinematic world only raises the far clip; decals change projector distance; tree detail changes LOD selection. None of these write to the main camera's target or the capture texture.

No CP fix applied. Rig A/B: cold reload the same save with the gate forced and with it off. Capture at +8 and +300 frames after load, with and without the Campaigns dialog, using the same capture path. If only the forced run shows noise, turn off the portrait cache alone and repeat.

## Tests

`tests/OptimizationChecks.cs` `CheckForeignPatchPolicy` covers: exact sets compose for Food Trucks and Persistent City, with any assembly version; an extra, missing, re-kinded, transpiler, duplicate or retargeted hook refuses; an unknown owner, or an audited owner from another assembly, refuses; one refused owner refuses the guard and both owners are reported; every hook gets a log line; a set audited on one guard refuses on another; the rig save profiler and the Food Trucks bridge hooks refuse without the rig runtime and compose with it; the alternative city clock sets; and a guard with no entries refuses every owner. The SHA-256 checks were removed with the hash allowlist. The complete-group checks remain.

Offline only: `tests/Tests.csproj` 498 checks and `tools/release-checks.sh` pass on this branch. The rig has not yet run this code.
