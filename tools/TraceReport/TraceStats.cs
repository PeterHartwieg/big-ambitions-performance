using System;
using System.Collections.Generic;
using System.Linq;
namespace CityPerformance.TraceReport
{
    public sealed class Frame
    {
        public int Number;
        public double Seconds, WallMs;
        public double[] ScopeMs; // Same order as Run.Scopes; NaN when the hook was unavailable.
        public bool Hour, Save, Gc;
        public double Exceptions;
    }

    // The frames of one trace that a comparison may use, with a count for every frame left out.
    public sealed class Run
    {
        // Innermost work first. Scopes are inclusive, so a save inside the game tick counts as a save.
        public static readonly string[] Scopes = { "save", "refill", "stationary", "outside", "nearest", "culling", "traffic", "tick" };
        public const double HitchMs = 50;

        public TraceFile Trace;
        public readonly List<Frame> Frames = new List<Frame>();
        public readonly List<Frame> Hitches = new List<Frame>();
        public int Unfocused, Untimed, Setup, WarmUp;
        public double Seconds => Frames.Sum(f => f.WallMs) / 1000;

        public static Run Load(TraceFile trace, double warmUpSeconds)
        {
            var run = new Run { Trace = trace };
            var table = trace.Frames;
            double start = SessionStart(trace) + warmUpSeconds;
            for (int i = 0; i < table.Rows; i++)
            {
                if (table.Get("focused", i) != 1) { run.Unfocused++; continue; }
                double wall = table.Get("wall_ms", i);
                if (double.IsNaN(wall) || double.IsInfinity(wall) || wall < 0) { run.Untimed++; continue; }
                if (IsSetup(table, i)) { run.Setup++; continue; }
                if (table.Get("monotonic_seconds", i) < start) { run.WarmUp++; continue; }
                var frame = Read(table, i);
                frame.Gc = i > 0 && table.Get("gc0_total", i) > table.Get("gc0_total", i - 1);
                run.Frames.Add(frame);
            }
            if (trace.Hitches != null)
                for (int i = 0; i < trace.Hitches.Rows; i++)
                    if (!IsSetup(trace.Hitches, i) && trace.Hitches.Get("monotonic_seconds", i) >= start) run.Hitches.Add(Read(trace.Hitches, i));
            return run;
        }
        private static bool IsSetup(Table table, int row) => table.Get("diagnostic_setup", row) == 1 || table.Get("trees_setup", row) == 1;

        // The ring keeps only the newest frames. The session totals say how much focused time was already
        // overwritten, so a warm-up period that has rolled out of the ring is not trimmed a second time.
        private static double SessionStart(TraceFile trace)
        {
            double first = double.NaN, kept = 0;
            for (int i = 0; i < trace.Frames.Rows; i++)
            {
                double at = trace.Frames.Get("monotonic_seconds", i), wall = trace.Frames.Get("wall_ms", i);
                if (double.IsNaN(first)) first = at;
                if (trace.Frames.Get("focused", i) == 1 && !double.IsNaN(wall)) kept += wall / 1000;
            }
            double session = trace.Meta.Number("focused_frames") * trace.Meta.Number("mean_ms") / 1000;
            return double.IsNaN(session) ? first : first - Math.Max(0, session - kept);
        }
        private static Frame Read(Table table, int row) => new Frame
        {
            Number = (int)table.Get("frame", row), Seconds = table.Get("monotonic_seconds", row), WallMs = table.Get("wall_ms", row),
            ScopeMs = Scopes.Select(s => table.Get(s + "_ms", row)).ToArray(),
            Hour = table.Get("hour_events", row) > 0, Save = table.Get("save_events", row) > 0 || table.Get("save_ms", row) > 0,
            Exceptions = double.IsNaN(table.Get("exceptions", row)) ? 0 : table.Get("exceptions", row)
        };

        // The innermost traced scope that covers at least half the frame, else null: most of it was not traced.
        public static string Cause(Frame frame)
        {
            for (int i = 0; i < Scopes.Length; i++) if (frame.ScopeMs[i] >= frame.WallMs / 2) return Scopes[i];
            return null;
        }
    }

    public struct Interval { public double Low, High; public bool Excludes(double value) => Low > value || High < value; }

    public static class Stats
    {
        public static readonly string[] Metrics = { "Mean frame (ms)", "p50 (ms)", "p95 (ms)", "p99 (ms)", "Frames over 50 ms (per min)", "Frames over 100 ms (per min)" };
        public const double BlockSeconds = 5;
        public const int MinimumBlocks = 12, Resamples = 2000;

