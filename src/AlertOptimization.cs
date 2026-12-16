using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Buildings.BuildingTypes.Shared.Dirtiness;
using Buildings.Office.Headquarters;
using Entities;
using Extensions;
using HarmonyLib;
using Helpers;
using Streets;
using UI;
using UI.Tasks;
using UnityEngine;

namespace CityPerformance
{
    // Fixes O(T^2 log T) sorting in TasksUI.SortTodoTasks, avoids redundant TMP text rebuilds
    // on unchanged DirtyFloors alerts, scopes CheckForCompletedTodoTasks to the actual
    // GameEvents that fired since the last frame, and indexes HrManagerHelper.GetPlanFromId.
    internal static class AlertOptimization
    {
        internal static volatile bool Enabled = true, Faulted;
        private static bool installed;
        private static MethodInfo mSort, mUpdateTask, mLateUpdate, mCheckTasks, mGetHrPlan;
        private static FieldInfo fTasksGroup, fUnsorted, fGameEventsLastFrame, fForceCheck;
        private static readonly Dictionary<string, TodoTask> taskById = new Dictionary<string, TodoTask>(StringComparer.Ordinal);
        private static readonly Dictionary<string, (HrManagerPlan Plan, int Slot)> hrPlanById = new Dictionary<string, (HrManagerPlan, int)>(StringComparer.Ordinal);
        private static List<HrManagerPlan> hrPlanSource;
        private static int hrPlanCount = -1;
        private static AlertCategoryMask activeEventMask = AlertCategoryMask.All;
        private static bool scopedCheckActive;
        private static long sortsSaved, checksSkipped, dirtyTextSkipped, hrLookupsIndexed;

        internal static void Install()
        {
            installed = false;
            Faulted = false;
            try
            {
                if (!PerformanceMod.Verified)
                {
                    PerformanceMod.Log("Not active: alert optimization (game version gate off).");
                    return;
                }
                var tasksType = typeof(TasksUI);
                mSort = AccessTools.DeclaredMethod(tasksType, "SortTodoTasks", Type.EmptyTypes);
                mUpdateTask = AccessTools.DeclaredMethod(tasksType, "UpdateTodoTask", new[] { typeof(TodoTask), typeof(Enums.Priority) });
                mLateUpdate = AccessTools.DeclaredMethod(tasksType, "LateUpdate", Type.EmptyTypes);
                mCheckTasks = AccessTools.DeclaredMethod(tasksType, "CheckForCompletedTodoTasks", Type.EmptyTypes);
                mGetHrPlan = AccessTools.DeclaredMethod(typeof(HrManagerHelper), "GetPlanFromId", new[] { typeof(string) });
                fTasksGroup = AccessTools.Field(tasksType, "_tasksGroup");
                fUnsorted = AccessTools.Field(tasksType, "UnsortedTaskUIElements");
                fGameEventsLastFrame = AccessTools.Field(tasksType, "_gameEventsLastFrame");
                fForceCheck = AccessTools.Field(tasksType, "forceCheckForCompletedTodoTasks");
                if (new object[] { mSort, mUpdateTask, mLateUpdate, mCheckTasks, mGetHrPlan, fTasksGroup, fUnsorted, fGameEventsLastFrame, fForceCheck }.Any(x => x == null))
                {
                    PerformanceMod.Log("Not active: alert optimization (TasksUI/HrManagerHelper layout changed).");
                    return;
                }
                if (Conflict())
                {
                    PerformanceMod.Log("Not active: alert optimization (conflicting patch).");
                    return;
                }
                PerformanceMod.Harmony.Patch(mSort, prefix: new HarmonyMethod(typeof(AlertOptimization), nameof(SortTodoTasksPrefix)));
                PerformanceMod.Harmony.Patch(mUpdateTask, prefix: new HarmonyMethod(typeof(AlertOptimization), nameof(UpdateTodoTaskPrefix)));
                PerformanceMod.Harmony.Patch(mLateUpdate, prefix: new HarmonyMethod(typeof(AlertOptimization), nameof(LateUpdatePrefix)),
                    finalizer: new HarmonyMethod(typeof(AlertOptimization), nameof(LateUpdateFinalizer)));
                PerformanceMod.Harmony.Patch(mCheckTasks, prefix: new HarmonyMethod(typeof(AlertOptimization), nameof(CheckCompletedPrefix)));
                PerformanceMod.Harmony.Patch(mGetHrPlan, prefix: new HarmonyMethod(typeof(AlertOptimization), nameof(GetHrPlanPrefix)));
                installed = true;
                PerformanceMod.Log("Active: TasksUI O(T log T) sort, event-scoped alert checks, and O(1) HR plan lookup; defaults on.");
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Not active: alert optimization: " + e.Message);
            }
        }

