using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
namespace CityPerformance.TraceReport
{
    // Markdown for one trace, or for a baseline group against a candidate group.
    public static class Report
    {
        // A difference in any of these makes frame times incomparable, whatever the option under test does.
        private static readonly string[] Environment = { "game_version", "game_os", "os", "unity", "cpu", "gpu", "api", "screen", "quality", "vsync", "target_fps",
            "gc_incremental", "gc_mode", "game_gate", "details_requested" };
        private static readonly string[] Settings = { "cleanup_maximum_wait_seconds", "cinematic_distance_pct" };
        // Also recorded in every frame row. For refill the row is the only place that records a fault.
        private static readonly string[] RowFeatures = { "zones", "refill", "trees", "details" };
        // Loaded on demand by the runtime, so their presence says nothing about the mod set.
        private static readonly string[] RuntimeAssemblies = { "System", "Microsoft.", "Mono.", "Unity.", "UnityEngine", "mscorlib", "netstandard" };
        private const int ListedHitches = 15, ListedMethods = 15;

        private const string SingleTitle = "# Trace report: ", CompareTitle = "# Trace comparison";
        public static bool IsReport(string path)
        {
            using (var reader = new StreamReader(path))
            {
                var start = new char[SingleTitle.Length + CompareTitle.Length];
                string text = new string(start, 0, reader.ReadBlock(start, 0, start.Length));
                return text.StartsWith(SingleTitle, StringComparison.Ordinal) || text.StartsWith(CompareTitle, StringComparison.Ordinal);
            }
        }

        public static string Single(Run run)
        {
            var text = new StringBuilder(SingleTitle + run.Trace.Name + "\n\n");
            var runs = new[] { run };
            RequireFrames(runs, "The trace");
            Traces(text, runs, null);
            Bullets(text, "Warnings", RunWarnings(runs, "This trace"));
            double[] values = Stats.Measure(runs);
            Header(text, "Frame times", "Metric", "Value");
            for (int m = 0; m < values.Length; m++) Row(text, Stats.Metrics[m], N(values[m]));
            Row(text, "Worst frame (ms)", N(run.Frames.Max(f => f.WallMs)));
            Causes(text, runs, null);
            ScopeCosts(text, runs, null);
            Events(text, runs, null);
            Hitches(text, run);
            Methods(text, runs, null);
            Autosaves(text, runs, null);
            return text.ToString();
        }

