using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using BigAmbitions.DayNightCycle;
using Buildings.Schedule;
using Entities;
using Extensions;
using Streets;
using HarmonyLib;
using Helpers;
using UI.Smartphone.Apps.BizMan.Schedule;

namespace CityPerformance
{
    // Accelerates MyEmployees, BizMan Schedule, HQ plans, hourly employee shift lookups,
    // indoor EmployeeStationController address filtering and single-pass mesh merging,
    // and lowers ScheduleAutoFiller worker thread priority.
    internal static class StaffingOptimization
    {
        internal static volatile bool Enabled = true, Faulted;
        private static bool installed;
        private static int mainThreadId;
        private static long scheduleVersion;
        private static long lastClearedVersion;
        private static int activeMutationDepth;

        private static MethodInfo mGetCurrentTask, mIsAssignedShift, mGetHoursOnDay, mGetShiftNow, mGetEmpAtStation;
        private static MethodInfo mAddShift, mRemoveShift, mRemoveMatch, mEditShift, mMoveShift, mResetReg, mResetDays, mApplyAutoFill;
        private static MethodInfo mPasteSchedule, mOpenToggle;
        private static MethodInfo mStationRegListener, mStationUpdateEmp, mSetAppearance, mAutoFillRun;
        private static MethodInfo[] patchedMethods;

        private static readonly Dictionary<BuildingRegistration, BuildingShiftIndex> shiftIndices = new Dictionary<BuildingRegistration, BuildingShiftIndex>();
        private static readonly Dictionary<string, (VehicleInstance Vehicle, int Slot)> vehicleCache = new Dictionary<string, (VehicleInstance, int)>(StringComparer.Ordinal);
        private static List<VehicleInstance> vehicleSource;
        private static int vehicleCount = -1;

        private static bool insideStationUpdate;
        private static readonly SemaphoreSlim autoFillGate = new SemaphoreSlim(1, 1);

        private static long shiftIndexHits, shiftIndexRebuilds, stationBroadcastsFiltered, meshMergesAvoided;