        private static bool Conflict()
        {
            foreach (var m in new[] { mSort, mUpdateTask, mLateUpdate, mCheckTasks, mGetHrPlan })
            {
                if (m == null) return true;
                var info = Harmony.GetPatchInfo(m);
                if (info != null && info.Owners.Any(o => o != PerformanceMod.Id)) return true;
            }
            return false;
        }

        private static bool Active => installed && Enabled && !Faulted && PerformanceMod.Loaded && CityEntry.Ready;

        private static bool SortTodoTasksPrefix(TasksUI __instance)
        {
            if (!Active) return true;
            try
            {
                var group = (Transform)fTasksGroup.GetValue(__instance);
                if (!group) return false;
                var game = SaveGameManager.Current;
                if (game == null || game.TodoTasks == null) return true;
                var elements = (List<Transform>)fUnsorted.GetValue(null);
                elements.Clear();
                taskById.Clear();
                var tasks = game.TodoTasks;
                for (int i = 0; i < tasks.Count; i++)
                {
                    var t = tasks[i];
                    if (t != null && t.id != null) taskById[t.id] = t;
                }
                // Keep leading header/template children (e.g. Headline) in place ahead of task rows;
                // fall back to vanilla if an unrecognized non-task child appears interleaved after a task.
                bool seenTask = false;
                for (int i = 0; i < group.childCount; i++)
                {
                    var child = group.GetChild(i);
                    if (taskById.ContainsKey(child.name))
                    {
                        seenTask = true;
                        elements.Add(child);
                    }
                    else if (seenTask)
                    {
                        return true;
                    }
                }
                if (elements.Count <= 1) return false;

                Comparison<Transform> comparison = (a, b) =>
                {
                    var ta = taskById[a.name];
                    var tb = taskById[b.name];
                    int scoreA = (int)ta.priority * 100 + ta.priorityOffset;
                    int scoreB = (int)tb.priority * 100 + tb.priorityOffset;
                    int cmp = scoreB.CompareTo(scoreA);
                    return cmp == 0 ? Comparer<Address>.Default.Compare(ta.address, tb.address) : cmp;
                };

                if (AlertCore.IsAlreadySorted(elements, comparison))
                {
                    sortsSaved++;
                    return false;
                }
                elements.Sort(comparison);
                for (int i = 0; i < elements.Count; i++) elements[i].SetAsLastSibling();
                return false;
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Alert sort optimization disabled: " + e.Message);
                return true;
            }
        }

        private static bool UpdateTodoTaskPrefix(TodoTask task, Enums.Priority newPriority)
        {
            if (!Active || task == null) return true;
            // DirtyFloors description text is static ("alert_dirty_floors"); when priority did not change,
            // calling SetData only forces a useless TMP text/layout rebuild every single event.
            if (task.type == TodoTaskType.DirtyFloors && task.priority == newPriority)
            {
                dirtyTextSkipped++;
                return false;
            }
            return true;
        }

