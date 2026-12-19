using System;
namespace CityPerformance
{
    public enum CleanupReason { None, Hidden, MemoryPressure, Deadline, MemoryUnavailable }

    // Memory-aware bounded cleanup batch. Enforces DelaySeconds as an honest maximum wait ceiling
    // to guard against unmeasured VRAM/native allocations, while tracking a low-water memory baseline:
    // - Emergency (>= 256 MiB growth above low-water, OS low-memory, or >= 80% RAM): sweep immediately.
    // - First half of window (0 .. DelaySeconds/2): sweep on hidden screens only if growth >= 64 MiB
    //   (avoiding wasted ~800ms sleep-fade stalls for a handful of assets on flat heaps).
    // - Second half of window (DelaySeconds/2 .. DelaySeconds): drain on the next hidden screen so
    //   routine backstop sweeps land behind sleep/loading screens rather than active gameplay.
    // - At DelaySeconds (hard ceiling), clock rollback, unavailable telemetry, or city unload: sweep.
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
        public long SkippedFlatHidden { get; private set; }

        public void SetDelaySeconds(double value)
        {
            DelaySeconds = double.IsNaN(value) || double.IsInfinity(value) ? DefaultDelaySeconds :
                Math.Max(MinimumDelaySeconds, Math.Min(MaximumDelaySeconds, value));
            if (Pending) DeadlineAt = Math.Min(DeadlineAt, RequestedAt + DelaySeconds);
        }

        public void ObserveBaseline(long memory)
        {
            if (memory <= 0) return;
            BaselineMemory = memory;
            if (Pending) MemoryAtRequest = memory;
        }

        public bool Request(double now, long memory)
        {
            if (double.IsNaN(now) || double.IsInfinity(now) || now < 0 || memory <= 0) throw new ArgumentOutOfRangeException();
            if (BaselineMemory <= 0 || memory < BaselineMemory) BaselineMemory = memory;
            if (Pending) { if (RequestsInBatch < long.MaxValue) RequestsInBatch++; return false; }
            Pending = true; RequestedAt = now; DeadlineAt = now + DelaySeconds;
            MemoryAtRequest = memory; RequestsInBatch = 1; return true;
        }

        public CleanupReason Due(double now, long memory, bool hidden, bool pressure, bool busy)
        {
            if (!Pending || busy) return CleanupReason.None;
            if (memory <= 0) return CleanupReason.MemoryUnavailable;
            // Track low-water mark so an elevated post-load reading cannot mask subsequent growth after a GC drop.
            if (BaselineMemory <= 0 || memory < BaselineMemory) BaselineMemory = memory;
            long baseline = Math.Min(BaselineMemory, MemoryAtRequest);
            if (pressure || memory >= baseline && memory - baseline >= GrowthLimitBytes) return CleanupReason.MemoryPressure;
            if (double.IsNaN(now) || double.IsInfinity(now) || now < RequestedAt || now >= DeadlineAt) return CleanupReason.Deadline;
            if (!hidden) return CleanupReason.None;
            bool worthSweeping = memory >= baseline && memory - baseline >= MinimumEffectiveGrowthBytes;
            bool inHiddenDrainWindow = (now - RequestedAt) >= (DeadlineAt - RequestedAt) * 0.5;
            if (worthSweeping || inHiddenDrainWindow) return CleanupReason.Hidden;
            if (SkippedFlatHidden < long.MaxValue) SkippedFlatHidden++;
            return CleanupReason.None;
        }

        public void Clear()
        {
            Pending = false; RequestedAt = DeadlineAt = 0; MemoryAtRequest = RequestsInBatch = 0;
        }

        public void ResetSession()
        {
            Clear();
            BaselineMemory = 0;
            SkippedFlatHidden = 0;
        }
    }
}
