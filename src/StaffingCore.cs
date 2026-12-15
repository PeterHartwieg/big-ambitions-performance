using System;
using System.Collections.Generic;

namespace CityPerformance
{
    // Pure, Unity-free shift lookup index and indoor workstation spawn budget queue.
    public struct IndexedShift
    {
        public int StartHour;
        public int EndHour;
        public string EmployeeId;
        public string StationId;
        public int ShiftType;
        public object RawShift;
    }

    public sealed class BuildingShiftIndex
    {
        private sealed class EmployeeSummary
        {
            public string FirstStationId;
            public int ShiftCount;
            public readonly int[] OpenHoursByDay = new int[7];
        }

        private readonly Dictionary<string, EmployeeSummary> byEmployee = new Dictionary<string, EmployeeSummary>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<IndexedShift>>[] byEmployeeDay = new Dictionary<string, List<IndexedShift>>[7];
        private readonly Dictionary<string, List<IndexedShift>>[] byStationDay = new Dictionary<string, List<IndexedShift>>[7];
        private readonly bool[] dayOpen = new bool[7];
        private readonly int[] dayShiftCount = new int[7];
        private readonly object[] dayShiftList = new object[7];

        public BuildingShiftIndex()
        {
            for (int i = 0; i < 7; i++)
            {
                byEmployeeDay[i] = new Dictionary<string, List<IndexedShift>>(StringComparer.Ordinal);
                byStationDay[i] = new Dictionary<string, List<IndexedShift>>(StringComparer.Ordinal);
            }
        }

        public void BeginRebuild()
        {
            byEmployee.Clear();
            for (int i = 0; i < 7; i++)
            {
                byEmployeeDay[i].Clear();
                byStationDay[i].Clear();
                dayOpen[i] = false;
                dayShiftCount[i] = 0;
                dayShiftList[i] = null;
            }
        }

        public void SetDayHeader(int dayIndex, bool isOpen, int shiftCount, object shiftListRef = null)
        {
            if (dayIndex < 0 || dayIndex >= 7) return;
            dayOpen[dayIndex] = isOpen;
            dayShiftCount[dayIndex] = shiftCount;
            dayShiftList[dayIndex] = shiftListRef;
        }

        public void AddShift(int dayIndex, IndexedShift shift)
        {
            if (dayIndex < 0 || dayIndex >= 7) return;
            if (!string.IsNullOrEmpty(shift.EmployeeId))
            {
                if (!byEmployee.TryGetValue(shift.EmployeeId, out var summary))
                {
                    summary = new EmployeeSummary { FirstStationId = shift.StationId };
                    byEmployee[shift.EmployeeId] = summary;
                }
                summary.ShiftCount++;
                if (dayOpen[dayIndex])
                    summary.OpenHoursByDay[dayIndex] += Math.Max(0, shift.EndHour - shift.StartHour);

                if (!byEmployeeDay[dayIndex].TryGetValue(shift.EmployeeId, out var empShifts))
                {
                    empShifts = new List<IndexedShift>(2);
                    byEmployeeDay[dayIndex][shift.EmployeeId] = empShifts;
                }
                empShifts.Add(shift);
            }
            if (!string.IsNullOrEmpty(shift.StationId))
            {
                if (!byStationDay[dayIndex].TryGetValue(shift.StationId, out var stShifts))
                {
                    stShifts = new List<IndexedShift>(2);
                    byStationDay[dayIndex][shift.StationId] = stShifts;
                }
                stShifts.Add(shift);
            }
        }

        public bool MatchesDayHeader(int dayIndex, bool isOpen, int shiftCount, object shiftListRef = null)
        {
            if (dayIndex < 0 || dayIndex >= 7) return false;
            return dayOpen[dayIndex] == isOpen && dayShiftCount[dayIndex] == shiftCount && ReferenceEquals(dayShiftList[dayIndex], shiftListRef);
        }

        public bool HasAnyShift(string employeeId)
        {
            return !string.IsNullOrEmpty(employeeId) && byEmployee.TryGetValue(employeeId, out var s) && s.ShiftCount > 0;
        }