        public static string Compare(IReadOnlyList<Run> baseline, IReadOnlyList<Run> candidate)
        {
            var all = baseline.Concat(candidate).ToArray();
            RejectOverlap(all);
            RequireFrames(baseline, "The baseline"); RequireFrames(candidate, "The candidate");
            var text = new StringBuilder(CompareTitle + "\n\n");
            Traces(text, baseline, candidate);
            var changes = new List<string>(); var warnings = new List<string>();
            Differences(baseline, candidate, changes, warnings);
            warnings.AddRange(RunWarnings(baseline, "Baseline")); warnings.AddRange(RunWarnings(candidate, "Candidate"));
            if (baseline.Count == 1 || candidate.Count == 1)
                warnings.Add("At least one side is a single run. The intervals cover noise inside a run, not differences between runs; repeat both sides before claiming a gain or loss.");
            Bullets(text, "What changed", changes.Count > 0 ? changes : new List<string> { "No recorded option, setting or mod version differs. Any difference below is noise or something the trace does not record." });
            Bullets(text, "Warnings", warnings);

            double[] a = Stats.Measure(baseline), b = Stats.Measure(candidate);
            var intervals = Stats.Difference(baseline, candidate);
            double[][] aRuns = baseline.Select(r => Stats.Measure(new[] { r })).ToArray(), bRuns = candidate.Select(r => Stats.Measure(new[] { r })).ToArray();
            Header(text, "Frame times", "Metric", "Baseline", "Candidate", "Change", "95% interval of change", "Verdict");
            for (int m = 0; m < a.Length; m++)
            {
                Interval? interval = intervals == null ? (Interval?)null : intervals[m];
                // Every median at the cap is timer jitter around the cap, however consistent it looks.
                string verdict = m == 1 && all.All(AtFrameCap) ? "at fps cap" : Stats.Verdict(aRuns.Select(r => r[m]).ToArray(), bRuns.Select(r => r[m]).ToArray(), interval);
                Row(text, Stats.Metrics[m], N(a[m]), N(b[m]), Change(a[m], b[m]), interval == null ? "NA" : Signed(interval.Value.Low) + " to " + Signed(interval.Value.High), verdict);
            }
            double worstA = baseline.Max(r => r.Frames.Max(f => f.WallMs)), worstB = candidate.Max(r => r.Frames.Max(f => f.WallMs));
            Row(text, "Worst frame (ms)", N(worstA), N(worstB), Change(worstA, worstB), "NA", "one frame each");
            text.Append("\nLower is better in every row. \"Lower\" or \"higher\" means the interval excludes zero, ")
                .Append("and with repeated runs also that no baseline run overlaps a candidate run. It does not show that the option caused the change.\n");
            Causes(text, baseline, candidate);
            ScopeCosts(text, baseline, candidate);
            Events(text, baseline, candidate);
            if (all.Where(r => r.Trace.Session != null).Select(r => (r.Trace.Session, Side: baseline.Contains(r))).Distinct().GroupBy(x => x.Session).Any(g => g.Count() > 1))
                text.Append("\nMethod and autosave totals are left out: both sides include the same game session, and those totals cover the whole session.\n");
            else { Methods(text, baseline, candidate); Autosaves(text, baseline, candidate); }
            return text.ToString();
        }

        // Manual exports of one session repeat frames that are still in the ring. Counting them twice would fake precision.
        private static void RejectOverlap(IReadOnlyList<Run> runs)
        {
            for (int i = 0; i < runs.Count; i++)
                for (int j = i + 1; j < runs.Count; j++)
                {
                    TraceFile a = runs[i].Trace, b = runs[j].Trace;
                    if (string.Equals(a.FullPath, b.FullPath, StringComparison.OrdinalIgnoreCase)) throw new TraceException(a.Name + " is listed twice.");
                    if (a.Frames.Rows == 0 || b.Frames.Rows == 0) continue;
                    // Without a recorded session, the same name in two folders is a copy of the same export.
                    bool same = a.Session != null && b.Session != null ? a.Session == b.Session : a.Name == b.Name;
                    if (same && First(a) <= Last(b) && First(b) <= Last(a))
                        throw new TraceException(a.Name + " and " + b.Name + " contain the same frames of one game session. Use only one of them.");
                }
        }
        private static double First(TraceFile t) => t.Frames.Get("frame", 0);
        private static double Last(TraceFile t) => t.Frames.Get("frame", t.Frames.Rows - 1);
        private static void RequireFrames(IEnumerable<Run> runs, string side)
        {
            foreach (var run in runs)
                if (run.Frames.Count == 0)
                    throw new TraceException($"{side} has no usable frames in {run.Trace.Name}: {run.Trace.Frames.Rows} rows, {run.Unfocused} unfocused, {run.Untimed} without a wall time, {run.Setup} setup, {run.WarmUp} warm-up.");
        }