        private static void LateUpdatePrefix(TasksUI __instance)
        {
            scopedCheckActive = false;
            activeEventMask = AlertCategoryMask.All;
            if (!Active) return;
            try
            {
                var events = (HashSet<string>)fGameEventsLastFrame.GetValue(__instance);
                bool forced = (bool)fForceCheck.GetValue(__instance);
                activeEventMask = AlertCore.CategoriesForEvents(events, forced);
                scopedCheckActive = true;
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Alert event router disabled: " + e.Message);
            }
        }

        private static Exception LateUpdateFinalizer(Exception __exception)
        {
            scopedCheckActive = false;
            activeEventMask = AlertCategoryMask.All;
            return __exception;
        }

        private static bool CheckCompletedPrefix(TasksUI __instance)
        {
            if (!Active || !scopedCheckActive) return true;
            if (activeEventMask == AlertCategoryMask.All) return true;
            try
            {
                var game = SaveGameManager.Current;
                if (game == null || game.TodoTasks == null) return true;
                fForceCheck.SetValue(__instance, false);
                var tasks = game.TodoTasks;
                if (tasks.Count == 0 || activeEventMask == AlertCategoryMask.None)
                {
                    checksSkipped++;
                    return false;
                }

                // Check if ANY active TodoTask falls inside the affected event categories.
                // If none do (e.g. moneychange when there are no UnpaidLicensingFees/PayTaxes tasks),
                // skip the entire copy/sort/scan pass cleanly!
                bool anyRelevant = false;
                for (int i = 0; i < tasks.Count; i++)
                {
                    var cat = CategoryFor(tasks[i].type);
                    if ((cat & activeEventMask) != 0)
                    {
                        anyRelevant = true;
                        break;
                    }
                }
                if (!anyRelevant)
                {
                    checksSkipped++;
                    return false;
                }

                var subset = new List<TodoTask>();
                for (int i = 0; i < tasks.Count; i++)
                {
                    var t = tasks[i];
                    if ((CategoryFor(t.type) & activeEventMask) != 0)
                    {
                        if (!IsHandledTaskType(t.type)) return true;
                        subset.Add(t);
                    }
                }
                if (subset.Count == tasks.Count) return true;

                subset.Sort((a, b) => Comparer<Address>.Default.Compare(a.address, b.address));
                checksSkipped += tasks.Count - subset.Count;
                for (int i = 0; i < subset.Count; i++) EvaluateSingleTask(__instance, subset[i]);
                return false;
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Alert scoped check disabled: " + e.Message);
                return true;
            }
        }

        private static AlertCategoryMask CategoryFor(TodoTaskType type)
        {
            switch (type)
            {
                case TodoTaskType.LowStock:
                case TodoTaskType.EmptyStock:
                case TodoTaskType.NoProducers:
                    return AlertCategoryMask.Stock;
                case TodoTaskType.MissingRequiredItem:
                case TodoTaskType.MissingRequiredItemCount:
                case TodoTaskType.MissingSchedule:
                case TodoTaskType.BusinessTemporarilyClosed:
                    return AlertCategoryMask.Building;
                case TodoTaskType.MissingEmployee:
                case TodoTaskType.EmployeeUnassigned:
                case TodoTaskType.EmployeeIdle:
                case TodoTaskType.TheaterHasNoActors:
                    return AlertCategoryMask.Employee;
                case TodoTaskType.DirtyFloors:
                    return AlertCategoryMask.Cleanliness;
                case TodoTaskType.UnpaidLicensingFees:
                case TodoTaskType.PayTaxes:
                    return AlertCategoryMask.Money;
                case TodoTaskType.LowHunger:
                case TodoTaskType.LowHealth:
                    return AlertCategoryMask.PlayerNeed;
                default:
                    return AlertCategoryMask.All;
            }
        }