        public string GetFirstStationId(string employeeId)
        {
            return !string.IsNullOrEmpty(employeeId) && byEmployee.TryGetValue(employeeId, out var s) ? s.FirstStationId : null;
        }

        public int GetOpenDayHours(int dayIndex, string employeeId)
        {
            if (dayIndex < 0 || dayIndex >= 7 || string.IsNullOrEmpty(employeeId) || !dayOpen[dayIndex]) return 0;
            return byEmployee.TryGetValue(employeeId, out var s) ? s.OpenHoursByDay[dayIndex] : 0;
        }

        public object FindEmployeeShiftAt(int dayIndex, string employeeId, int hour, bool filterType, int shiftType)
        {
            if (dayIndex < 0 || dayIndex >= 7 || !dayOpen[dayIndex] || string.IsNullOrEmpty(employeeId)) return null;
            if (!byEmployeeDay[dayIndex].TryGetValue(employeeId, out var list)) return null;
            for (int i = 0; i < list.Count; i++)
            {
                var s = list[i];
                if (s.StartHour <= hour && s.EndHour > hour)
                {
                    if (filterType && s.ShiftType != shiftType) return null;
                    return s.RawShift;
                }
            }
            return null;
        }

        public string FindStationEmployeeIdAt(int dayIndex, string stationId, int hour)
        {
            if (dayIndex < 0 || dayIndex >= 7 || string.IsNullOrEmpty(stationId)) return null;
            if (!byStationDay[dayIndex].TryGetValue(stationId, out var list)) return null;
            for (int i = 0; i < list.Count; i++)
            {
                var s = list[i];
                if (hour >= s.StartHour && hour <= s.EndHour - 1)
                    return s.EmployeeId;
            }
            return null;
        }
    }

    // Bounded FIFO queue that spreads indoor workstation character spawns across frames.
    public sealed class StationSpawnQueue
    {
        public struct Entry
        {
            public int StationId;
            public bool IsNewHour;
            public object Owner;
        }

        private readonly Queue<Entry> queue = new Queue<Entry>();
        private readonly HashSet<int> queuedIds = new HashSet<int>();
        private readonly int maxPerFrame;
        private readonly double budgetMs;
        private int lastFrame = -1;
        private int usedInFrame;
        private double usedMsInFrame;

        public StationSpawnQueue(int maxSpawnsPerFrame = 2, double softBudgetMs = 2.0)
        {
            maxPerFrame = Math.Max(1, maxSpawnsPerFrame);
            budgetMs = Math.Max(0.25, softBudgetMs);
        }

        public int PendingCount => queue.Count;

        public bool CanRunImmediate(int frame)
        {
            RollFrame(frame);
            return queue.Count == 0 && usedInFrame < maxPerFrame && usedMsInFrame < budgetMs;
        }

        public void RecordImmediate(int frame, double elapsedMs)
        {
            RollFrame(frame);
            usedInFrame++;
            usedMsInFrame += Math.Max(0, elapsedMs);
        }

        public bool Enqueue(int stationId, bool isNewHour, object owner)
        {
            if (!queuedIds.Add(stationId)) return false;
            queue.Enqueue(new Entry { StationId = stationId, IsNewHour = isNewHour, Owner = owner });
            return true;
        }

        public bool TryDequeue(int frame, out Entry entry)
        {
            RollFrame(frame);
            if (queue.Count == 0 || usedInFrame >= maxPerFrame || usedMsInFrame >= budgetMs)
            {
                entry = default;
                return false;
            }
            entry = queue.Dequeue();
            queuedIds.Remove(entry.StationId);
            return true;
        }

        public void Account(int frame, double elapsedMs)
        {
            RollFrame(frame);
            usedInFrame++;
            usedMsInFrame += Math.Max(0, elapsedMs);
        }

        public void Clear()
        {
            queue.Clear();
            queuedIds.Clear();
            usedInFrame = 0;
            usedMsInFrame = 0;
        }

        private void RollFrame(int frame)
        {
            if (lastFrame != frame)
            {
                lastFrame = frame;
                usedInFrame = 0;
                usedMsInFrame = 0;
            }
        }
    }
}