        internal static void Install()
        {
            installed = false;
            Faulted = false;
            mainThreadId = Thread.CurrentThread.ManagedThreadId;
            try
            {
                if (!PerformanceMod.Verified)
                {
                    PerformanceMod.Log("Not active: staffing optimization (game version gate off).");
                    return;
                }
                var emp = typeof(EmployeeInstance);
                mGetCurrentTask = AccessTools.DeclaredMethod(emp, "GetCurrentTask", Type.EmptyTypes);
                mIsAssignedShift = AccessTools.DeclaredMethod(emp, "IsAssignedToAnyWorkShift", Type.EmptyTypes);
                mGetHoursOnDay = AccessTools.DeclaredMethod(emp, "GetWorkingHoursOnDay", new[] { typeof(ScheduleDay) });
                mGetShiftNow = AccessTools.DeclaredMethod(emp, "GetWorkShiftAssignedInThisMoment", new[] { typeof(bool), typeof(WorkShiftType) });
                mGetEmpAtStation = AccessTools.DeclaredMethod(typeof(EmployeeHelper), "GetEmployeeAtStationAndHour", new[] { typeof(BuildingRegistration), typeof(string), typeof(int) });

                mAddShift = AccessTools.DeclaredMethod(typeof(ScheduleDay), "AddWorkShift", new[] { typeof(WorkShift) });
                mRemoveShift = AccessTools.DeclaredMethod(typeof(ScheduleDay), "RemoveWorkShift", new[] { typeof(WorkShift) });
                mRemoveMatch = AccessTools.DeclaredMethod(typeof(ScheduleDay), "RemoveAllWorkShiftsThatMatchPredicate", new[] { typeof(Predicate<WorkShift>) });
                mEditShift = AccessTools.DeclaredMethod(typeof(ScheduleHelper), "EditWorkShift", new[] { typeof(string), typeof(string), typeof(int), typeof(int), typeof(int) });
                mMoveShift = AccessTools.DeclaredMethod(typeof(ScheduleHelper), "MoveWorkShift", new[] { typeof(WorkShift), typeof(int), typeof(int), typeof(string) });
                mResetReg = AccessTools.DeclaredMethod(typeof(BuildingRegistration), "Reset", new[] { typeof(bool) });
                mResetDays = AccessTools.DeclaredMethod(typeof(BuildingRegistration), "ResetScheduleDays", Type.EmptyTypes);
                mApplyAutoFill = AccessTools.DeclaredMethod(typeof(ScheduleAutoFiller), "ApplyResult", Type.EmptyTypes);
                mPasteSchedule = AccessTools.DeclaredMethod(typeof(ScheduleDayButton), "OnPasteScheduleClick", new[] { typeof(bool) });
                mOpenToggle = AccessTools.DeclaredMethod(typeof(ScheduleDayButton), "OnOpenToggleChange", new[] { typeof(bool) });

                var station = typeof(EmployeeStationController);
                mStationRegListener = AccessTools.DeclaredMethod(station, "OnBuildingRegistrationListener", new[] { typeof(Address) });
                mStationUpdateEmp = AccessTools.DeclaredMethod(station, "UpdateEmployee", new[] { typeof(bool) });
                mSetAppearance = AccessTools.DeclaredMethod(typeof(AppearanceSetter), "SetAppearance", new[] { typeof(CharacterData) });
                mAutoFillRun = AccessTools.DeclaredMethod(typeof(ScheduleAutoFiller), "FillWithEmployees", Type.EmptyTypes);

                patchedMethods = new[] { mGetCurrentTask, mIsAssignedShift, mGetHoursOnDay, mGetShiftNow, mGetEmpAtStation,
                    mAddShift, mRemoveShift, mRemoveMatch, mEditShift, mMoveShift, mResetReg, mResetDays, mApplyAutoFill,
                    mPasteSchedule, mOpenToggle, mStationRegListener, mStationUpdateEmp, mSetAppearance, mAutoFillRun };
                if (patchedMethods.Any(m => m == null))
                {
                    PerformanceMod.Log("Not active: staffing optimization (method signatures changed).");
                    return;
                }
                if (Conflict())
                {
                    PerformanceMod.Log("Not active: staffing optimization (conflicting patch).");
                    return;
                }

                // Shift index query accelerators
                PerformanceMod.Harmony.Patch(mGetCurrentTask, prefix: new HarmonyMethod(typeof(StaffingOptimization), nameof(GetCurrentTaskPrefix)));
                PerformanceMod.Harmony.Patch(mIsAssignedShift, prefix: new HarmonyMethod(typeof(StaffingOptimization), nameof(IsAssignedShiftPrefix)));
                PerformanceMod.Harmony.Patch(mGetHoursOnDay, prefix: new HarmonyMethod(typeof(StaffingOptimization), nameof(GetHoursOnDayPrefix)));
                PerformanceMod.Harmony.Patch(mGetShiftNow, prefix: new HarmonyMethod(typeof(StaffingOptimization), nameof(GetShiftNowPrefix)));
                PerformanceMod.Harmony.Patch(mGetEmpAtStation, prefix: new HarmonyMethod(typeof(StaffingOptimization), nameof(GetEmpAtStationPrefix)));

                // Nesting-safe, thread-safe schedule mutation guards (prefix + finalizer bump version & bypass index during mutation)
                var beginMut = new HarmonyMethod(typeof(StaffingOptimization), nameof(BeginScheduleMutation));
                var endMut = new HarmonyMethod(typeof(StaffingOptimization), nameof(EndScheduleMutation));
                foreach (var mutator in new[] { mAddShift, mRemoveShift, mRemoveMatch, mEditShift, mMoveShift, mResetReg, mResetDays, mApplyAutoFill, mPasteSchedule, mOpenToggle })
                    PerformanceMod.Harmony.Patch(mutator, prefix: beginMut, finalizer: endMut);

                // Indoor workstation address filter + single-pass visual mesh merge (never defers gameplay state in UpdateEmployee)
                PerformanceMod.Harmony.Patch(mStationRegListener, prefix: new HarmonyMethod(typeof(StaffingOptimization), nameof(StationRegListenerPrefix)));
                PerformanceMod.Harmony.Patch(mStationUpdateEmp,
                    prefix: new HarmonyMethod(typeof(StaffingOptimization), nameof(StationUpdateScopePrefix)),
                    finalizer: new HarmonyMethod(typeof(StaffingOptimization), nameof(StationUpdateScopeFinalizer)));
                PerformanceMod.Harmony.Patch(mSetAppearance,
                    prefix: new HarmonyMethod(typeof(StaffingOptimization), nameof(SetAppearancePrefix)),
                    finalizer: new HarmonyMethod(typeof(StaffingOptimization), nameof(SetAppearanceFinalizer)));

                // ScheduleAutoFiller background thread priority & serialization
                PerformanceMod.Harmony.Patch(mAutoFillRun,
                    prefix: new HarmonyMethod(typeof(StaffingOptimization), nameof(AutoFillPrefix)),
                    finalizer: new HarmonyMethod(typeof(StaffingOptimization), nameof(AutoFillFinalizer)));

                installed = true;
                PerformanceMod.Log("Active: BuildingShiftIndex cache, indoor workstation address filter + single-pass mesh merge, and BelowNormal ScheduleAutoFiller; defaults on.");
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Not active: staffing optimization: " + e.Message);
            }
        }

