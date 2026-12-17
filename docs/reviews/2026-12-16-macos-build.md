# macOS game build: City Performance hook audit
Verdict: NOT EQUIVALENT

16 December 2026, against City Performance 0.6.0 as built from `main` at fa3d864. The Mac game runs the same game code as Windows build 3682 apart from a few platform branches. One of those branches is in a type City Performance (CP) touches: `Character.Customization.PortraitGenerator`, which the portrait cache reads by field name and whose `Create` it replaces with its own render path. Every other patched method, transpiler anchor, touched type and serialized save field is identical. Under this audit's rule (any difference in a touched type counts) the Mac build is not equivalent, so this change only records the audit. `GameBuild.Audited`, the save-dependency pins, code, tests and docs are unchanged, and CP's vanilla behavior features and background autosaves stay off on the Mac.

Inputs, read-only scratch copies on this Mac (nothing in the game install, the rig install or any save was touched):

| Folder | `BigAmbitions.dll` SHA-256 |
|---|---|
| Windows 3682 reference set (`refs-0.5.1-src`, the audited baseline) | `9427561b81aaab2ada09c22a3c98dd9a4017a65225b389513885bf336852e911` |
| Mac Steam game, buildid 25482473 (`managed-mac-game`) | `a06699c98b9a22775c763d0818fec23fd2842592ac3bab125a386bcf4c17951e` |
| Mac agent rig, patched copy of the Mac game (`managed-mac-rig`) | `9735f9c07cbb29e2d4f9ff791ea63aeeac63c30242d1dca0e5d9636e83e35f10` |

## The difference

`PortraitGenerator` (BigAmbitions.dll) has the same fields, methods and signatures on both platforms. Two things differ:

- The constant `ReadbackFormat` is `5` (`TextureFormat.ARGB32`) on Windows and `4` (`TextureFormat.RGBA32`) on the Mac.
- `CaptureScreenRenderAsync(Action<Texture2D>)` has 59 instructions on Windows and 71 on the Mac:

```
Windows 3682                                          Mac
newobj RenderTexture::.ctor(int,int,int)              ldc.i4.4                       // GraphicsFormat.R8G8B8A8_SRGB
                                                      newobj RenderTexture::.ctor(int,int,int,GraphicsFormat)
ldc.i4.5  newobj Texture2D::.ctor(int,int,            ldc.i4.4  newobj Texture2D::.ctor(int,int,
          TextureFormat,bool)   // ARGB32                       TextureFormat,bool)   // RGBA32
(camera render, setUp.SetActive(false): identical)
                                                      call SystemInfo::get_supportsAsyncGPUReadback()
                                                      brfalse -> error
                                                      ldfld _cachedRenderTexture; callvirt RenderTexture::get_graphicsFormat()
                                                      ldc.i4.s 9                     // FormatUsage.ReadPixels
                                                      call SystemInfo::IsFormatSupported(GraphicsFormat,FormatUsage)
                                                      brtrue -> readback
                                                      error: ldstr "PortraitGenerator cannot read back portraits on this device."
                                                             call Debug::LogError(object); ret
ldc.i4.0 ldc.i4.5 ... call AsyncGPUReadback::Request  readback: ldc.i4.0 ldc.i4.4 ... call AsyncGPUReadback::Request
  (Texture,int,TextureFormat,Action<...>)  // ARGB32    (Texture,int,TextureFormat,Action<...>)  // RGBA32
```

`PortraitGenerator.Create(CharacterData,string,Image,Action<Sprite>)`, the method CP patches, is identical, and so are the 11 fields `PortraitCache` binds by name (`_instance`, `portraitAppearanceSetter`, `portraitCamera`, `setUp`, `backgroundRenderer`, `defaultBackgroundTexture`, `widthPixels`, `heightPixels`, `_cachedRect`, `_cachedRenderTexture`, `_cachedScreenShot`), with the same types. But `PortraitCache.CreatePrefix` returns `false` on every handled call, so vanilla `Create -> GeneratePortrait -> CaptureScreenRenderAsync` does not run. Its replacement, `RenderAndCache` (`src/PortraitCache.cs`), reproduces the Windows body: `new RenderTexture(width, height, 24)`, `new Texture2D(width, height, TextureFormat.ARGB32, false)` and `AsyncGPUReadback.Request(rt, 0, TextureFormat.ARGB32, ...)`, with no `supportsAsyncGPUReadback`/`IsFormatSupported` check. On the Mac, CP would therefore run the Windows render format path in place of the Mac's own. I have not run either path on a Mac, and whether this matters is a decision for a human.