        private static void Differences(IReadOnlyList<Run> baseline, IReadOnlyList<Run> candidate, List<string> changes, List<string> warnings)
        {
            foreach (string key in Environment)
            {
                string a = Values(baseline, key), b = Values(candidate, key);
                if (a != b || a.Contains(" | ")) warnings.Add($"Not a matched setup: `{key}` is {a} in the baseline and {b} in the candidate.");
            }
            var options = baseline.Concat(candidate).SelectMany(r => r.Trace.Meta.Values.Keys).Where(k => k.EndsWith("_requested", StringComparison.Ordinal))
                .Concat(Settings).Except(Environment).Distinct().OrderBy(k => k, StringComparer.Ordinal);
            foreach (string key in options)
            {
                string a = Values(baseline, key), b = Values(candidate, key);
                if (a.Contains(" | ") || b.Contains(" | ")) warnings.Add($"Runs on one side disagree: `{key}` is {a} in the baseline and {b} in the candidate.");
                else if (a != b) changes.Add($"`{key}`: {a} -> {b}");
            }
            var names = baseline.Concat(candidate).SelectMany(r => r.Trace.Meta.Assemblies.Keys).Distinct()
                .Where(n => !RuntimeAssemblies.Any(p => n.StartsWith(p, StringComparison.Ordinal))).OrderBy(n => n, StringComparer.Ordinal);
            foreach (string name in names)
            {
                string a = Join(baseline, r => Version(r, name)), b = Join(candidate, r => Version(r, name));
                if (a.Contains(" | ") || b.Contains(" | ")) warnings.Add($"Runs on one side disagree: assembly `{name}` is {a} in the baseline and {b} in the candidate.");
                else if (a != b) (name == "CityPerformance" ? changes : warnings).Add($"Assembly `{name}`: {a} -> {b}");
            }
        }
        private static string Version(Run run, string assembly) =>
            run.Trace.Meta.Assemblies.Count == 0 ? "not recorded" : run.Trace.Meta.Assemblies.TryGetValue(assembly, out var version) ? version : "absent";
        private static string Values(IEnumerable<Run> runs, string key) => Join(runs, r => r.Trace.Meta[key] ?? "not recorded");
        private static string Join(IEnumerable<Run> runs, Func<Run, string> value) => string.Join(" | ", runs.Select(value).Distinct().OrderBy(v => v, StringComparer.Ordinal));

        private static List<string> RunWarnings(IReadOnlyList<Run> runs, string side)
        {
            var found = new List<(string Text, string Trace)>();
            foreach (var run in runs)
            {
                var meta = run.Trace.Meta;
                void Warn(string message) => found.Add((message, run.Trace.Name));
                if (!run.Trace.HasMetadata) Warn("no -capabilities.txt, so options, hardware and warm-up before the first row are unknown.");
                var faulted = new HashSet<string>(RowFeatures.Where(f => FaultedInFrames(run.Trace.Frames, f)));
                foreach (string option in meta.Values.Keys.Where(k => k.EndsWith("_requested", StringComparison.Ordinal)).OrderBy(k => k, StringComparer.Ordinal))
                {
                    string feature = option.Substring(0, option.Length - 10);
                    if (meta[option] != "True") continue;
                    if (meta[feature + "_faulted"] == "True") faulted.Add(feature);
                    else if (meta[feature + "_installed"] == "False") Warn($"`{feature}` was on but not installed.");
                }
                foreach (string feature in faulted.OrderBy(f => f, StringComparer.Ordinal)) Warn($"`{feature}` was on but had faulted, so it did not run for some or all of the trace.");
                foreach (string column in RowFeatures.Select(f => f + "_requested"))
                {
                    var table = run.Trace.Frames;
                    if (table.Has(column) && Enumerable.Range(0, table.Rows).Where(i => table.Get("focused", i) == 1).Select(i => table.Get(column, i)).Distinct().Count() > 1)
                        Warn($"`{column}` changed during the trace, so it mixes both states.");
                }
                if (AtFrameCap(run))
                    Warn($"the median frame sits at the {N(meta.Number("target_fps"))} fps cap. Mean and p50 cannot show a gain there; look at p95, p99 and slow frames.");
                double exceptions = run.Frames.Sum(f => f.Exceptions);
                if (exceptions > 0) Warn($"{N(exceptions)} exceptions in traced methods.");
            }
            // One line per problem, not one per trace.
            return found.GroupBy(f => f.Text).Select(g => side + " (" + string.Join(", ", g.Select(f => f.Trace)) + "): " + g.Key).ToList();
        }
        private static bool FaultedInFrames(Table table, string feature)
        {
            for (int i = 0; i < table.Rows; i++) if (table.Get(feature + "_requested", i) == 1 && table.Get(feature + "_faulted", i) == 1) return true;
            return false;
        }
        private static bool AtFrameCap(Run run)
        {
            double cap = run.Trace.Meta.Number("target_fps");
            return cap > 0 && run.Trace.Meta.Number("vsync") == 0 && Stats.Measure(new[] { run })[1] <= 1050 / cap;
        }