        private static bool Conflict()
        {
            if (patchedMethods == null) return true;
            for (int i = 0; i < patchedMethods.Length; i++)
            {
                var m = patchedMethods[i];
                if (m == null) return true;
                var info = Harmony.GetPatchInfo(m);
                if (info != null && info.Owners.Any(o => o != PerformanceMod.Id)) return true;
            }
            return false;
        }

        // Check mainThreadId FIRST so worker threads (e.g. ScheduleAutoFiller) never touch Unity-backed CityEntry.Ready.
        private static bool Active => Thread.CurrentThread.ManagedThreadId == mainThreadId &&
            installed && Enabled && !Faulted && PerformanceMod.Loaded && CityEntry.Ready;

        private static bool IndexQueryAllowed => Active && Volatile.Read(ref activeMutationDepth) == 0;

        private static int DayIndex(DayOfWeekOrdered day)
        {
            int idx = (int)day - 1;
            return idx >= 0 && idx < 7 ? idx : -1;
        }

        private static void BeginScheduleMutation()
        {
            Interlocked.Increment(ref activeMutationDepth);
            Interlocked.Increment(ref scheduleVersion);
        }

        private static Exception EndScheduleMutation(Exception __exception)
        {
            Interlocked.Increment(ref scheduleVersion);
            Interlocked.Decrement(ref activeMutationDepth);
            return __exception;
        }