`SaveGameManager.Save` reaches `PortraitGenerator.Create` (the save portrait), as do several hourly and daily helpers, so the portrait cache is on the save path as well as the HUD path.

## Whole-assembly summary

145 DLLs are in both the Windows reference set and the Mac game folder. 6 are byte-identical. In 125 more, every method body is identical after operand-name normalization; only the files differ. The other 14:

| Assembly | Methods (Win / Mac) | Different | What differs |
|---|---|---|---|
| BigAmbitions | 24,067 / 24,067 | 2 bodies, 1 type | `PortraitGenerator` (above); `CrashFileChecker.GetCrashDirectory` (Windows crash folder vs `~/Library/Logs/DiagnosticReports`) |
| HGExtensions | 321 / 321 | 1 body | `FolderHelper.OpenFolder` (shell verb vs `open "<path>"`) |
| BigAmbitions.InputSystem | 236 / 233 | 1 body, 3 Windows-only P/Invokes | `InputActionHelper.GetCharacter` keyboard-layout lookup |
| UnityEngine.CoreModule | 11,383 / 11,379 | 9 bodies, 4 Windows-only, 3 types | `UnityEngine.Windows.Input` and `UnityEngine.Windows.WebCam.*` stubs |
| Unity.InputSystem | 5,406 / 5,426 | 4 bodies, 3 Windows-only, 23 Mac-only | XInput/Switch HID plugin registration |
| Unity.Addressables, Unity.ResourceManager, UnityEngine.UI, UIElementsModule, UnityWebRequestModule, GameCenterModule | | 1 body each (GameCenter: 84 Mac-only methods) | platform path, URI, display and Game Center branches |
| mscorlib, System, System.Core | | 154 / 29 / 40 bodies | Mono class library per platform (registry, time zones, file system) |

Of the 4,226 types and 24,067 methods in BigAmbitions.dll, nothing else differs: same names, signatures, fields, attributes and bodies. The Mac game is the same game version as 3682, compiled for another platform. That rests on the code; I have no Steam manifest mapping buildid 25482473 to 3682.

The Windows folder lacks `Facepunch.Steamworks.Posix` and the Mac folder lacks `Facepunch.Steamworks.Win64` and `UnityEngine.NVIDIAModule`, as expected. The Windows reference set is not a full Managed folder: 32 more DLLs present on the Mac (Newtonsoft.Json, Cinemachine, HBAO, System facades and others) have no Windows copy here. CP references none of them.

## Mac rig vs Mac game

The rig patch is the same one the 3682 rig audit describes (`docs/reviews/2026-11-07-agent-rig-3682.md`):

- BigAmbitions.dll: 24,065 of 24,067 bodies identical. `SaveGameManager.Save` gains `ldarg.0; ldc.i4 0; ceq; call AgentTests.Host::AllowSave(bool); brtrue <original first>; ldc.i4.0; ret`. The 243 instructions after it match the Mac game exactly, and the `finally` range moves by 7. `HGModLoader.TryInitializeModsForPlaySession` gains `Host::MarkSaveGuard()` and calls `Host::get_IsReady` in place of `SteamAPI::get_isRunningAndValid`. Types are identical; new references are `AgentTestRuntime` and `netstandard`.
- HGPlugins.dll: 10 `SteamAPI` bodies differ (offline Steam). BigAmbitions.ModsInternal.dll: `ModDiscoveryRegistry.ResetStaticState`, `SteamModLoadingService.GetSubscribedMods` and that type's shape. CP references none of these types.
- Added files: `AgentTestRuntime.dll`, `AgentRigOps.dll`, `AgentRigInput.dll`, `BridgeControl.dll`. Every other DLL is byte-identical to the Mac game.

