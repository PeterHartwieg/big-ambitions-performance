using System;
namespace CityPerformance
{
    public enum CleanupReason { None, Hidden, MemoryPressure, Deadline, MemoryUnavailable }

    // Memory-aware bounded cleanup batch. Avoids running Unity's ~1s Resources.UnloadUnusedAssets
    // full-heap scan during active city play when allocated memory has stayed flat, while still
    // sweeping promptly on real memory growth (>= 64 MiB at hidden/deadline, >= 256 MiB immediately),
    // OS low-memory signals, unavailable telemetry, clock rollbacks, or city unload.
    public sealed class CleanupPlan
    {
        public const double MinimumDelaySeconds = 60, DefaultDelaySeconds = 1800, MaximumDelaySeconds = 3600;
        public const long GrowthLimitBytes = 256L * 1024 * 1024;
        public const long MinimumEffectiveGrowthBytes = 64L * 1024 * 1024;
        public double DelaySeconds { get; private set; } = DefaultDelaySeconds;
        public bool Pending { get; private set; }
        public double RequestedAt { get; private set; }
        public double DeadlineAt { get; private set; }
        public long MemoryAtRequest { get; private set; }
        public long BaselineMemory { get; private set; }
        public long RequestsInBatch { get; private set; }
        public long SkippedFlatHeap { get; private set; }

        public void SetDelaySeconds(double value)
        {
            DelaySeconds = double.IsNaN(value) || double.IsInfinity(value) ? DefaultDelaySeconds :
                Math.Max(MinimumDelaySeconds, Math.Min(MaximumDelaySeconds, value));
            if (Pending) DeadlineAt = Math.Min(DeadlineAt, RequestedAt + DelaySeconds);
        }

        public void ObserveBaseline(long memory)
        {
            if (memory > 0) BaselineMemory = memory;
        }

        public bool Request(double now, long memory)
        {
            if (double.IsNaN(now) || double.IsInfinity(now) || now < 0 || memory <= 0) throw new ArgumentOutOfRangeException();
            if (BaselineMemory <= 0) BaselineMemory = memory;
            if (Pending) { if (RequestsInBatch < long.MaxValue) RequestsInBatch++; return false; }
            Pending = true; RequestedAt = now; DeadlineAt = now + DelaySeconds;
            MemoryAtRequest = memory; RequestsInBatch = 1; return true;
        }

        public CleanupReason Due(double now, long memory, bool hidden, bool pressure, bool busy)
        {
            if (!Pending || busy) return CleanupReason.None;
            if (memory <= 0) return CleanupReason.MemoryUnavailable;
            long baseline = BaselineMemory > 0 ? Math.Min(BaselineMemory, MemoryAtRequest) : MemoryAtRequest;
            if (pressure || memory >= baseline && memory - baseline >= GrowthLimitBytes) return CleanupReason.MemoryPressure;
            if (double.IsNaN(now) || double.IsInfinity(now) || now < RequestedAt) return CleanupReason.Deadline;
            bool worthSweeping = memory >= baseline && memory - baseline >= MinimumEffectiveGrowthBytes;
            if (now >= DeadlineAt)
            {
                if (worthSweeping) return CleanupReason.Deadline;
                // Heap stayed flat (< 64 MiB growth): roll the check window forward rather than stalling
                // for ~1s to reclaim kilobytes, while remaining armed for pressure or unload.
                if (SkippedFlatHeap < long.MaxValue) SkippedFlatHeap++;
                DeadlineAt = now + DelaySeconds;
                return CleanupReason.None;
            }
            return hidden && worthSweeping ? CleanupReason.Hidden : CleanupReason.None;
        }

        public void Clear()
        {
            Pending = false; RequestedAt = DeadlineAt = 0; MemoryAtRequest = RequestsInBatch = 0;
        }

        public void ResetSession()
        {
            Clear();
            BaselineMemory = 0;
            SkippedFlatHeap = 0;
        }
    }
}