        private static BuildingShiftIndex GetOrBuildIndex(BuildingRegistration reg)
        {
            if (reg?.scheduleDays == null) return null;
            long ver = Volatile.Read(ref scheduleVersion);
            if (ver != lastClearedVersion)
            {
                shiftIndices.Clear();
                lastClearedVersion = ver;
            }
            var days = reg.scheduleDays;
            if (shiftIndices.TryGetValue(reg, out var index))
            {
                bool valid = true;
                for (int i = 0; i < days.Count; i++)
                {
                    var d = days[i];
                    int idx = DayIndex(d.day);
                    if (idx < 0 || !index.MatchesDayHeader(idx, d.isOpen, d.workShifts != null ? d.workShifts.Count : 0, d.workShifts))
                    {
                        valid = false;
                        break;
                    }
                }
                if (valid)
                {
                    shiftIndexHits++;
                    return index;
                }
            }
            else
            {
                index = new BuildingShiftIndex();
                shiftIndices[reg] = index;
            }

            index.BeginRebuild();
            for (int i = 0; i < days.Count; i++)
            {
                var d = days[i];
                int idx = DayIndex(d.day);
                if (idx < 0) continue;
                int count = d.workShifts != null ? d.workShifts.Count : 0;
                index.SetDayHeader(idx, d.isOpen, count, d.workShifts);
                if (d.workShifts == null) continue;
                for (int j = 0; j < count; j++)
                {
                    var ws = d.workShifts[j];
                    if (ws == null) continue;
                    index.AddShift(idx, new IndexedShift
                    {
                        StartHour = ws.startingHour,
                        EndHour = ws.endingHour,
                        EmployeeId = ws.employeeId,
                        StationId = ws.itemInstanceId,
                        ShiftType = (int)ws.type,
                        RawShift = ws
                    });
                }
            }
            shiftIndexRebuilds++;
            return index;
        }

        private static VehicleInstance LookupVehicle(string vehicleId)
        {
            if (string.IsNullOrEmpty(vehicleId)) return null;
            var list = SaveGameManager.Current?.VehicleInstances;
            if (list == null) return null;
            if (ReferenceEquals(vehicleSource, list) && vehicleCount == list.Count &&
                vehicleCache.TryGetValue(vehicleId, out var entry) &&
                entry.Slot < list.Count && ReferenceEquals(list[entry.Slot], entry.Vehicle) &&
                entry.Vehicle != null && entry.Vehicle.id == vehicleId)
            {
                return entry.Vehicle;
            }
            vehicleCache.Clear();
            VehicleInstance found = null;
            for (int i = 0; i < list.Count; i++)
            {
                var v = list[i];
                if (v != null && v.id != null)
                {
                    vehicleCache[v.id] = (v, i);
                    if (v.id == vehicleId) found = v;
                }
            }
            vehicleSource = list;
            vehicleCount = list.Count;
            return found;
        }

        private static bool GetCurrentTaskPrefix(EmployeeInstance __instance, ref string __result)
        {
            if (!IndexQueryAllowed || __instance == null) return true;
            try
            {
                if (__instance.trainingSession != null) { __result = "myemployees_task_training"; return false; }
                if (__instance.isAbsent && !__instance.isReplaced) { __result = "myemployees_task_absent"; return false; }
                var reg = BuildingHelper.GetBuildingRegistration(__instance.assignedAddress);
                if (reg == null) { __result = null; return false; }
                if (__instance.HasSkill("ba:skill_deliverydriver"))
                {
                    if (reg is Warehouse wh && wh.vehicleSlots != null)
                    {
                        for (int i = 0; i < wh.vehicleSlots.Count; i++)
                        {
                            var slot = wh.vehicleSlots[i];
                            if (slot.employeeDriverId == __instance.id && !string.IsNullOrEmpty(slot.vehicleInstanceId))
                            {
                                var v = LookupVehicle(slot.vehicleInstanceId);
                                __result = v != null ? v.vehicleTypeName : null;
                                return false;
                            }
                        }
                    }
                    __result = null;
                    return false;
                }
                var index = GetOrBuildIndex(reg);
                if (index == null) return true;
                string stationId = index.GetFirstStationId(__instance.id);
                if (stationId != null && reg.itemInstances != null && reg.itemInstances.TryGetValue(stationId, out var item))
                    __result = item.itemName;
                else
                    __result = null;
                return false;
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Staffing GetCurrentTask index disabled: " + e.Message);
                return true;
            }
        }