Against the Mac game, every type CP references is identical on the rig, every BCL method CP calls is identical, and the only CP target that differs is `Save`. Applied to the rig's `Save`, CP's `Rewrite` changes the same four sites after the guard and leaves the guard intact, as on the Windows rig. The rig therefore inherits the Mac game's verdict.

## How I compared

Two throwaway tools outside the repo (`~/Coding_Projects/.agent-logs/cp-mac-audit/tool` and `dump`), not committed.

1. **IL comparison** (Mono.Cecil 0.11.6). A method compares equal only if its signature, method and impl attributes, custom attributes (constructor and raw blob), parameters, generic constraints, `maxstack`, `initlocals`, local types, exception handlers (kind, try/handler ranges as instruction indices, catch type) and every instruction match. Operands are resolved to full member names, branch targets to instruction indices, so token renumbering is not a difference. A type compares equal on attributes, base type, interfaces, generic parameters, fields (type, flags, constant, attributes), properties, events and method list. I ran this over every common DLL.
2. **Patched targets, from Harmony itself.** A .NET 10 harness loads CP 0.6.0 with only managed game contracts (no Unity), forces `Verified` on and runs the same installers as `PerformanceMod` and `tools/DetailCheck --vanilla`, plus option-button captions and the five timing hooks. It then lists every patched method and writes Harmony's original instructions and its current, post-transpiler instructions, operands normalized. Three features have their own digest gates that refuse the Mac files (below), so on the Mac folders the harness attached their targets under a separate Harmony owner: CP's real `BackgroundSaves.Rewrite` transpiler on `Save`, a no-op postfix on the rest. All three folders produced the same 79 targets. Original and post-transpiler IL match byte for byte between Windows and the Mac game for all 79.
3. **Everything else CP touches.** From the compiled CityPerformance.dll: 211 types, 266 methods and 135 fields outside the BCL, plus 303 members of those types named by a string literal (reflection). All 211 types have the same shape except `PortraitGenerator`. All 7,008 methods of those types have identical bodies except `CaptureScreenRenderAsync`.
4. **Reachability.** A static call graph (direct calls, compiler-generated nested methods; virtual dispatch not resolved) from 377 roots: the 79 targets, the 39 hourly/daily methods detailed diagnostics hooks, and every game method CP calls. Platform-differing methods reached: `CaptureScreenRenderAsync` (via `PortraitGenerator.Create`), `InputActionHelper.GetCharacter` and `AddressablesImpl.ResolveInternalId`. CP patches and references neither of the last two; they are platform branches deep inside vanilla input and asset loading.
5. **Save shape.** I built CP's own `SaveSnapshotSchema` over `GameInstance` using `GameSaveSnapshot.Fields` on each folder, without its digest check: 248 types and 791 fields, identical across all three folders, and no type was refused. OdinSerializer is method- and type-identical, so formatter selection has the same inputs and code.
6. **BCL calls.** CP calls 405 BCL methods directly. Three bodies differ between the Windows and Mac Mono libraries: `File.Exists`, `Directory.Exists` and `File.Move`, where Unix Mono passes a `ReadOnlySpan<char>` to `FileSystem.FileExists`. `File.Replace` and the other calls in `SaveFileCommit` have identical bodies, but their file-system callees are platform code. This is not game code; I list it because background autosaves commit files through these calls.

## Transpiler anchors and the save path

- `SaveGameManager.Save`: `Rewrite` finds its four sites exactly once on both builds (the `SerializeSaveGame` call, the `CompressSaveGame` ldftn, `File.WriteAllText(string,string)` and the `Thread.set_Priority` callvirt) and the rewritten 243-instruction bodies are identical. The `Begin`/`End` prefix/finalizer, `JoinSaveGameThreads`, `SavingGameInProgress`, `Load`/`LoadAsync` and the three `SaveGameSerializationHelper` gates target identical bodies. The nested `SaveGameThreadWrapper` (`SaveGame`, `Path`, `SaveAsJson`), `CompressionThreadWrapper` (`inputPath`, `outputPath`) and `_saveProcessesRunning` are identical.
- `GameManager.NewDay`: one `Resources.UnloadUnusedAssets()` call followed by `pop` on both; rewritten bodies identical.
- Bakery Help (not installed by the harness, Bakery absent): it rewrites `Resources.FindObjectsOfTypeAll(Type)` inside Bakery's own `TryApply` and prefixes the game's `HelpSystem.LoadCategories`. Both game-side members are identical.
- Hyperreal discovery: its anchors are `UnityEngine.Object` finders, `Resources.ConvertObjects` and `HDAdditionalLightData`. The CoreModule types and HDRP are identical, and CP already accepts the Mac CoreModule/HDRP digest pair there.