        public static double[] Measure(IEnumerable<Run> runs) => new Sample(runs).Measure(null);

        // 95% interval for (candidate - baseline) of each metric. Neighbouring frames resemble each other, so whole
        // 5-second blocks are resampled rather than single frames. Null when either side is too short to say anything.
        public static Interval[] Difference(IReadOnlyList<Run> baseline, IReadOnlyList<Run> candidate)
        {
            var a = new Sample(baseline); var b = new Sample(candidate);
            if (a.Blocks < MinimumBlocks || b.Blocks < MinimumBlocks) return null;
            var random = new Random(20261223); // Fixed: the same traces always give the same report.
            var differences = Metrics.Select(_ => new double[Resamples]).ToArray();
            for (int n = 0; n < Resamples; n++)
            {
                double[] x = a.Measure(random), y = b.Measure(random);
                for (int m = 0; m < Metrics.Length; m++) differences[m][n] = y[m] - x[m];
            }
            return differences.Select(d => { Array.Sort(d); return new Interval { Low = d[(int)(Resamples * .025)], High = d[(int)(Resamples * .975) - 1] }; }).ToArray();
        }

        // Frames sorted once; a resample only changes how often each block counts, so no resample sorts again.
        private sealed class Sample
        {
            private readonly double[] walls;
            private readonly int[] blockOf, weights;
            public readonly int Blocks;
            public Sample(IEnumerable<Run> runs)
            {
                var frames = new List<(double Wall, int Block)>();
                foreach (var run in runs)
                {
                    double elapsed = 0; int first = Blocks;
                    foreach (var frame in run.Frames)
                    {
                        int block = first + (int)(elapsed / (BlockSeconds * 1000));
                        // One frame can last longer than a block; numbering stays dense.
                        if (block > Blocks) { first -= block - Blocks; block = Blocks; }
                        if (block == Blocks) Blocks++;
                        frames.Add((frame.WallMs, block));
                        elapsed += frame.WallMs;
                    }
                }
                frames.Sort((x, y) => x.Wall.CompareTo(y.Wall));
                walls = frames.Select(f => f.Wall).ToArray(); blockOf = frames.Select(f => f.Block).ToArray(); weights = new int[Blocks];
            }
            public double[] Measure(Random random)
            {
                if (walls.Length == 0) return Metrics.Select(_ => double.NaN).ToArray();
                if (random == null) for (int i = 0; i < Blocks; i++) weights[i] = 1;
                else { Array.Clear(weights, 0, Blocks); for (int i = 0; i < Blocks; i++) weights[random.Next(Blocks)]++; }
                long count = 0, over50 = 0, over100 = 0; double sum = 0;
                for (int i = 0; i < walls.Length; i++)
                {
                    int w = weights[blockOf[i]];
                    count += w; sum += w * walls[i];
                    if (walls[i] > 50) over50 += w;
                    if (walls[i] > 100) over100 += w;
                }
                double minutes = sum / 60000;
                // Nearest rank, like the mod's own frame histogram.
                long r50 = (long)Math.Ceiling(count * .5), r95 = (long)Math.Ceiling(count * .95), r99 = (long)Math.Ceiling(count * .99), seen = 0;
                double p50 = double.NaN, p95 = double.NaN, p99 = double.NaN;
                for (int i = 0; i < walls.Length; i++)
                {
                    seen += weights[blockOf[i]];
                    if (double.IsNaN(p50) && seen >= r50) p50 = walls[i];
                    if (double.IsNaN(p95) && seen >= r95) p95 = walls[i];
                    if (seen >= r99) { p99 = walls[i]; break; }
                }
                return new[] { sum / count, p50, p95, p99, over50 / minutes, over100 / minutes };
            }
        }

        public static string Verdict(double[] baselineRuns, double[] candidateRuns, Interval? interval)
        {
            if (interval == null) return "too short";
            if (!interval.Value.Excludes(0)) return "unclear";
            bool lower = interval.Value.High < 0;
            // Repeated runs show the noise between runs, which resampling inside a run cannot see.
            if (baselineRuns.Length > 1 && candidateRuns.Length > 1 &&
                !(lower ? candidateRuns.Max() < baselineRuns.Min() : candidateRuns.Min() > baselineRuns.Max())) return "unclear (runs overlap)";
            return lower ? "lower" : "higher";
        }
    }
}