        private static void Traces(StringBuilder text, IReadOnlyList<Run> baseline, IReadOnlyList<Run> candidate)
        {
            Header(text, "Traces", "Side", "Trace", "CP", "Frames used", "Seconds", "Left out: unfocused / untimed / setup / warm-up", "Mean", "p95", "p99");
            foreach (var run in baseline.Concat(candidate ?? new Run[0]))
            {
                double[] v = Stats.Measure(new[] { run });
                Row(text, candidate == null ? "-" : baseline.Contains(run) ? "Baseline" : "Candidate", run.Trace.Name, run.Trace.ModVersion, run.Frames.Count.ToString(CultureInfo.InvariantCulture), N(run.Seconds),
                    $"{run.Unfocused} / {run.Untimed} / {run.Setup} / {run.WarmUp}", N(v[0]), N(v[2]), N(v[3]));
            }
            text.Append("\nA trace holds at most the newest 8,192 frames, not the whole session.\n");
        }

        private static void Causes(StringBuilder text, IReadOnlyList<Run> baseline, IReadOnlyList<Run> candidate)
        {
            Columns(text, "Frames over 50 ms by main traced cost (per minute)", "Cost", candidate != null);
            foreach (string scope in Run.Scopes.Concat(new string[] { null }))
            {
                double a = PerMinute(baseline, scope), b = candidate == null ? 0 : PerMinute(candidate, scope);
                if (a == 0 && b == 0) continue;
                Values(text, scope ?? "not traced", a, b, candidate != null);
            }
            text.Append("\nA cost is named when it covers at least half the frame; the innermost one wins. \"Not traced\" includes rendering, GPU waits, garbage collection and other mods.\n");
        }
        private static double PerMinute(IReadOnlyList<Run> runs, string cause) =>
            runs.Sum(r => r.Frames.Count(f => f.WallMs > Run.HitchMs && Run.Cause(f) == cause)) / (runs.Sum(r => r.Seconds) / 60);

        private static void ScopeCosts(StringBuilder text, IReadOnlyList<Run> baseline, IReadOnlyList<Run> candidate)
        {
            Columns(text, "Traced work (mean ms per frame)", "Scope", candidate != null);
            for (int i = 0; i < Run.Scopes.Length; i++) Values(text, Run.Scopes[i], Mean(baseline, i), candidate == null ? 0 : Mean(candidate, i), candidate != null);
            text.Append("\nScopes overlap; do not add them up.\n");
        }
        private static double Mean(IEnumerable<Run> runs, int scope) =>
            runs.SelectMany(r => r.Frames).Select(f => f.ScopeMs[scope]).Where(v => !double.IsNaN(v)).DefaultIfEmpty(double.NaN).Average();

        private static void Events(StringBuilder text, IReadOnlyList<Run> baseline, IReadOnlyList<Run> candidate)
        {
            if (candidate == null) Header(text, "Event frames (whole frame, ms)", "Event", "Count", "Mean", "Worst");
            else Header(text, "Event frames (whole frame, ms)", "Event", "Baseline count", "Baseline mean", "Baseline worst", "Candidate count", "Candidate mean", "Candidate worst");
            foreach (var (name, match) in new (string, Func<Frame, bool>)[] { ("New hour", f => f.Hour), ("Save", f => f.Save), ("Garbage collection", f => f.Gc) })
            {
                var cells = new List<string> { name };
                foreach (var side in candidate == null ? new[] { baseline } : new[] { baseline, candidate })
                {
                    double[] walls = side.SelectMany(r => r.Frames).Where(match).Select(f => f.WallMs).ToArray();
                    cells.Add(walls.Length.ToString(CultureInfo.InvariantCulture));
                    cells.Add(walls.Length == 0 ? "NA" : N(walls.Average())); cells.Add(walls.Length == 0 ? "NA" : N(walls.Max()));
                }
                Row(text, cells.ToArray());
            }
            if (candidate != null) text.Append("\nThese are few frames per run. Read them as examples, not as a measured difference.\n");
        }