## Digest gates a Mac enablement would have to cover

Every pinned assembly has a different file on the Mac. I recomputed the digests (rig = game for all of these except BigAmbitions.dll):

| Gate | Assembly | Windows 3682 | Mac game |
|---|---|---|---|
| `GameBuild.Audited` | BigAmbitions | `9427561b…e911` (+ rig `095db579…28ed`) | `a06699c98b9a22775c763d0818fec23fd2842592ac3bab125a386bcf4c17951e` (rig `9735f9c07cbb29e2d4f9ff791ea63aeeac63c30242d1dca0e5d9636e83e35f10`) |
| `GameSaveSnapshot` | BigAmbitions.Items | `db07038215…` | `8d6b1ef122b30a75c81ad73fcc1fcd66c170996a052540660139b2859a78768f` |
| | DayNightCycle | `28a354809e…` | `5b4c3979c61408759c1b001118296a868fbe7c2b5a8047aaa173ba683002c4f4` |
| | HGExtensions | `fafddfadf7…` | `a9889dd6b45c0a6f42862402553a051c05dce8d332a0f6322f98a57a7cee8c26` |
| | BigAmbitions.InteriorDesigner | `04bab0df97…` | `59b1271002c39fae321ffbd010cda72b9605832ec849bcd536fc66cb1c213c67` |
| | BigAmbitions.Characters | `82864add2f…` | `39b727945cac306f3dcd26b3e13157c07b357395664bb1621e0b0c6ee1f72da7` |
| | BigAmbitions.Neighborhoods | `867cb792e3…` | `b80e1ae22be4a8b64af674b5f54d6342995f463ebb1997961100bc393bbe8c2e` |
| | UnityEngine.CoreModule | `5afc743d35…` | `ce064ee6dcc296f6108771ab9fe817828a7f3e1aa3af6ae95aea2dd0a2f087d2` |
| | OdinSerializer | `ba78fc5cd1…` | `8e3b3e42c072ebf4ef5e85f7623117d7e6d040d5befd310846315c0e801992ef` |
| `CinematicTraffic` | ExternalPlugins | `7d43e9d42d…` | `bda8813277bbd0d77ae4420780d529e7b3b787019d0b2271f5ecd69b4a122551` |
| `CinematicDecals` | Unity.RenderPipelines.HighDefinition.Runtime | `d0f8693039…` | `acedb057709b46696572e8a6874e97d8525c1b900db95be2f9d314257e512450` |
| `BakeryHelp` | UnityEngine.CoreModule, HGExtensions | Windows values | as above |

ExternalPlugins (639 types, 4,418 methods) and HDRP (1,139 types, 5,194 methods) are type- and method-identical. In the eight pinned `GameSaveSnapshot` dependencies, every type and method is identical except the `UnityEngine.Windows.*` types in CoreModule and `FolderHelper.OpenFolder` in HGExtensions. BigAmbitions.dll differs as described above. `HyperrealDiscovery.ReviewedPair` already lists the Mac CoreModule/HDRP pair.

## What happens next

Not decided here. Enabling the Mac needs a human call on the portrait cache, for example keeping it off on the Mac while the rest is enabled, or giving `RenderAndCache` the Mac formats and readback check. Either is a code change that would need its own review, the gate and pin changes above, and a rig test. With this audit alone, the Mac keeps what README.md describes for other builds: timing and trace hooks, the button-caption hook and, with Hyperreal loaded, faster lamp discovery.

None of this is runtime evidence. The comparisons ran offline in a .NET 10 process, not in the game's Mono runtime.

## Per-target table

All 79 methods CP patches with every feature enabled, from Harmony's patch list. On the Mac folders the `BackgroundSaves`, `CinematicTraffic` and `CinematicDecals` hooks were attached by the harness because those features' digest gates refuse the Mac files. "Identical" covers the original IL and, for `NewDay` and `Save`, the IL after CP's transpiler. The 39 methods detailed diagnostics times when the user turns it on (all `RunHourly`/`RunDaily` calls in `RunMainGameTick` and `NewDay`, and similar) were resolved the same way on both builds and have identical bodies.

