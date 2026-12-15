using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using UnityEngine;

namespace CityPerformance
{
    // Accelerates MyEmployees, BizMan Schedule, HQ plans, hourly employee shift lookups,
    // indoor EmployeeStationController shift-change/entry spawning (address filter, single-pass
    // mesh merge, and per-frame spawn budget), and lowers ScheduleAutoFiller worker thread priority.
    internal static class StaffingOptimization
    {
        internal static volatile bool Enabled = true, Faulted;
        private static bool installed;
        private static int mainThreadId;

        private static MethodInfo mGetCurrentTask, mIsAssignedShift, mGetHoursOnDay, mGetShiftNow, mGetEmpAtStation;
        private static MethodInfo mAddShift, mRemoveShift, mRemoveMatch, mEditShift, mMoveShift, mResetReg, mResetDays, mApplyAutoFill;
        private static MethodInfo mStationRegListener, mStationUpdateEmp, mSetAppearance, mAutoFillRun;
        private static MethodInfo mStationShouldUpdate, mStationIsBuildingAvail, mStationGetShift, mStationIsScheduled;

        private static readonly Dictionary<BuildingRegistration, BuildingShiftIndex> shiftIndices = new Dictionary<BuildingRegistration, BuildingShiftIndex>();
        private static readonly Dictionary<string, VehicleInstance> vehicleCache = new Dictionary<string, VehicleInstance>(StringComparer.Ordinal);
        private static List<VehicleInstance> vehicleSource;
        private static int vehicleCount = -1;

        private static readonly StationSpawnQueue spawnQueue = new StationSpawnQueue(2, 2.0);
        private static bool insideStationUpdate, bypassingStationBudget;
        private static readonly SemaphoreSlim autoFillGate = new SemaphoreSlim(1, 1);

        private static long shiftIndexHits, shiftIndexRebuilds, stationBroadcastsFiltered, stationSpawnsDeferred, meshMergesAvoided;