        private static bool IsHandledTaskType(TodoTaskType type)
        {
            switch (type)
            {
                case TodoTaskType.LowStock:
                case TodoTaskType.EmptyStock:
                case TodoTaskType.MissingRequiredItem:
                case TodoTaskType.MissingRequiredItemCount:
                case TodoTaskType.MissingSchedule:
                case TodoTaskType.MissingEmployee:
                case TodoTaskType.NoProducers:
                case TodoTaskType.DirtyFloors:
                case TodoTaskType.EmployeeUnassigned:
                case TodoTaskType.TheaterHasNoActors:
                case TodoTaskType.EmployeeIdle:
                case TodoTaskType.BusinessTemporarilyClosed:
                case TodoTaskType.UnpaidLicensingFees:
                    return true;
                default:
                    return false;
            }
        }

        private static void EvaluateSingleTask(TasksUI ui, TodoTask item)
        {
            BuildingRegistration reg = (item.address != null && !item.address.IsUndefined())
                ? BuildingHelper.GetBuildingRegistration(item.address) : null;
            switch (item.type)
            {
                case TodoTaskType.LowStock:
                    if (reg == null || !reg.itemInstances.TryGetValue(item.itemInstanceId, out var lowItem))
                    { ui.CompleteTodoTask(item); return; }
                    var lowStock = lowItem.GetStockInstance();
                    if (string.IsNullOrEmpty(lowStock.itemName) ||
                        (lowStock.ItemCached.HasTag(BigAmbitions.Tags.TagRef.Itemtag.isbag) && !BusinessTypeHelper.GetData(reg).HasTag(BigAmbitions.Tags.TagRef.Businesstag.customersneedpaperbags)) ||
                        (float)(lowStock.amount + BuildingHelper.CountTotalResourcesInStock(reg, lowStock.itemName, includeProducers: false, includePallets: false)) > (float)lowStock.GetMaxStockCapacity(lowItem) * 0.25f)
                        ui.CompleteTodoTask(item);
                    return;
                case TodoTaskType.EmptyStock:
                    if (reg == null || !reg.itemInstances.TryGetValue(item.itemInstanceId, out var emptyItem))
                    { ui.CompleteTodoTask(item); return; }
                    if (emptyItem.ItemCached.HasTag(BigAmbitions.Tags.TagRef.Itemtag.isbag) && !BusinessTypeHelper.GetData(reg).HasTag(BigAmbitions.Tags.TagRef.Businesstag.customersneedpaperbags))
                    { ui.CompleteTodoTask(item); return; }
                    var emptyStock = emptyItem.GetStockInstance();
                    if (emptyStock.amount > 0 || BuildingHelper.HasResourcesInStock(reg.Address, emptyStock.itemName, includeProducers: false, includePallets: false))
                        ui.CompleteTodoTask(item);
                    return;
                case TodoTaskType.MissingRequiredItem:
                case TodoTaskType.MissingRequiredItemCount:
                    if (BusinessHelper.IsRequirementMet(reg, item.businessRequirement)) ui.CompleteTodoTask(item);
                    return;
                case TodoTaskType.MissingSchedule:
                    if (reg == null || reg.scheduleDays.Exists(x => x.isOpen)) ui.CompleteTodoTask(item);
                    return;
                case TodoTaskType.MissingEmployee:
                    if (reg == null || !BusinessHelper.IsMissingEmployeeAlertNeeded(reg)) ui.CompleteTodoTask(item);
                    return;
                case TodoTaskType.NoProducers:
                    if (BusinessHelper.IsThereAtLeastOnePrimaryProduct(reg)) ui.CompleteTodoTask(item);
                    return;
                case TodoTaskType.DirtyFloors:
                    if (reg == null) { ui.CompleteTodoTask(item); return; }
                    float cleanliness = reg.GetCleanliness();
                    if (Mathf.CeilToInt(cleanliness) >= 90) { ui.CompleteTodoTask(item); return; }
                    var states = Buildings.BuildingTypes.Shared.Dirtiness.BuildingCleanlinessHelper.FloorTileCleanlinessStates;
                    Enums.Priority newPriority = !(cleanliness > states[0]) ? (cleanliness > states[1] ? Enums.Priority.Medium : Enums.Priority.High) : Enums.Priority.Low;
                    if (newPriority != item.priority) ui.UpdateTodoTask(item, newPriority);
                    return;
                case TodoTaskType.EmployeeUnassigned:
                    var empUnassigned = EmployeeHelper.GetEmployeeById(item.employeeId);
                    if (empUnassigned == null || empUnassigned.IsAssignedToAnyBusiness() || empUnassigned.trainingSession != null) ui.CompleteTodoTask(item);
                    return;
                case TodoTaskType.TheaterHasNoActors:
                    if (reg == null || !BusinessHelper.ShouldWarnTheaterHasNoActors(reg)) ui.CompleteTodoTask(item);
                    return;
                case TodoTaskType.EmployeeIdle:
                    var empIdle = EmployeeHelper.GetEmployeeById(item.employeeId);
                    if (empIdle == null || empIdle.trainingSession != null || !empIdle.IsAssignedToAnyBusiness() || empIdle.IsAssignedToAnyWorkShift()) ui.CompleteTodoTask(item);
                    return;
                case TodoTaskType.BusinessTemporarilyClosed:
                    if (reg == null || !reg.temporarilyClosed) ui.CompleteTodoTask(item);
                    return;
                case TodoTaskType.UnpaidLicensingFees:
                    if (reg == null || SaveGameManager.Current.paidLicensingFeesToday.Exists(p => p.Item1 == reg.Address)) ui.CompleteTodoTask(item);
                    return;
            }
        }