        private static void Hitches(StringBuilder text, Run run)
        {
            if (run.WarmUpHitches > 0) text.Append($"\n{run.WarmUpHitches} archived hitches are left out: they fell in the warm-up, or may have.\n");
            if (run.Hitches.Count == 0) return;
            Header(text, $"Worst {Math.Min(ListedHitches, run.Hitches.Count)} hitches of the session", "Frame", "Wall ms", "Main traced cost", "Event", "Slowest traced method");
            var methods = new Dictionary<int, (string Name, double Ms)>();
            var table = run.Trace.Methods;
            for (int i = 0; table != null && i < table.Rows; i++)
            {
                int frame = (int)table.Get("frame", i), id = (int)table.Get("method_id", i); double ms = table.Get("inclusive_ms", i);
                if (!methods.TryGetValue(frame, out var worst) || ms > worst.Ms) methods[frame] = (run.Trace.Meta.MethodNames.TryGetValue(id, out var name) ? name : "method " + id, ms);
            }
            foreach (var hitch in run.Hitches.OrderByDescending(h => h.WallMs).Take(ListedHitches))
            {
                string cause = Run.Cause(hitch);
                string events = string.Join(", ", new[] { hitch.Hour ? "new hour" : null, hitch.Save ? "save" : null }.Where(e => e != null));
                Row(text, hitch.Number.ToString(CultureInfo.InvariantCulture), N(hitch.WallMs), cause == null ? "not traced" : cause + " " + N(hitch.ScopeMs[Array.IndexOf(Run.Scopes, cause)]) + " ms",
                    events.Length == 0 ? "-" : events, methods.TryGetValue(hitch.Number, out var m) ? m.Name + " " + N(m.Ms) + " ms" : "-");
            }
        }

        private static void Methods(StringBuilder text, IReadOnlyList<Run> baseline, IReadOnlyList<Run> candidate)
        {
            var a = Counters(baseline); var b = candidate == null ? new Dictionary<string, MethodCounter>() : Counters(candidate);
            var names = a.Keys.Union(b.Keys).OrderByDescending(n => Math.Max(Total(a, n), Total(b, n))).ThenBy(n => n, StringComparer.Ordinal).Take(ListedMethods).ToArray();
            if (names.Length == 0) return;
            string title = "Traced methods, whole session (top " + names.Length + " by total time)";
            if (candidate == null) Header(text, title, "Method", "Calls", "Mean ms", "Worst ms");
            else Header(text, title, "Method", "Baseline calls", "Baseline mean ms", "Baseline worst ms", "Candidate calls", "Candidate mean ms", "Candidate worst ms");
            foreach (string name in names)
            {
                var cells = new List<string> { name };
                foreach (var side in candidate == null ? new[] { a } : new[] { a, b })
                    if (side.TryGetValue(name, out var c)) { cells.Add(c.Calls.ToString(CultureInfo.InvariantCulture)); cells.Add(N(c.TotalMs / c.Calls)); cells.Add(N(c.MaxMs)); }
                    else { cells.Add("0"); cells.Add("NA"); cells.Add("NA"); }
                Row(text, cells.ToArray());
            }
            text.Append("\nWarm-up included. Times are inclusive and overlap.\n");
        }
        private static double Total(Dictionary<string, MethodCounter> side, string name) => side.TryGetValue(name, out var c) ? c.TotalMs : 0;
        // Counters and autosave reports cover the session so far, so only its last export counts.
        private static IEnumerable<Run> LastPerSession(IEnumerable<Run> runs) =>
            runs.GroupBy(r => r.Trace.Session ?? r.Trace.FullPath).Select(g => g.OrderBy(r => r.Trace.Frames.Rows == 0 ? 0 : Last(r.Trace)).Last());
        private static Dictionary<string, MethodCounter> Counters(IEnumerable<Run> runs) =>
            LastPerSession(runs).SelectMany(r => r.Trace.Meta.Methods).Where(m => m.Calls > 0).GroupBy(m => m.Name).ToDictionary(g => g.Key,
                g => new MethodCounter { Name = g.Key, Calls = g.Sum(m => m.Calls), Exceptions = g.Sum(m => m.Exceptions), TotalMs = g.Sum(m => m.TotalMs), MaxMs = g.Max(m => m.MaxMs) });

