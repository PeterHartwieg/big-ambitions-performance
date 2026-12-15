using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Buildings.BuildingTypes.Shared.Dirtiness;
using Buildings.Office.Headquarters;
using Buildings.Schedule;
using Entities;
using Extensions;
using Streets;
using HarmonyLib;
using Helpers;
using UI.Smartphone.Apps.BizMan.Schedule;

namespace CityPerformance
{
    // Tracks BuildingRegistration mutations so BackgroundSaves can safely reuse proven-isolated
    // frozen clones for untouched buildings and immutable historical FinancialSummaries.
    internal static class SaveDirtyTracker
    {
        internal static readonly SaveSnapshotCache Cache = new SaveSnapshotCache(IsEligibleRoot);
        private static bool installed;
        private static int currentDay = -1;
        private static bool fullMenuOpen;
        private static BuildingRegistration activeIndoorBuilding;
        private static Action<Address> registrationChangedHandler;
        private static Action<bool> fullMenuToggleHandler;

        internal static void Install()
        {
            if (installed || !PerformanceMod.Verified) return;
            try
            {
                // Per-building mutation hooks
                PatchPostfix(AccessTools.DeclaredMethod(typeof(BuildingRegistration), "AddToPlayer", Type.EmptyTypes), nameof(MarkBuilding));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(BuildingRegistration), "Reset", new[] { typeof(bool) }), nameof(MarkBuilding));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(BuildingRegistration), "ResetScheduleDays", Type.EmptyTypes), nameof(MarkBuilding));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(BuildingRegistration), "ShutDownAIBusiness", Type.EmptyTypes), nameof(MarkBuilding));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(BuildingRegistration), "UpdateSecurityLevel", Type.EmptyTypes), nameof(MarkBuilding));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(CompetitionHelper), "UpdateDailyValuation", new[] { typeof(BuildingRegistration), typeof(int) }), nameof(MarkFirstArgBuilding));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(CompetitionHelper), "RecalculateRetailPrices", new[] { typeof(BuildingRegistration), typeof(List<string>) }), nameof(MarkFirstArgBuilding));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(BusinessSimulatorHelper), "SimulateBusiness", new[] { typeof(ValueTuple<BuildingRegistration, int>) }), nameof(MarkSimTupleBuilding));

                // Player-wide hourly mutation hooks (only invalidate player-rented buildings; AI buildings stay cached!)
                PatchPostfix(AccessTools.DeclaredMethod(typeof(BusinessHelper), "RunHourly", Type.EmptyTypes), nameof(MarkAllPlayerBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(BusinessHelper), "HandleWholesaleDeliveries", Type.EmptyTypes), nameof(MarkAllPlayerBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(BuildingCleanlinessHelper), "RunHourly", Type.EmptyTypes), nameof(MarkAllPlayerBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(PricingManagerHelper), "RunHourly", Type.EmptyTypes), nameof(MarkAllPlayerBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(LogisticsManagerPlan), "DeliverDestination", new[] { typeof(LogisticsManagerPlanDestination) }), nameof(MarkAllPlayerBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(ImportPartnership), "DoAllDeliveries", Type.EmptyTypes), nameof(MarkAllPlayerBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(ScheduleDay), "AddWorkShift", new[] { typeof(WorkShift) }), nameof(MarkAllPlayerBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(ScheduleDay), "RemoveWorkShift", new[] { typeof(WorkShift) }), nameof(MarkAllPlayerBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(ScheduleDay), "RemoveAllWorkShiftsThatMatchPredicate", new[] { typeof(Predicate<WorkShift>) }), nameof(MarkAllPlayerBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(ScheduleHelper), "EditWorkShift", new[] { typeof(string), typeof(string), typeof(int), typeof(int), typeof(int) }), nameof(MarkAllPlayerBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(ScheduleHelper), "MoveWorkShift", new[] { typeof(WorkShift), typeof(int), typeof(int), typeof(string) }), nameof(MarkAllPlayerBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(ScheduleAutoFiller), "ApplyResult", Type.EmptyTypes), nameof(MarkAllPlayerBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(InteriorInstallationFirmContract), "DoInstallation", Type.EmptyTypes), nameof(MarkAllPlayerBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(MovingServiceContract), "DoMove", Type.EmptyTypes), nameof(MarkAllPlayerBuildings));

                // City-wide daily/rival invalidation hooks (invalidate buildings at midnight/rivals while keeping immutable historical FinancialSummaries)
                PatchPostfix(AccessTools.DeclaredMethod(typeof(GameManager), "NewDay", Type.EmptyTypes), nameof(InvalidateAllBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(BigAmbitions.Rivals.RivalsHelper), "RunHourly", Type.EmptyTypes), nameof(InvalidateAllBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(BigAmbitions.Rivals.RivalsHelper), "RunDaily", Type.EmptyTypes), nameof(InvalidateAllBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(RealEstateHelper), "RunDaily", Type.EmptyTypes), nameof(InvalidateAllBuildings));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(BuildingManager), "EnterBuilding", new[] { typeof(Buildings.Building), typeof(bool) }), nameof(MarkActiveIndoorDirty));
                PatchPostfix(AccessTools.DeclaredMethod(typeof(BuildingManager), "ExitBuilding", new[] { typeof(bool) }), nameof(MarkActiveIndoorDirty));

                installed = true;
            }
            catch (Exception e)
            {
                Cache.InvalidateAll();
                PerformanceMod.Log("Save dirty tracker unavailable (falling back to full snapshot copy): " + e.Message);
            }
        }

        private static void PatchPostfix(MethodInfo target, string handler)
        {
            if (target == null) return;
            var info = Harmony.GetPatchInfo(target);
            if (info != null && info.Owners.Any(o => o != PerformanceMod.Id)) return;
            PerformanceMod.Harmony.Patch(target, postfix: new HarmonyMethod(typeof(SaveDirtyTracker), handler));
        }

        internal static void StartCity()
        {
            Cache.InvalidateAll();
            activeIndoorBuilding = null;
            fullMenuOpen = false;
            currentDay = SaveGameManager.Current != null ? SaveGameManager.Current.Day : -1;
            if (registrationChangedHandler != null)
                GlobalEvents.onBuildingRegistrationChange -= registrationChangedHandler;
            registrationChangedHandler = addr =>
            {
                if (addr == null || addr.IsUndefined()) return;
                var reg = BuildingHelper.GetBuildingRegistration(addr);
                if (reg != null) Cache.MarkDirty(reg);
            };
            GlobalEvents.onBuildingRegistrationChange += registrationChangedHandler;
            if (fullMenuToggleHandler != null)
                GlobalEvents.onFullMenuToggle -= fullMenuToggleHandler;
            fullMenuToggleHandler = show =>
            {
                fullMenuOpen = show;
                MarkAllPlayerBuildings();
            };
            GlobalEvents.onFullMenuToggle += fullMenuToggleHandler;
        }

        internal static void EndCity()
        {
            if (registrationChangedHandler != null)
            {
                GlobalEvents.onBuildingRegistrationChange -= registrationChangedHandler;
                registrationChangedHandler = null;
            }
            if (fullMenuToggleHandler != null)
            {
                GlobalEvents.onFullMenuToggle -= fullMenuToggleHandler;
                fullMenuToggleHandler = null;
            }
            Cache.InvalidateAll();
            activeIndoorBuilding = null;
            fullMenuOpen = false;
            currentDay = -1;
        }

        internal static void Stop()
        {
            EndCity();
            installed = false;
        }

        internal static void PrepareCapture(GameInstance source)
        {
            currentDay = source != null ? source.Day : -1;
            if (fullMenuOpen) MarkAllPlayerBuildings();
            var mgr = InstanceBehavior<BuildingManager>.Instance;
            var indoor = mgr != null && BuildingManager.IsInsideBuilding ? mgr.buildingRegistration : null;
            if (activeIndoorBuilding != null) Cache.MarkDirty(activeIndoorBuilding);
            if (indoor != null) Cache.MarkDirty(indoor);
            activeIndoorBuilding = indoor;
        }

        private static bool IsEligibleRoot(object candidate)
        {
            if (candidate is BuildingRegistration reg)
            {
                if (ReferenceEquals(reg, activeIndoorBuilding)) return false;
                return true;
            }
            if (candidate is FinancialSummary summary)
            {
                return currentDay > 1 && summary.dayNumber < currentDay - 1;
            }
            return false;
        }

        private static void MarkBuilding(BuildingRegistration __instance)
        {
            if (__instance != null) Cache.MarkDirty(__instance);
        }

        private static void MarkFirstArgBuilding(BuildingRegistration __0)
        {
            if (__0 != null) Cache.MarkDirty(__0);
        }

        private static void MarkSimTupleBuilding(ValueTuple<BuildingRegistration, int> __0)
        {
            if (__0.Item1 != null) Cache.MarkDirty(__0.Item1);
        }

        private static void MarkAllPlayerBuildings()
        {
            var regs = SaveGameManager.Current?.BuildingRegistrations;
            if (regs == null) return;
            for (int i = 0; i < regs.Count; i++)
            {
                var r = regs[i];
                if (r != null && r.RentedByPlayer) Cache.MarkDirty(r);
            }
        }

        private static void MarkActiveIndoorDirty()
        {
            if (activeIndoorBuilding != null) Cache.MarkDirty(activeIndoorBuilding);
            var mgr = InstanceBehavior<BuildingManager>.Instance;
            if (mgr != null && mgr.buildingRegistration != null)
            {
                Cache.MarkDirty(mgr.buildingRegistration);
                activeIndoorBuilding = BuildingManager.IsInsideBuilding ? mgr.buildingRegistration : null;
            }
        }

        internal static void InvalidateAllBuildings()
        {
            Cache.InvalidateWhere(k => k is BuildingRegistration);
        }

        internal static void InvalidateAll()
        {
            Cache.InvalidateAll();
        }
    }
}
