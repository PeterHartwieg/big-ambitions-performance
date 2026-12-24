using System;
using System.Collections.Generic;
using System.Linq;

namespace CityPerformance
{
    // One Harmony patch by another owner on a method a CP guard watches. Unity- and Harmony-free so tests can build it.
    public sealed class ForeignHook
    {
        public string TargetType, TargetMethod, Owner, Assembly, AssemblyVersion, PatchType, PatchMethod, Kind;

        public ForeignHook(string targetType, string targetMethod, string owner, string assembly, string assemblyVersion,
            string patchType, string patchMethod, string kind)
        {
            TargetType = targetType; TargetMethod = targetMethod; Owner = owner; Assembly = assembly;
            AssemblyVersion = assemblyVersion; PatchType = patchType; PatchMethod = patchMethod; Kind = kind;
        }

        public string Key => HookSpec.MakeKey(TargetType, TargetMethod, PatchType, PatchMethod, Kind);

        public string Describe() => "target=" + TargetType + "." + TargetMethod + " owner=" + (Owner ?? "?") +
            " asm=" + (Assembly ?? "?") + " " + (AssemblyVersion ?? "?") + " method=" + PatchType + "." + PatchMethod + " kind=" + Kind;
    }

    public sealed class HookSpec
    {
        public readonly string TargetType, TargetMethod, PatchType, PatchMethod, Kind;

        public HookSpec(string target, string patch, string kind)
        {
            int t = target.LastIndexOf('.'), p = patch.LastIndexOf('.');
            TargetType = target.Substring(0, t); TargetMethod = target.Substring(t + 1);
            PatchType = patch.Substring(0, p); PatchMethod = patch.Substring(p + 1); Kind = kind;
        }

        public string Key => MakeKey(TargetType, TargetMethod, PatchType, PatchMethod, Kind);

        internal static string MakeKey(string targetType, string targetMethod, string patchType, string patchMethod, string kind) =>
            targetType + "." + targetMethod + "|" + patchType + "." + patchMethod + "|" + kind;
    }

    // An owner's complete hook set on one guard's watched methods. A group of foreign hooks is accepted only when it equals
    // Required exactly, or Required plus RigHooks exactly while the agent rig runtime is loaded. An empty Required with
    // RigHooks describes a rig-only owner. There is no hash: a mod update that keeps these hooks keeps working, and a
    // changed hook set, another owner or assembly name, a transpiler or an inner patch refuses.
    public sealed class AcceptedHookSet
    {
        public readonly string Guard, Owner, Assembly, Reason;
        public readonly HookSpec[] Required, RigHooks;

        public AcceptedHookSet(string guard, string owner, string assembly, string reason, HookSpec[] required, HookSpec[] rigHooks = null)
        {
            Guard = guard; Owner = owner; Assembly = assembly; Reason = reason;
            Required = required ?? new HookSpec[0]; RigHooks = rigHooks ?? new HookSpec[0];
        }

        public bool RigOnly => Required.Length == 0;
    }

    public sealed class ForeignDecision
    {
        public bool Refused;
        public readonly List<string> Lines = new List<string>();
        public readonly List<string> RefusedOwners = new List<string>();
        public readonly List<string> AcceptedOwners = new List<string>();

        public string Summary => Refused
            ? "refused: " + string.Join("; ", RefusedOwners) + (AcceptedOwners.Count > 0 ? "; accepted: " + string.Join("; ", AcceptedOwners) : "")
            : "accepted: " + string.Join("; ", AcceptedOwners);
    }

    public static class ForeignPatchPolicy
    {
        public static ForeignDecision Evaluate(string guard, IEnumerable<ForeignHook> hooks, bool rigRuntimeLoaded, IEnumerable<AcceptedHookSet> catalog)
        {
            var decision = new ForeignDecision();
            var all = (hooks ?? Enumerable.Empty<ForeignHook>()).ToList();
            var sets = (catalog ?? Enumerable.Empty<AcceptedHookSet>()).Where(s => string.Equals(s.Guard, guard, StringComparison.Ordinal)).ToList();
            foreach (var group in all.GroupBy(h => (h.Owner ?? "") + "\n" + (h.Assembly ?? "")))
            {
                var first = group.First();
                string label = (first.Owner ?? "?") + " (" + (first.Assembly ?? "?") + " " + (first.AssemblyVersion ?? "?") + ")";
                string verdict = Judge(group.ToList(), sets, rigRuntimeLoaded, out bool accepted);
                (accepted ? decision.AcceptedOwners : decision.RefusedOwners).Add(label + " " + verdict);
                if (!accepted) decision.Refused = true;
                foreach (var hook in group)
                    decision.Lines.Add(hook.Describe() + " -> " + (accepted ? "accepted" : "refused") + " (" + verdict + ")");
            }
            return decision;
        }