        private static bool IsAssignedShiftPrefix(EmployeeInstance __instance, ref bool __result)
        {
            if (!IndexQueryAllowed || __instance == null) return true;
            try
            {
                if (!__instance.IsAssignedToAnyBusiness()) { __result = false; return false; }
                var reg = BuildingHelper.GetBuildingRegistration(__instance.assignedAddress);
                if (reg == null) { __result = false; return false; }
                if (__instance.HasSkill("ba:skill_deliverydriver"))
                {
                    __result = reg is Warehouse wh && wh.IsDriverAssignedToAnySlot(__instance);
                    return false;
                }
                var index = GetOrBuildIndex(reg);
                if (index == null) return true;
                __result = index.HasAnyShift(__instance.id);
                return false;
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Staffing IsAssignedToAnyWorkShift index disabled: " + e.Message);
                return true;
            }
        }

        private static bool GetHoursOnDayPrefix(EmployeeInstance __instance, ScheduleDay scheduleDay, ref int __result)
        {
            if (!IndexQueryAllowed || __instance == null || scheduleDay == null) return true;
            if (!scheduleDay.isOpen) { __result = 0; return false; }
            try
            {
                var reg = BuildingHelper.GetBuildingRegistration(__instance.assignedAddress);
                if (reg?.scheduleDays == null) return true;
                bool belongs = false;
                for (int i = 0; i < reg.scheduleDays.Count; i++)
                    if (ReferenceEquals(reg.scheduleDays[i], scheduleDay)) { belongs = true; break; }
                if (!belongs) return true;
                var index = GetOrBuildIndex(reg);
                int idx = DayIndex(scheduleDay.day);
                if (index == null || idx < 0) return true;
                __result = index.GetOpenDayHours(idx, __instance.id);
                return false;
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Staffing GetWorkingHoursOnDay index disabled: " + e.Message);
                return true;
            }
        }

        private static bool GetShiftNowPrefix(EmployeeInstance __instance, bool specificShiftType, WorkShiftType workShiftType, ref WorkShift __result)
        {
            if (!IndexQueryAllowed || __instance == null) return true;
            try
            {
                if (!__instance.IsEmployeeAvailable()) { __result = null; return false; }
                var reg = BuildingHelper.GetBuildingRegistration(__instance.assignedAddress);
                var index = GetOrBuildIndex(reg);
                if (index == null) return true;
                int idx = DayIndex(TimeHelper.GetDayOfWeek(SaveGameManager.Current.Day));
                if (idx < 0) { __result = null; return false; }
                __result = (WorkShift)index.FindEmployeeShiftAt(idx, __instance.id, SaveGameManager.Current.Hour, specificShiftType, (int)workShiftType);
                return false;
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Staffing GetWorkShiftAssignedInThisMoment index disabled: " + e.Message);
                return true;
            }
        }

        private static bool GetEmpAtStationPrefix(BuildingRegistration registration, string stationId, int hour, ref EmployeeInstance __result)
        {
            if (!IndexQueryAllowed || registration == null || string.IsNullOrEmpty(stationId)) return true;
            try
            {
                if (PlayerHelper.IsPlayerWorkingInEmployeeStation(stationId))
                {
                    __result = PlayerHelper.GetPlayerEmployeeInstance();
                    return false;
                }
                var index = GetOrBuildIndex(registration);
                if (index == null) return true;
                if (hour == -1) hour = SaveGameManager.Current.Hour;
                int idx = DayIndex(TimeHelper.GetDayOfWeek(SaveGameManager.Current.Day));
                if (idx < 0) { __result = null; return false; }
                string empId = index.FindStationEmployeeIdAt(idx, stationId, hour);
                if (empId == null) { __result = null; return false; }
                var found = EmployeeHelper.GetEmployeeById(empId, showError: false);
                __result = found != null && found.IsEmployeeAvailable() ? found : null;
                return false;
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Staffing GetEmployeeAtStationAndHour index disabled: " + e.Message);
                return true;
            }
        }

        // --- Indoor Workstation Optimizations (address filter + visual-only single-pass mesh merge) ---
        private static bool StationRegListenerPrefix(EmployeeStationController __instance, Address __0)
        {
            if (!Active || __instance == null || __0 == null || __0.IsUndefined()) return true;
            var current = __instance.BuildingContext?.Registration;
            if (current != null && current.Address != null && current.Address != __0)
            {
                stationBroadcastsFiltered++;
                return false;
            }
            return true;
        }