        private static bool GetHrPlanPrefix(string planId, ref HrManagerPlan __result)
        {
            if (!Active) return true;
            if (string.IsNullOrEmpty(planId)) { __result = null; return false; }
            try
            {
                var plans = SaveGameManager.Current?.hrManagerPlans;
                if (plans == null) return true;
                if (ReferenceEquals(hrPlanSource, plans) && hrPlanCount == plans.Count &&
                    hrPlanById.TryGetValue(planId, out var entry) &&
                    entry.Slot < plans.Count && ReferenceEquals(plans[entry.Slot], entry.Plan) &&
                    entry.Plan != null && entry.Plan.id == planId)
                {
                    hrLookupsIndexed++;
                    __result = entry.Plan;
                    return false;
                }
                hrPlanById.Clear();
                HrManagerPlan found = null;
                for (int i = 0; i < plans.Count; i++)
                {
                    var p = plans[i];
                    if (p != null && p.id != null)
                    {
                        hrPlanById[p.id] = (p, i);
                        if (p.id == planId) found = p;
                    }
                }
                hrPlanSource = plans;
                hrPlanCount = plans.Count;
                hrLookupsIndexed++;
                __result = found;
                return false;
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("HR plan lookup index disabled: " + e.Message);
                return true;
            }
        }

        internal static void StartCity()
        {
            if (installed && Conflict())
            {
                Faulted = true;
                PerformanceMod.Log("Alert optimization disabled: late foreign patch detected.");
            }
            taskById.Clear();
            hrPlanById.Clear();
            hrPlanSource = null;
            hrPlanCount = -1;
            scopedCheckActive = false;
            activeEventMask = AlertCategoryMask.All;
            sortsSaved = checksSkipped = dirtyTextSkipped = hrLookupsIndexed = 0;
        }

        internal static void EndCity()
        {
            taskById.Clear();
            hrPlanById.Clear();
            hrPlanSource = null;
            hrPlanCount = -1;
            scopedCheckActive = false;
        }

        internal static void Describe(List<string> output)
        {
            output.Add("alerts_opt_requested=" + Enabled + "; installed=" + installed + "; faulted=" + Faulted +
                "; sorts_saved=" + sortsSaved + "; task_checks_skipped=" + checksSkipped +
                "; dirty_text_skipped=" + dirtyTextSkipped + "; hr_indexed_lookups=" + hrLookupsIndexed);
        }
    }
}