        internal static void Install()
        {
            installed = false;
            Faulted = false;
            mainThreadId = Thread.CurrentThread.ManagedThreadId;
            try
            {
                if (!PerformanceMod.Verified)
                {
                    PerformanceMod.Log("Not active: staffing optimization (unverified build).");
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

                var station = typeof(EmployeeStationController);
                mStationRegListener = AccessTools.DeclaredMethod(station, "OnBuildingRegistrationListener", new[] { typeof(Address) });
                mStationUpdateEmp = AccessTools.DeclaredMethod(station, "UpdateEmployee", new[] { typeof(bool) });
                mStationShouldUpdate = AccessTools.DeclaredMethod(station, "ShouldUpdateEmployee", Type.EmptyTypes);
                mStationIsBuildingAvail = AccessTools.DeclaredMethod(station, "IsBuildingAvailableForThisStation", Type.EmptyTypes);
                mStationGetShift = AccessTools.DeclaredMethod(station, "GetEmployeeWorkShift", Type.EmptyTypes);
                mStationIsScheduled = AccessTools.DeclaredMethod(station, "IsThereAnEmployeeScheduledAndAvailable", new[] { typeof(WorkShift), typeof(EmployeeInstance) });
                mSetAppearance = AccessTools.DeclaredMethod(typeof(AppearanceSetter), "SetAppearance", new[] { typeof(CharacterData) });
                mAutoFillRun = AccessTools.DeclaredMethod(typeof(ScheduleAutoFiller), "FillWithEmployees", Type.EmptyTypes);

                var required = new[] { mGetCurrentTask, mIsAssignedShift, mGetHoursOnDay, mGetShiftNow, mGetEmpAtStation,
                    mAddShift, mRemoveShift, mRemoveMatch, mEditShift, mMoveShift, mResetReg, mResetDays, mApplyAutoFill,
                    mStationRegListener, mStationUpdateEmp, mStationShouldUpdate, mStationIsBuildingAvail, mStationGetShift, mStationIsScheduled,
                    mSetAppearance, mAutoFillRun };
                if (required.Any(m => m == null))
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

                // Shift mutation invalidators
                var invAll = new HarmonyMethod(typeof(StaffingOptimization), nameof(InvalidateAllShiftIndices));
                PerformanceMod.Harmony.Patch(mAddShift, postfix: invAll);
                PerformanceMod.Harmony.Patch(mRemoveShift, postfix: invAll);
                PerformanceMod.Harmony.Patch(mRemoveMatch, postfix: invAll);
                PerformanceMod.Harmony.Patch(mEditShift, postfix: invAll);
                PerformanceMod.Harmony.Patch(mMoveShift, postfix: invAll);
                PerformanceMod.Harmony.Patch(mResetReg, postfix: new HarmonyMethod(typeof(StaffingOptimization), nameof(InvalidateBuildingShiftIndex)));
                PerformanceMod.Harmony.Patch(mResetDays, postfix: new HarmonyMethod(typeof(StaffingOptimization), nameof(InvalidateBuildingShiftIndex)));
                PerformanceMod.Harmony.Patch(mApplyAutoFill, postfix: invAll);

                // Indoor workstation optimizations
                PerformanceMod.Harmony.Patch(mStationRegListener, prefix: new HarmonyMethod(typeof(StaffingOptimization), nameof(StationRegListenerPrefix)));
                PerformanceMod.Harmony.Patch(mStationUpdateEmp,
                    prefix: new HarmonyMethod(typeof(StaffingOptimization), nameof(StationUpdatePrefix)),
                    finalizer: new HarmonyMethod(typeof(StaffingOptimization), nameof(StationUpdateFinalizer)));
                PerformanceMod.Harmony.Patch(mSetAppearance,
                    prefix: new HarmonyMethod(typeof(StaffingOptimization), nameof(SetAppearancePrefix)),
                    finalizer: new HarmonyMethod(typeof(StaffingOptimization), nameof(SetAppearanceFinalizer)));

                // ScheduleAutoFiller background thread priority & serialization
                PerformanceMod.Harmony.Patch(mAutoFillRun,
                    prefix: new HarmonyMethod(typeof(StaffingOptimization), nameof(AutoFillPrefix)),
                    finalizer: new HarmonyMethod(typeof(StaffingOptimization), nameof(AutoFillFinalizer)));

                installed = true;
                PerformanceMod.Log("Active: BuildingShiftIndex cache, indoor workstation spawn budget + single-pass mesh merge + address filter, and BelowNormal ScheduleAutoFiller; defaults on.");
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Not active: staffing optimization: " + e.Message);
            }
        }

        private static bool Conflict()
        {
            foreach (var m in new[] { mGetCurrentTask, mIsAssignedShift, mGetHoursOnDay, mGetShiftNow, mGetEmpAtStation, mStationRegListener, mStationUpdateEmp, mSetAppearance, mAutoFillRun })
            {
                if (m == null) return true;
                var info = Harmony.GetPatchInfo(m);
                if (info != null && info.Owners.Any(o => o != PerformanceMod.Id)) return true;
            }
            return false;
        }

        private static bool Active => installed && Enabled && !Faulted && PerformanceMod.Loaded && CityEntry.Ready && Thread.CurrentThread.ManagedThreadId == mainThreadId;

        private static int DayIndex(DayOfWeekOrdered day)
        {
            int idx = (int)day - 1;
            return idx >= 0 && idx < 7 ? idx : -1;
        }

        private static BuildingShiftIndex GetOrBuildIndex(BuildingRegistration reg)
        {
            if (reg?.scheduleDays == null) return null;
            var days = reg.scheduleDays;
            if (shiftIndices.TryGetValue(reg, out var index))
            {
                bool valid = true;
                for (int i = 0; i < days.Count; i++)
                {
                    var d = days[i];
                    int idx = DayIndex(d.day);
                    if (idx < 0 || !index.MatchesDayHeader(idx, d.isOpen, d.workShifts != null ? d.workShifts.Count : 0))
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
                index.SetDayHeader(idx, d.isOpen, count);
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

        private static void InvalidateAllShiftIndices()
        {
            if (Thread.CurrentThread.ManagedThreadId == mainThreadId) shiftIndices.Clear();
        }

        private static void InvalidateBuildingShiftIndex(BuildingRegistration __instance)
        {
            if (__instance != null && Thread.CurrentThread.ManagedThreadId == mainThreadId) shiftIndices.Remove(__instance);
        }

        private static VehicleInstance LookupVehicle(string vehicleId)
        {
            if (string.IsNullOrEmpty(vehicleId)) return null;
            var list = SaveGameManager.Current?.VehicleInstances;
            if (list == null) return null;
            if (!ReferenceEquals(vehicleSource, list) || vehicleCount != list.Count)
            {
                vehicleCache.Clear();
                for (int i = 0; i < list.Count; i++)
                {
                    var v = list[i];
                    if (v != null && v.id != null) vehicleCache[v.id] = v;
                }
                vehicleSource = list;
                vehicleCount = list.Count;
            }
            if (vehicleCache.TryGetValue(vehicleId, out var found)) return found;
            for (int i = 0; i < list.Count; i++)
                if (list[i] != null && list[i].id == vehicleId) { vehicleCache[vehicleId] = list[i]; return list[i]; }
            return null;
        }

        private static bool GetCurrentTaskPrefix(EmployeeInstance __instance, ref string __result)
        {
            if (!Active || __instance == null) return true;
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
            if (!Active || __instance == null) return true;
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
            if (!Active || __instance == null || scheduleDay == null) return true;
            if (!scheduleDay.isOpen) { __result = 0; return false; }
            try
            {
                var reg = BuildingHelper.GetBuildingRegistration(__instance.assignedAddress);
                if (reg?.scheduleDays == null) return true;
                // Only use cached index if scheduleDay is the building's real ScheduleDay instance (not a simulated clone!).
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
            if (!Active || __instance == null) return true;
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
            if (!Active || registration == null || string.IsNullOrEmpty(stationId)) return true;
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

        // --- Indoor Workstation Optimizations ---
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

        private static bool StationUpdatePrefix(EmployeeStationController __instance, bool isNewHour, out long __state)
        {
            __state = 0;
            if (!Active || __instance == null) return true;
            if (bypassingStationBudget)
            {
                insideStationUpdate = true;
                return true;
            }
            try
            {
                // Only defer when this call will actually instantiate a new 3D character prefab!
                // Unassigning, no-op updates, or player-occupied stations execute immediately.
                if (!(bool)mStationShouldUpdate.Invoke(__instance, null)) return true;
                if (!(bool)mStationIsBuildingAvail.Invoke(__instance, null)) return true;
                var shift = (WorkShift)mStationGetShift.Invoke(__instance, null);
                var nextEmp = EmployeeHelper.GetEmployeeById(shift?.employeeId, showError: false);
                bool willSpawn = (bool)mStationIsScheduled.Invoke(null, new object[] { shift, nextEmp }) &&
                    (__instance.employee == null || (!__instance.employee.isPlayer && __instance.employee.employeeInstance != null && shift.employeeId != __instance.employee.employeeInstance.id));
                if (!willSpawn) return true;

                int frame = Time.frameCount;
                if (spawnQueue.CanRunImmediate(frame))
                {
                    __state = Stopwatch.GetTimestamp();
                    insideStationUpdate = true;
                    return true;
                }
                spawnQueue.Enqueue(__instance.GetInstanceID(), isNewHour, __instance);
                stationSpawnsDeferred++;
                return false;
            }
            catch (Exception e)
            {
                Faulted = true;
                spawnQueue.Clear();
                PerformanceMod.Log("Workstation spawn budget disabled: " + e.Message);
                return true;
            }
        }

        private static Exception StationUpdateFinalizer(long __state, Exception __exception)
        {
            insideStationUpdate = false;
            if (__state != 0)
            {
                double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
                spawnQueue.RecordImmediate(Time.frameCount, ms);
            }
            return __exception;
        }

        private static void SetAppearancePrefix(AppearanceSetter __instance, out bool __state)
        {
            __state = false;
            // Inside EmployeeStationController.UpdateEmployee, SetAppearance is immediately followed by
            // AssignEmployee -> SetEmployeeAppearance -> UpdateVisuals(uniform), which runs CombineMeshes() again.
            // Skip the redundant first mesh merge; UpdateVisuals runs the single final mesh merge.
            if (insideStationUpdate && __instance != null && !__instance.skipMeshMerging)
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

        internal static void Tick()
        {
            if (spawnQueue.PendingCount == 0) return;
            if (!BuildingManager.IsInsideBuilding || UI.Load.LoadScene.isLoading || !Active)
            {
                spawnQueue.Clear();
                return;
            }
            int frame = Time.frameCount;
            while (spawnQueue.TryDequeue(frame, out var entry))
            {
                var station = entry.Owner as EmployeeStationController;
                if (station == null || !station.isActiveAndEnabled) continue;
                long start = Stopwatch.GetTimestamp();
                bypassingStationBudget = true;
                try { station.UpdateEmployee(entry.IsNewHour); }
                finally
                {
                    bypassingStationBudget = false;
                    double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                    spawnQueue.Account(frame, ms);
                }
            }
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
            shiftIndices.Clear();
            vehicleCache.Clear();
            vehicleSource = null;
            vehicleCount = -1;
            spawnQueue.Clear();
            insideStationUpdate = false;
            bypassingStationBudget = false;
            shiftIndexHits = shiftIndexRebuilds = stationBroadcastsFiltered = stationSpawnsDeferred = meshMergesAvoided = 0;
        }

        internal static void EndCity()
        {
            shiftIndices.Clear();
            vehicleCache.Clear();
            vehicleSource = null;
            vehicleCount = -1;
            spawnQueue.Clear();
            insideStationUpdate = false;
            bypassingStationBudget = false;
        }

        internal static void SetEnabled(bool value)
        {
            Enabled = value;
            if (!value)
            {
                shiftIndices.Clear();
                spawnQueue.Clear();
            }
            PerformanceMod.Log("Staffing optimization requested=" + value + "; installed=" + installed + "; faulted=" + Faulted);
        }

        internal static void Describe(List<string> output)
        {
            output.Add("staffing_opt_requested=" + Enabled + "; installed=" + installed + "; faulted=" + Faulted +
                "; shift_index_hits=" + shiftIndexHits + "; shift_index_rebuilds=" + shiftIndexRebuilds +
                "; station_broadcasts_filtered=" + stationBroadcastsFiltered + "; station_spawns_deferred=" + stationSpawnsDeferred +
                "; mesh_merges_avoided=" + meshMergesAvoided);
        }
    }
}