        private static void StationUpdateScopePrefix(out bool __state)
        {
            __state = insideStationUpdate;
            if (Active) insideStationUpdate = true;
        }

        private static Exception StationUpdateScopeFinalizer(bool __state, Exception __exception)
        {
            insideStationUpdate = __state;
            return __exception;
        }

        private static void SetAppearancePrefix(AppearanceSetter __instance, out bool __state)
        {
            __state = false;
            // Inside EmployeeStationController.UpdateEmployee, SetAppearance is immediately followed by
            // AssignEmployee -> SetEmployeeAppearance -> UpdateVisuals(uniform), which runs CombineMeshes() again.
            // Skip the redundant first mesh merge; UpdateVisuals runs the single final mesh merge.
            if (insideStationUpdate && Active && __instance != null && !__instance.skipMeshMerging)
            {
                __instance.skipMeshMerging = true;
                __state = true;
                meshMergesAvoided++;
            }
        }

        private static Exception SetAppearanceFinalizer(AppearanceSetter __instance, bool __state, Exception __exception)
        {
            if (__state && __instance != null) __instance.skipMeshMerging = false;
            return __exception;
        }

        // --- ScheduleAutoFiller Thread Priority & Serialization ---
        private static void AutoFillPrefix(out bool __state)
        {
            __state = false;
            if (!installed || !Enabled || Faulted) return;
            if (Thread.CurrentThread.ManagedThreadId == mainThreadId) return;
            try
            {
                if (Thread.CurrentThread.Priority > System.Threading.ThreadPriority.BelowNormal)
                    Thread.CurrentThread.Priority = System.Threading.ThreadPriority.BelowNormal;
                autoFillGate.Wait();
                __state = true;
            }
            catch { /* Never block or break vanilla autofiller if priority/gate fails. */ }
        }

        private static Exception AutoFillFinalizer(bool __state, Exception __exception)
        {
            if (__state)
            {
                try { autoFillGate.Release(); } catch { }
            }
            return __exception;
        }

        internal static void StartCity()
        {
            if (installed && Conflict())
            {
                Faulted = true;
                PerformanceMod.Log("Staffing optimization disabled: late foreign patch detected.");
            }
            shiftIndices.Clear();
            Interlocked.Increment(ref scheduleVersion);
            lastClearedVersion = Volatile.Read(ref scheduleVersion);
            vehicleCache.Clear();
            vehicleSource = null;
            vehicleCount = -1;
            insideStationUpdate = false;
            shiftIndexHits = shiftIndexRebuilds = stationBroadcastsFiltered = meshMergesAvoided = 0;
        }

        internal static void EndCity()
        {
            shiftIndices.Clear();
            Interlocked.Increment(ref scheduleVersion);
            lastClearedVersion = Volatile.Read(ref scheduleVersion);
            vehicleCache.Clear();
            vehicleSource = null;
            vehicleCount = -1;
            insideStationUpdate = false;
        }

        internal static void SetEnabled(bool value)
        {
            Enabled = value;
            if (!value)
            {
                shiftIndices.Clear();
                Interlocked.Increment(ref scheduleVersion);
            }
            PerformanceMod.Log("Staffing optimization requested=" + value + "; installed=" + installed + "; faulted=" + Faulted);
        }

        internal static void Describe(List<string> output)
        {
            output.Add("staffing_opt_requested=" + Enabled + "; installed=" + installed + "; faulted=" + Faulted +
                "; shift_index_hits=" + shiftIndexHits + "; shift_index_rebuilds=" + shiftIndexRebuilds +
                "; station_broadcasts_filtered=" + stationBroadcastsFiltered + "; mesh_merges_avoided=" + meshMergesAvoided);
        }
    }
}