        private static string Judge(List<ForeignHook> group, List<AcceptedHookSet> sets, bool rig, out bool accepted)
        {
            accepted = false;
            var owner = group[0].Owner;
            var assembly = group[0].Assembly;
            var candidates = sets.Where(s => string.Equals(s.Owner, owner, StringComparison.Ordinal) &&
                string.Equals(s.Assembly, assembly, StringComparison.OrdinalIgnoreCase)).ToList();
            if (candidates.Count == 0) return "no composition audit for this owner and assembly on this guard";
            var seen = new HashSet<string>(group.Select(h => h.Key), StringComparer.Ordinal);
            // Duplicates of one hook (the same method patched twice) are not part of any audited set.
            if (seen.Count != group.Count) return "duplicate hook";
            string closest = null;
            foreach (var set in candidates)
            {
                var required = new HashSet<string>(set.Required.Select(h => h.Key), StringComparer.Ordinal);
                var withRig = new HashSet<string>(required.Concat(set.RigHooks.Select(h => h.Key)), StringComparer.Ordinal);
                if (!set.RigOnly && seen.SetEquals(required)) { accepted = true; return set.Reason; }
                if (set.RigHooks.Length > 0 && seen.SetEquals(withRig))
                {
                    if (rig) { accepted = true; return set.Reason + "; rig-only hooks accepted because the agent rig runtime is loaded"; }
                    closest = "rig-only hooks present without the agent rig runtime";
                    continue;
                }
                if (closest == null)
                {
                    var target = set.RigOnly ? withRig : required;
                    var extra = seen.Where(k => !withRig.Contains(k)).ToList();
                    var missing = target.Where(k => !seen.Contains(k)).ToList();
                    closest = "hook set differs from the audited set" + (extra.Count > 0 ? "; unexpected " + string.Join(", ", extra) : "") +
                        (missing.Count > 0 ? "; missing " + string.Join(", ", missing) : "");
                }
            }
            return closest ?? "hook set differs from the audited set";
        }
    }

    // Composition audits: docs/reviews/2026-12-16-foreign-patch-guards.md. Each entry names an owner whose patches on that
    // guard's methods were read and found to compose with CP's change there.
    public static class ForeignPatchCatalog
    {
        public const string MidnightFinancial = "midnight.financial", MidnightMoneyUi = "midnight.moneyUi",
            MidnightAdLogo = "midnight.adLogo", MidnightMarket = "midnight.market",
            MidnightOrderHistory = "midnight.orderHistory", MidnightCompetition = "midnight.competition",
            HourlyPricing = "hourly.pricing", HourlyFoodDelivery = "hourly.foodDelivery",
            Alerts = "alerts", Staffing = "staffing",
            SmoothSleep = "smooth-sleep", CinemaTraffic = "cinema.traffic", CinemaWorld = "cinema.world", CinemaDecals = "cinema.decals",
            CinemaPopulation = "cinema.population", CinemaAudioZones = "cinema.audio-zones", Autosave = "autosave", AutosaveOdin = "autosave.odin", Portrait = "portrait", LogoReadback = "logo-readback",
            Trees = "trees", Zones = "zones", Cleanup = "cleanup", Refill = "refill",
            ItemIndex = "item-index."; // plus the scan's name: one guard per scanned method

        public const string RigRuntimeAssembly = "AgentTestRuntime";

        private const string FoodTrucks = "foodtrucks.mod", FoodTrucksAsm = "FoodTrucks";
        private const string Tick = "GameManager.RunMainGameTick";
        private const string SerializeBinary = "SaveGameSerializationHelper.SerializeBinaryData";
        private const string CompressBinary = "SaveGameSerializationHelper.CompressBinaryData";

        private static HookSpec P(string target, string patch) => new HookSpec(target, patch, "prefix");
        private static HookSpec Po(string target, string patch) => new HookSpec(target, patch, "postfix");
        private static HookSpec F(string target, string patch) => new HookSpec(target, patch, "finalizer");