        private static void Autosaves(StringBuilder text, IReadOnlyList<Run> baseline, IReadOnlyList<Run> candidate)
        {
            var rows = new[] { ("Baseline", baseline), ("Candidate", candidate) }.Where(s => s.Item2 != null)
                .SelectMany(s => LastPerSession(s.Item2).SelectMany(r => r.Trace.Meta.Autosaves).GroupBy(x => x.Mode).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => (Side: s.Item1, Group: g))).ToArray();
            if (rows.Length == 0) return;
            Header(text, "Background autosave reports (main-thread call, ms)", "Side", "Mode", "Count", "Mean", "Worst", "Errors");
            foreach (var row in rows)
            {
                double[] ms = row.Group.Select(s => s.MainCallMs).Where(v => !double.IsNaN(v)).DefaultIfEmpty(double.NaN).ToArray();
                Row(text, candidate == null ? "-" : row.Side, row.Group.Key, row.Group.Count().ToString(CultureInfo.InvariantCulture), N(ms.Average()), N(ms.Max()), row.Group.Count(s => s.Error != "none").ToString(CultureInfo.InvariantCulture));
            }
        }

        private static void Bullets(StringBuilder text, string title, List<string> lines)
        {
            if (lines.Count == 0) return;
            text.Append("\n## ").Append(title).Append("\n\n");
            foreach (string line in lines) text.Append("- ").Append(line).Append('\n');
        }
        private static void Columns(StringBuilder text, string title, string first, bool compare)
        {
            if (compare) Header(text, title, first, "Baseline", "Candidate", "Change"); else Header(text, title, first, "Value");
        }
        private static void Values(StringBuilder text, string name, double a, double b, bool compare)
        {
            if (compare) Row(text, name, N(a), N(b), Change(a, b)); else Row(text, name, N(a));
        }
        private static void Header(StringBuilder text, string title, params string[] cells)
        {
            text.Append(text[text.Length - 2] == '\n' ? "## " : "\n## ").Append(title).Append("\n\n");
            Row(text, cells); Row(text, cells.Select(_ => "---").ToArray());
        }
        private static void Row(StringBuilder text, params string[] cells) => text.Append("| ").Append(string.Join(" | ", cells.Select(c => c.Replace("|", "\\|")))).Append(" |\n");
        private static string N(double value) => double.IsNaN(value) || double.IsInfinity(value) ? "NA" : value.ToString(Math.Abs(value) >= 1000 ? "0" : Math.Abs(value) >= 10 ? "0.#" : "0.###", CultureInfo.InvariantCulture);
        private static string Signed(double value) => value > 0 ? "+" + N(value) : N(value);
        private static string Change(double a, double b)
        {
            if (double.IsNaN(a) || double.IsNaN(b)) return "NA";
            // Below the printed precision a percentage would only magnify rounding.
            if (Math.Abs(b - a) < .0005) return "0";
            return Signed(b - a) + (a == 0 ? "" : " (" + ((b - a) / a * 100).ToString("+0.0;-0.0;0", CultureInfo.InvariantCulture) + "%)");
        }
    }
}