| Target (assembly) | CP hook | Windows 3682 vs Mac game | Mac rig vs Mac game |
|---|---|---|---|
| `AdManager.HasLogoKey` (BigAmbitions) | prefix MidnightOptimization.AdHasLogoKeyPrefix | identical | identical |
| `AppearanceSetter.SetAppearance` (BigAmbitions) | prefix StaffingOptimization.SetAppearancePrefix finalizer StaffingOptimization.SetAppearanceFinalizer | identical | identical |
| `AudioListenerPositioner.GetAudioListenerPosition` (BigAmbitions) | prefix CinematicWorld.AudioPosition | identical | identical |
| `AudioListenerPositioner.LateUpdate` (BigAmbitions) | postfix CinematicWorld.AudioLate | identical | identical |
| `BigAmbitions.ModsInternal.ModOptionsButtonControl.Initialize` (BigAmbitions) | postfix (captions owner) OptionButtonCaptions.AfterInitialize | identical | identical |
| `BuildingRegistration.Reset` (BigAmbitions) | prefix StaffingOptimization.BeginScheduleMutation finalizer StaffingOptimization.EndScheduleMutation | identical | identical |
| `BuildingRegistration.ResetScheduleDays` (BigAmbitions) | prefix StaffingOptimization.BeginScheduleMutation finalizer StaffingOptimization.EndScheduleMutation | identical | identical |
| `Buildings.ClosestBuildingFromPlayer.TryGet` (BigAmbitions) | prefix FrameTrace.Begin finalizer FrameTrace.End | identical | identical |
| `Buildings.Office.Headquarters.HrManagerHelper.GetPlanFromId` (BigAmbitions) | prefix AlertOptimization.GetHrPlanPrefix | identical | identical |
| `Buildings.Schedule.ScheduleAutoFiller.ApplyResult` (BigAmbitions) | prefix StaffingOptimization.BeginScheduleMutation finalizer StaffingOptimization.EndScheduleMutation | identical | identical |
| `Buildings.Schedule.ScheduleAutoFiller.FillWithEmployees` (BigAmbitions) | prefix StaffingOptimization.AutoFillPrefix finalizer StaffingOptimization.AutoFillFinalizer | identical | identical |
| `Character.Customization.PortraitGenerator.Create` (BigAmbitions) | prefix PortraitCache.CreatePrefix | **differs**: body identical, declaring type and callee differ (see above) | identical |
| `CityBuildingController.UpdateIndoorOutdoorLight` (BigAmbitions) | prefix SmoothSleepAndLights.UpdateLightPrefix | identical | identical |
| `CityManager.IsOutsidePlayerRange` (BigAmbitions) | postfix CinematicPopulation.Range | identical | identical |
| `Culling.CullingGroupController.DispatchLod` (BigAmbitions) | prefix CinematicWorld.BeforeDispatch | identical | identical |
| `Culling.CullingGroupController.Dispose` (BigAmbitions) | prefix CinematicWorld.Disposed | identical | identical |
| `Culling.CullingGroupController.UnregisterCullable` (BigAmbitions) | postfix CinematicWorld.Unregistered | identical | identical |
| `Culling.CullingGroupController.Update` (BigAmbitions) | prefix FrameTrace.Begin prefix Timings.Begin finalizer FrameTrace.End finalizer Timings.End | identical | identical |
| `EmployeeStationController.OnBuildingRegistrationListener` (BigAmbitions) | prefix StaffingOptimization.StationRegListenerPrefix | identical | identical |
| `EmployeeStationController.UpdateEmployee` (BigAmbitions) | prefix StaffingOptimization.StationUpdateScopePrefix finalizer StaffingOptimization.StationUpdateScopeFinalizer | identical | identical |
| `Entities.EmployeeInstance.GetCurrentTask` (BigAmbitions) | prefix StaffingOptimization.GetCurrentTaskPrefix | identical | identical |
| `Entities.EmployeeInstance.GetWorkingHoursOnDay` (BigAmbitions) | prefix StaffingOptimization.GetHoursOnDayPrefix | identical | identical |
| `Entities.EmployeeInstance.GetWorkShiftAssignedInThisMoment` (BigAmbitions) | prefix StaffingOptimization.GetShiftNowPrefix | identical | identical |
| `Entities.EmployeeInstance.IsAssignedToAnyWorkShift` (BigAmbitions) | prefix StaffingOptimization.IsAssignedShiftPrefix | identical | identical |
| `Entities.PedestrianSpawnerForOutsideInteractableItems.SpawnPedestrians` (BigAmbitions) | prefix FrameTrace.Begin finalizer FrameTrace.End | identical | identical |
| `GameManager.NewDay` (BigAmbitions) | transpiler MidnightCleanup.Rewrite | identical, including the `Rewrite` output | identical |
| `GameManager.ReduceTransactionQueue` (BigAmbitions) | prefix MidnightOptimization.ReduceTxQueuePrefix | identical | identical |
| `GameManager.RunMainGameTick` (BigAmbitions) | prefix SmoothSleepAndLights.RunTickPrefix prefix FrameTrace.Begin prefix Timings.Begin finalizer SmoothSleepAndLights.RunTickFinalizer finalizer FrameTrace.End finalizer Timings.End | identical | identical |
| `GleyTrafficSystem.DensityManager.IsPositionOnScreen` (ExternalPlugins) | postfix CinematicTraffic.OnScreen | identical | identical |
| `GleyTrafficSystem.DensityManager.UpdateVehicleDensity` (ExternalPlugins) | prefix CinematicTraffic.BeforeDensity | identical | identical |
| `GleyTrafficSystem.TrafficManager.FixedUpdate` (ExternalPlugins) | prefix FrameTrace.Begin prefix Timings.Begin postfix FrameTrace.TrafficSample finalizer FrameTrace.End finalizer Timings.End | identical | identical |
| `GleyTrafficSystem.TrafficManager.UpdateCamera` (ExternalPlugins) | prefix CinematicTraffic.BeforeCamera | identical | identical |
| `Helpers.BusinessHelper.RunDaily` (BigAmbitions) | prefix MidnightOptimization.EnterMoneyBatch finalizer MidnightOptimization.ExitMoneyBatch | identical | identical |
| `Helpers.EmployeeHelper.GetEmployeeAtStationAndHour` (BigAmbitions) | prefix StaffingOptimization.GetEmpAtStationPrefix | identical | identical |
| `Helpers.EmployeeHelper.PayDailyWages` (BigAmbitions) | prefix MidnightOptimization.EnterMoneyBatch finalizer MidnightOptimization.ExitMoneyBatch | identical | identical |
| `Helpers.FinancialSummaryHelper.CreateBusinessIncomeStatement` (BigAmbitions) | prefix MidnightOptimization.CreateBizStatementPrefix | identical | identical |
| `Helpers.FinancialSummaryHelper.CreateFinancialSummary` (BigAmbitions) | prefix MidnightOptimization.CreateSummaryPrefix finalizer MidnightOptimization.CreateSummaryFinalizer | identical | identical |
| `Helpers.ProductMarketHelper.CalculateDemand` (BigAmbitions) | prefix MidnightOptimization.CalcDemandPrefix | identical | identical |
| `Helpers.ProductMarketHelper.GetAmountExportedThisWeek` (BigAmbitions) | prefix MidnightOptimization.GetWeeklyExportPrefix | identical | identical |
| `Helpers.ProductMarketHelper.GetProductMarketEntry` (BigAmbitions) | prefix MidnightOptimization.GetMarketEntryPrefix | identical | identical |
| `Helpers.ProductMarketHelper.UpdateMarketDemands` (BigAmbitions) | prefix MidnightOptimization.UpdateMarketDemandsPrefix finalizer MidnightOptimization.UpdateMarketDemandsFinalizer | identical | identical |
| `PedestrianPool.ActionOnGet` (BigAmbitions) | prefix CinematicPopulation.Getting postfix CinematicPopulation.Got | identical | identical |
| `PedestrianPool.ActionOnRelease` (BigAmbitions) | prefix CinematicPopulation.Released | identical | identical |
| `PedestrianSpawner.SetActivePedestrians` (BigAmbitions) | prefix Refill.Prefix prefix FrameTrace.Begin prefix Timings.Begin finalizer Refill.Finalizer finalizer FrameTrace.End finalizer Timings.End | identical | identical |
| `Player.Sound.AudioZone.Awake` (BigAmbitions) | postfix CinematicAudioZones.Awake | identical | identical |
| `Player.Sound.AudioZone.OnDestroy` (BigAmbitions) | prefix CinematicAudioZones.Destroy | identical | identical |
| `Player.Sound.AudioZone.OnTriggerEnter` (BigAmbitions) | prefix CinematicAudioZones.Trigger | identical | identical |
| `Player.Sound.AudioZone.OnTriggerExit` (BigAmbitions) | prefix CinematicAudioZones.Trigger | identical | identical |
| `SaveGameManager.CreateSaveSnapshot` (BigAmbitions) | prefix SaveSerializationGate.Enter finalizer SaveSerializationGate.Exit | identical | identical |
| `SaveGameManager.get_SavingGameInProgress` (BigAmbitions) | postfix BackgroundSaves.InProgress | identical | identical |
| `SaveGameManager.JoinSaveGameThreads` (BigAmbitions) | prefix BackgroundSaves.Drain | identical | identical |
| `SaveGameManager.Load` (BigAmbitions) | prefix BackgroundSaves.Drain | identical | identical |
| `SaveGameManager.LoadAsync` (BigAmbitions) | prefix BackgroundSaves.Drain | identical | identical |
| `SaveGameManager.Save` (BigAmbitions) | prefix BackgroundSaves.Begin transpiler BackgroundSaves.Rewrite finalizer BackgroundSaves.End | identical, including the `Rewrite` output | rig guard only (7 instructions); rest 243/243 identical, `Rewrite` output identical after the guard |
| `SaveGameManager.SerializeSaveGame` (BigAmbitions) | prefix FrameTrace.Begin prefix Timings.Begin finalizer FrameTrace.End finalizer Timings.End | identical | identical |
| `SaveGameSerializationHelper.DeserializeBinaryData` (BigAmbitions) | prefix SaveSerializationGate.Enter finalizer SaveSerializationGate.Exit | identical | identical |
| `SaveGameSerializationHelper.DeserializeBinaryDataAsync` (BigAmbitions) | prefix SaveSerializationGate.EnterAsync finalizer SaveSerializationGate.ExitAsync | identical | identical |
| `SaveGameSerializationHelper.SerializeBinaryData` (BigAmbitions) | prefix SaveSerializationGate.Enter finalizer SaveSerializationGate.Exit | identical | identical |
| `ScheduleDay.AddWorkShift` (BigAmbitions) | prefix StaffingOptimization.BeginScheduleMutation finalizer StaffingOptimization.EndScheduleMutation | identical | identical |
| `ScheduleDay.RemoveAllWorkShiftsThatMatchPredicate` (BigAmbitions) | prefix StaffingOptimization.BeginScheduleMutation finalizer StaffingOptimization.EndScheduleMutation | identical | identical |
| `ScheduleDay.RemoveWorkShift` (BigAmbitions) | prefix StaffingOptimization.BeginScheduleMutation finalizer StaffingOptimization.EndScheduleMutation | identical | identical |
| `StationaryAiSpawner.ClearPedestrians` (BigAmbitions) | prefix ZoneScheduling.Clear | identical | identical |
| `StationaryAiSpawner.SpawnGroupOverFrames` (BigAmbitions) | postfix ZoneScheduling.Wrap | identical | identical |
| `StationaryAiSpawner/<SpawnGroupOverFrames>d__22.MoveNext` (BigAmbitions) | prefix FrameTrace.Begin finalizer FrameTrace.End | identical | identical |
| `Streets.Pedestrians.Pedestrian.ChangeState` (BigAmbitions) | prefix CinematicPopulation.EnterScope finalizer CinematicPopulation.ExitScope | identical | identical |
| `Streets.Pedestrians.Pedestrian.GetInitialTarget` (BigAmbitions) | prefix CinematicPopulation.Initial | identical | identical |
| `Streets.Pedestrians.Pedestrian.GetTarget` (BigAmbitions) | prefix CinematicPopulation.Goal | identical | identical |
| `Streets.Pedestrians.Pedestrian.OnSpawn` (BigAmbitions) | prefix CinematicPopulation.EnterScope finalizer CinematicPopulation.ExitScope | identical | identical |
| `TreeController.ToggleMapLod` (BigAmbitions) | postfix TreeLods.MapChanged | identical | identical |
| `UI.Smartphone.Apps.BizMan.Schedule.ScheduleDayButton.OnOpenToggleChange` (BigAmbitions) | prefix StaffingOptimization.BeginScheduleMutation finalizer StaffingOptimization.EndScheduleMutation | identical | identical |
| `UI.Smartphone.Apps.BizMan.Schedule.ScheduleDayButton.OnPasteScheduleClick` (BigAmbitions) | prefix StaffingOptimization.BeginScheduleMutation finalizer StaffingOptimization.EndScheduleMutation | identical | identical |
| `UI.Smartphone.Apps.BizMan.Schedule.ScheduleHelper.EditWorkShift` (BigAmbitions) | prefix StaffingOptimization.BeginScheduleMutation finalizer StaffingOptimization.EndScheduleMutation | identical | identical |
| `UI.Smartphone.Apps.BizMan.Schedule.ScheduleHelper.MoveWorkShift` (BigAmbitions) | prefix StaffingOptimization.BeginScheduleMutation finalizer StaffingOptimization.EndScheduleMutation | identical | identical |
| `UI.Tasks.TasksUI.CheckForCompletedTodoTasks` (BigAmbitions) | prefix AlertOptimization.CheckCompletedPrefix | identical | identical |
| `UI.Tasks.TasksUI.LateUpdate` (BigAmbitions) | prefix AlertOptimization.LateUpdatePrefix finalizer AlertOptimization.LateUpdateFinalizer | identical | identical |
| `UI.Tasks.TasksUI.SortTodoTasks` (BigAmbitions) | prefix AlertOptimization.SortTodoTasksPrefix | identical | identical |
| `UI.Tasks.TasksUI.UpdateTodoTask` (BigAmbitions) | prefix AlertOptimization.UpdateTodoTaskPrefix | identical | identical |
| `UI.Topbar.Topbar.AddMoneyTransaction` (BigAmbitions) | prefix MidnightOptimization.TopbarAddTxPrefix | identical | identical |
| `UnityEngine.Rendering.HighDefinition.DecalSystem.get_DrawDistance` (Unity.RenderPipelines.HighDefinition.Runtime) | postfix CinematicDecals.Distance | identical | identical |