        public static readonly AcceptedHookSet[] All =
        {
            new AcceptedHookSet(MidnightFinancial, FoodTrucks, FoodTrucksAsm,
                "Food Trucks adds street-food profit to the finished summary's total; CP only indexes the day's transactions",
                new[] { Po("FinancialSummaryHelper.CreateFinancialSummary", "FoodTrucks.StreetFoodBooks.DaySummary") }),
            new AcceptedHookSet(MidnightMoneyUi, FoodTrucks, FoodTrucksAsm,
                "Food Trucks settles crew hours and window takings through the game's money calls; CP only merges Topbar animations",
                new[] { P("EmployeeHelper.PayDailyWages", "FoodTrucks.Patches.CloseCrewDay"),
                        P("BusinessHelper.RunDaily", "FoodTrucks.Patches.SettleSalesTakings") }),
            new AcceptedHookSet(Alerts, FoodTrucks, FoodTrucksAsm,
                "Food Trucks takes its own to-dos out around the completion check and puts them back; CP falls back to the full check while they are in the list",
                new[] { P("TasksUI.CheckForCompletedTodoTasks", "FoodTrucks.VehicleTodos.CompletionCheckPrefix"),
                        F("TasksUI.CheckForCompletedTodoTasks", "FoodTrucks.VehicleTodos.CompletionCheckFinalizer") }),
            new AcceptedHookSet(Staffing, FoodTrucks, FoodTrucksAsm,
                "Food Trucks edits its stand-in vehicle schedule inside the bracketed toggle; CP's mutation bracket still runs and bumps the index version",
                new[] { P("ScheduleDayButton.OnOpenToggleChange", "FoodTrucks.VehicleSchedule.DayTogglePrefix") }),
            new AcceptedHookSet(Staffing, "persistentcity.food-authority", "PersistentCity",
                "Persistent City drains simulator work and records a reset before the native Reset; CP's bracket invalidates the shift index around it",
                new[] { P("BuildingRegistration.Reset", "PersistentCity.Runtime.NativeFoodOwnership.ResetRegistration") }),
            // Installed at runtime from Persistent City's FoodContractHookTable (entry 8) once its food market starts.
            new AcceptedHookSet(Staffing, "persistentcity.food-contract", "PersistentCity",
                "Persistent City's void postfix only marks its own catalogue entry for the reset registration dirty; it reads no shift state and runs inside CP's bracket",
                new[] { Po("BuildingRegistration.Reset", "PersistentCity.Runtime.LoadedCatalogueLifecycleMembers+Postfixes.Hook8") }),

            // Entry 9 of the same table.
            new AcceptedHookSet(ItemIndex + "fill", "persistentcity.food-contract", "PersistentCity",
                "Persistent City's void postfix only marks its own quantity entry dirty; CP only narrows the items the game's loop walks",
                new[] { Po("ItemHelper.FillUpShowcaseShelfOrPointOfSale", "PersistentCity.Runtime.LoadedCatalogueLifecycleMembers+Postfixes.Hook9") }),

            // RunMainGameTick: CP caps the step only while the time machine runs. Every other prefix below is either a
            // minimum (order-independent with CP's minimum) or acts only while the time machine is off.
            new AcceptedHookSet(SmoothSleep, FoodTrucks, FoodTrucksAsm,
                "Food Trucks counts ticks and caps a serving skip to the next minute; both commute with CP's step cap",
                new[] { P(Tick, "FoodTrucks.ServingWork.TickPrefix"), Po(Tick, "FoodTrucks.ServingWork.TickPostfix"),
                        P(Tick, "FoodTrucks.Patches.EnterGameTick"), F(Tick, "FoodTrucks.Patches.LeaveGameTick") },
                new[] { P(Tick, "FoodTrucks.TestBridgeCommands.ClampTickPrefix") }),
            new AcceptedHookSet(SmoothSleep, "hart.persistentcity.cityclock.v1", "PersistentCity",
                "Persistent City scales the clock only outside the time machine and its accounting prefix only lowers the step",
                new[] { P(Tick, "PersistentCity.Runtime.NativeCityClock.TickPrefix"), P(Tick, "PersistentCity.Runtime.NativeCityClock.AccountingPrefix") }),
            new AcceptedHookSet(SmoothSleep, "hart.persistentcity.cityclock.v1", "PersistentCity",
                "Persistent City's armed accounting prefix only lowers the step",
                new[] { P(Tick, "PersistentCity.Runtime.NativeCityClock.AccountingPrefix") }),
            new AcceptedHookSet(SmoothSleep, "hart.persistentcity.clockobserver.v1", "PersistentCity",
                "Persistent City observes ticks outside the time machine only",
                new[] { Po(Tick, "PersistentCity.Runtime.NativeTravelPace.ObserveTickPostfix") }),
            new AcceptedHookSet(SmoothSleep, "persistentcity.food-authority", "PersistentCity",
                "Persistent City's hourly boundary postfix reads the finished tick",
                new[] { Po(Tick, "PersistentCity.Runtime.NativeFoodOwnership.AfterNativeTick") }),
            new AcceptedHookSet(SmoothSleep, "drivenrides.mod", "DrivenRides",
                "Driven Rides scales the clock during a ride only outside the time machine",
                new[] { P(Tick, "DrivenRides.Patches.TickPrefix") }),

            new AcceptedHookSet(CinemaTraffic, "drivenrides.mod", "DrivenRides",
                "Driven Rides steers the player's car and holds parked traffic; it never reads or swaps the camera arrays CP replaces",
                new[] { P("TrafficManager.FixedUpdate", "DrivenRides.Patches.TrafficFixedPrefix"), Po("TrafficManager.FixedUpdate", "DrivenRides.Patches.TrafficFixedPostfix"),
                        P("TrafficManager.FixedUpdate", "DrivenRides.Patches.ParkingTrafficPrefix"), F("TrafficManager.FixedUpdate", "DrivenRides.Patches.ParkingTrafficFinalizer") }),
            new AcceptedHookSet(CinemaTraffic, "drivenrides.mod", "DrivenRides",
                "Driven Rides steers the player's car (parking hold not installed); it never reads or swaps the camera arrays CP replaces",
                new[] { P("TrafficManager.FixedUpdate", "DrivenRides.Patches.TrafficFixedPrefix"), Po("TrafficManager.FixedUpdate", "DrivenRides.Patches.TrafficFixedPostfix") }),

            new AcceptedHookSet(Autosave, FoodTrucks, FoodTrucksAsm,
                "CP calls Food Trucks' save guard and to-do hooks around its snapshot capture; the test bridge only records save results",
                new[] { P(SerializeBinary, "FoodTrucks.SaveGuard.SerializePrefix"), P(SerializeBinary, "FoodTrucks.VehicleTodos.SerializePrefix"),
                        F(SerializeBinary, "FoodTrucks.VehicleTodos.SerializeFinalizer") },
                new[] { F(SerializeBinary, "FoodTrucks.TestBridgeCommands.SerializeFinalizer"), F(CompressBinary, "FoodTrucks.TestBridgeCommands.CompressFinalizer") }),
            new AcceptedHookSet(Autosave, "persistentcity.save-handoff", "PersistentCity",
                "Persistent City's save bracket stays native and CP runs its compression hand-off on the save worker",
                new[] { P("SaveGameManager.Save", "PersistentCity.Runtime.NativeSaveHandOff.SavePrefix"), Po("SaveGameManager.Save", "PersistentCity.Runtime.NativeSaveHandOff.SavePostfix"),
                        P(CompressBinary, "PersistentCity.Runtime.NativeSaveHandOff.CompressPrefix") }),
            new AcceptedHookSet(Autosave, "agent-rig.save-campaign", "AgentRigOps",
                "agent rig save profiler: timing hooks that swallow their own errors and change no argument or result",
                null,
                new[] { P("SaveGameManager.Save", "AgentRigOps.SaveWorld.SavePrefix"), F("SaveGameManager.Save", "AgentRigOps.SaveWorld.SaveFinalizer"),
                        P("SaveGameManager.SerializeSaveGame", "AgentRigOps.SaveWorld.PhasePrefix"), F("SaveGameManager.SerializeSaveGame", "AgentRigOps.SaveWorld.PhaseFinalizer"),
                        P("SaveGameManager.CompressSaveGame", "AgentRigOps.SaveWorld.PhasePrefix"), F("SaveGameManager.CompressSaveGame", "AgentRigOps.SaveWorld.PhaseFinalizer"),
                        P("SaveGameSerializationHelper.DeserializeBinaryData", "AgentRigOps.SaveWorld.PhasePrefix"), F("SaveGameSerializationHelper.DeserializeBinaryData", "AgentRigOps.SaveWorld.PhaseFinalizer"),
                        P("SaveGameManager.Load", "AgentRigOps.SaveWorld.LoadPrefix"), F("SaveGameManager.Load", "AgentRigOps.SaveWorld.PhaseFinalizer"),
                        P("SaveGameManager.LoadAsync", "AgentRigOps.SaveWorld.LoadPrefix"), F("SaveGameManager.LoadAsync", "AgentRigOps.SaveWorld.AsyncFinalizer"),
                        P("SaveGameSerializationHelper.DeserializeBinaryDataAsync", "AgentRigOps.SaveWorld.PhasePrefix"), F("SaveGameSerializationHelper.DeserializeBinaryDataAsync", "AgentRigOps.SaveWorld.AsyncFinalizer") }),
            // Every Odin method with a foreign patch is one watch set (GameSaveSnapshot.ForeignFormatterOrMultiplayer).
            new AcceptedHookSet(AutosaveOdin, "agent-rig.save-campaign", "AgentRigOps",
                "agent rig serialize hold: a void finalizer that acts only while the native SerializeSaveGame runs, which CP's background capture does not call",
                null,
                new[] { F("BinaryDataWriter.FlushToStream", "AgentRigOps.SaveWorld.SerializeHoldFinalizer") }),
            new AcceptedHookSet(Portrait, "agent-rig.save-campaign", "AgentRigOps",
                "agent rig save profiler times the portrait call; its prefix also runs when CP serves a cached portrait",
                null,
                new[] { P("PortraitGenerator.Create", "AgentRigOps.SaveWorld.PhasePrefix"), F("PortraitGenerator.Create", "AgentRigOps.SaveWorld.PhaseFinalizer") }),
        };
    }
}
