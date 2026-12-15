using System;
using System.Collections.Generic;

namespace CityPerformance
{
    // Pure, Unity-free pacing logic for TimeMachine (sleep/fast-forward) and hourly building light updates.
    public sealed class SleepPacer
    {
        private readonly float maxMinutesPerFrame;
        private readonly float slowFrameMinutes;
        private readonly double slowFrameThresholdMs;
        private double lastFrameMs;

        public SleepPacer(float maxMinutes = 60f, float slowMinutes = 30f, double slowThresholdMs = 14.0)
        {
            maxMinutesPerFrame = Math.Max(1f, maxMinutes);
            slowFrameMinutes = Math.Max(1f, Math.Min(slowMinutes, maxMinutesPerFrame));
            slowFrameThresholdMs = Math.Max(1.0, slowThresholdMs);
        }

        public float ClampStep(float requestedMinutes)
        {
            if (requestedMinutes <= 0f) return requestedMinutes;
            float cap = lastFrameMs >= slowFrameThresholdMs ? slowFrameMinutes : maxMinutesPerFrame;
            return requestedMinutes > cap ? cap : requestedMinutes;
        }

        public void ObserveFrameMs(double ms)
        {
            lastFrameMs = ms >= 0 ? ms : 0;
        }

        public void Reset()
        {
            lastFrameMs = 0;
        }
    }

    public sealed class DeferredLightQueue
    {
        private readonly Queue<(int Id, object Target)> queue = new Queue<(int, object)>();
        private readonly HashSet<int> pending = new HashSet<int>();
        private readonly int maxPerFrame;
        private readonly double budgetMs;

        public DeferredLightQueue(int maxBuildingsPerFrame = 32, double softBudgetMs = 1.0)
        {
            maxPerFrame = Math.Max(1, maxBuildingsPerFrame);
            budgetMs = Math.Max(0.1, softBudgetMs);
        }

        public int PendingCount => queue.Count;

        public bool Enqueue(int instanceId, object target)
        {
            if (target == null || !pending.Add(instanceId)) return false;
            queue.Enqueue((instanceId, target));
            return true;
        }

        public int Drain(Func<object, double> executeAndMeasure)
        {
            int count = 0;
            double spent = 0;
            while (queue.Count > 0 && count < maxPerFrame && spent < budgetMs)
            {
                var item = queue.Dequeue();
                pending.Remove(item.Id);
                spent += Math.Max(0, executeAndMeasure(item.Target));
                count++;
            }
            return count;
        }

        public void Clear()
        {
            queue.Clear();
            pending.Clear();
        }
    }
}