## Status (gate redesign)

Added 16 December 2026, after Peter's decision the same day. The findings above are unchanged; what they fed into changed.

- The digest gates in "Digest gates a Mac enablement would have to cover" are gone. The version-gate PR replaced `GameBuild.Audited`, the eight `GameSaveSnapshot` dependency pins, the game-side `BakeryHelp` pins and the `CinematicTraffic`/`CinematicDecals` pins with one gate on the operating system and the game's own version string (`GameVersion.GetFullVersionString()`, "Big Ambitions (Build 3682)" on both Windows and the Mac). Mod identity hashes (Bakery, Hyperreal and its Unity/HDRP pairs, Food Trucks, Persistent City) stay.
- This audit is now supporting evidence that the Mac game is the same game code as Windows 3682, not the gate. A version is on by default once a rig run on a large test save proves it on both Windows and the Mac.
- The `PortraitGenerator` finding is addressed in the same PR. `PortraitCache` now reads `ReadbackFormat`, `DepthBufferBits` and the body of `CaptureScreenRenderAsync` from the running game and mirrors that path: on Windows `RenderTexture(w,h,24)`, `ARGB32` and no device check, as before; on the Mac `RenderTexture(w,h,24,R8G8B8A8_SRGB)`, `RGBA32`, and the same `supportsAsyncGPUReadback`/`IsFormatSupported(ReadPixels)` check, with the game's own `Create` running when the device fails it. A body it does not recognise leaves the portrait cache off. `tools/DetailCheck --vanilla` checks the read shape against the values above on the Windows reference set and both Mac folders.
