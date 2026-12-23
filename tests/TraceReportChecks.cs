using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using CityPerformance;
using CityPerformance.TraceReport;
// tools/TraceReport against files written by the mod's own CSV writers, so a renamed column fails here.
static class TraceReportChecks
{
    static string folder;
    static int session;
    public static void Run(Action<bool, string> check)
    {
        folder = Path.Combine(Path.GetTempPath(), "cp-trace-report-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try { Reading(check); Selection(check); Statistics(check); Comparison(check); Cli(check); }
        finally { Directory.Delete(folder, true); }
        Console.WriteLine("PASS trace report checks");
    }

    static TraceRow[] Rows(int count, Func<int, double> wall, int firstFrame = 100)
    {
        var rows = new TraceRow[count]; double at = 1000;
        for (int i = 0; i < count; i++)
        {
            rows[i] = TraceRow.Empty(firstFrame + i); rows[i].Focused = 1; rows[i].WallMs = wall(i);
            at += rows[i].WallMs / 1000; rows[i].MonotonicSeconds = at;
        }
        return rows;
    }
    static string Write(string name, TraceRow[] rows, string meta = "", TraceRow[] hitches = null, DetailSample[] methods = null, string sessionId = null, string directory = null)
    {
        string stem = Path.Combine(directory ?? folder, "trace-" + name);
        using (var w = new StreamWriter(stem + ".csv")) TraceCsv.Write(w, rows);
        using (var w = new StreamWriter(stem + "-hitches.csv")) TraceCsv.Write(w, hitches ?? new TraceRow[0]);
        using (var w = new StreamWriter(stem + "-methods.csv")) DetailCsv.Write(w, methods ?? new DetailSample[0]);
        File.WriteAllText(stem + "-capabilities.txt", "version=0.4.2; export_reason=manual; session_started_utc=" + (sessionId ?? "s" + session++) + "\n" + meta);
        return stem + ".csv";
    }
    static CityPerformance.TraceReport.Run Load(string path, double warmUp = 0) => CityPerformance.TraceReport.Run.Load(TraceFile.Load(path), warmUp);
    static string Refusal(Action action) { try { action(); return null; } catch (TraceException e) { return e.Message; } }

    static void Reading(Action<bool, string> check)
    {
        var rows = Rows(3, i => 20 + i);
        rows[1].SaveMs = 12.5; rows[1].TickMs = 13; rows[1].HourEvents = 1; rows[2].Gc0 = 1; rows[2].CullingMs = double.NaN;
        var trace = TraceFile.Load(Write("read", rows, string.Join("\n",
            "alerts_opt_requested=True; installed=True; faulted=True; sorts_saved=5",
            "TREE requested=True; installed=False; faulted=False; note",
            "cinematic installed=True; requested=False; faulted=False; distance_pct=150",
            "AUTOSAVE mode=background; frame=9; main_call_ms=250.5; error=none",
            "recorder: Main Thread [TimeNanoseconds]",
            "method_id=3; kind=Hourly; name=Game:A.B+<>c.<Run>b__0; calls=4; inclusive_ms=10; max_ms=6; exceptions=1",
            "assembly=CityPerformance, Version=0.7.0.0, Culture=neutral, PublicKeyToken=null",
            "game_version=\"Big Ambitions (Build 3682)\"; os=Windows 11  (10.0.26300) 64bit")));
        foreach (string column in CityPerformance.TraceReport.Run.Scopes.Select(s => s + "_ms").Concat(new[] { "hour_events", "save_events", "exceptions", "gc0_total", "diagnostic_setup", "trees_setup", "zones_requested", "refill_requested", "trees_requested", "details_requested" }))
            check(trace.Frames.Has(column), "trace report: the mod still writes column " + column);
        check(double.IsNaN(trace.Frames.Get("culling_ms", 2)) && double.IsNaN(trace.Frames.Get("no_such_column", 0)), "trace report: NA and missing columns are unavailable, not zero");
        check(trace.Meta["alerts_opt_installed"] == "True" && trace.Meta["alerts_opt_faulted"] == "True" && trace.Meta["trees_installed"] == "False" && trace.Meta["cinematic_distance_pct"] == "150", "trace report: bare metadata keys belong to their line's feature");
        check(trace.Meta["os"] == "Windows 11  (10.0.26300) 64bit" && trace.ModVersion == "0.7.0.0", "trace report: hardware and real mod version");
        var method = trace.Meta.Methods.Single();
        check(method.Name == "Game:A.B+<>c.<Run>b__0" && method.Calls == 4 && method.TotalMs == 10 && method.MaxMs == 6 && method.Exceptions == 1, "trace report: method counters");
        check(trace.Meta.Autosaves.Single().Mode == "background" && trace.Meta.Autosaves[0].MainCallMs == 250.5, "trace report: autosave reports");
        var run = Load(trace.FullPath);
        check(run.Frames[1].Hour && run.Frames[1].Save && !run.Frames[1].Gc && run.Frames[2].Gc, "trace report: hour, save and collection frames");
        check(CityPerformance.TraceReport.Run.Cause(run.Frames[1]) == "save" && CityPerformance.TraceReport.Run.Cause(run.Frames[0]) == null, "trace report: innermost cost covering half the frame, else not traced");

        string old = Path.Combine(folder, "trace-old.csv");
        File.WriteAllText(old, "frame,focused,monotonic_seconds,wall_ms\n1,1,5,16\n2,1,5.1,NA\n");
        run = Load(old);
        check(run.Frames.Count == 1 && run.Untimed == 1 && !run.Trace.HasMetadata, "trace report: older export with fewer columns and no metadata loads");
        File.WriteAllText(old, "frame,focused,monotonic_seconds,wall_ms\n1,1,5,16\n2,1,5.");
        check(Refusal(() => Load(old))?.Contains("line 3 has 3 fields") == true, "trace report: a cut-off row is refused with its line");
        File.WriteAllText(old, "frame,focused,monotonic_seconds,wall_ms\n1,1,5,16;2\n");
        check(Refusal(() => Load(old))?.Contains("wall_ms") == true, "trace report: a bad number names its column");
        File.WriteAllText(old, "a,b\n1,2\n");
        check(Refusal(() => Load(old))?.Contains("missing column") == true, "trace report: another CSV is refused");
        File.Delete(old);
    }

    static void Selection(Action<bool, string> check)
    {
        var rows = Rows(100, _ => 1000);
        rows[0].WallMs = double.NaN; rows[50].Focused = 0; rows[51].DiagnosticSetup = 1; rows[52].TreeSetup = 1;
        var hitch = Rows(2, _ => 900, 5); hitch[0].MonotonicSeconds = 1010; hitch[1].MonotonicSeconds = 1060;
        // The mod's session totals include setup frames: 98 focused, timed frames of one second.
        var run = Load(Write("select", rows, "focused_frames=98; mean_ms=1000", hitch), 30);
        check(run.Untimed == 1 && run.Unfocused == 1 && run.Setup == 2, "trace report: untimed, unfocused and setup frames are left out and counted");
        check(run.WarmUp == 30 && run.Frames.Count == 66, "trace report: warm-up measured from the first frame when nothing was overwritten");
        check(run.Hitches.Single().Seconds == 1060, "trace report: warm-up hitches are left out too");
        run = Load(Write("wrapped", rows, "focused_frames=1000; mean_ms=1000", hitch), 30);
        check(run.WarmUp == 0 && run.Hitches.Count == 2, "trace report: warm-up that already left the ring is not trimmed again");

        // 40 one-second frames; before frame 10 the clock jumps 100 s without focused play.
        TraceRow[] Gap(bool background)
        {
            var r = Rows(40, _ => 1000);
            for (int i = 10; i < 40; i++) r[i].MonotonicSeconds += 100;
            r[10].WallMs = background ? 100000 : double.NaN; if (background) r[10].Focused = 0;
            return r;
        }
        var late = Rows(2, _ => 900, 5); late[0].MonotonicSeconds = 1115; late[1].MonotonicSeconds = 1138;
        run = Load(Write("background", Gap(true), "focused_frames=39; mean_ms=1000", late), 30);
        check(run.WarmUp == 30 && run.Frames.Count == 9 && run.Unfocused == 1, "trace report: background time does not use up the warm-up");
        check(run.Hitches.Single().Seconds == 1138 && run.WarmUpHitches == 1, "trace report: nor does it for hitches");
        run = Load(Write("paused", Gap(false), "focused_frames=39; mean_ms=1000"), 30);
        check(run.WarmUp == 30 && run.Frames.Count == 9 && run.Untimed == 1, "trace report: a recording pause does not use up the warm-up");
        run = Load(Write("part", Gap(true), "focused_frames=59; mean_ms=1000"), 30);
        check(run.WarmUp == 10, "trace report: overwritten focused play counts towards the warm-up");
        // 50 s of focused play overwritten; the ring starts at 1000. A hitch 10 s earlier had at least 40 s before it, one 40 s earlier maybe only 10 s.
        var early = Rows(2, _ => 900, 5); early[0].MonotonicSeconds = 961; early[1].MonotonicSeconds = 991;
        run = Load(Write("early", Rows(40, _ => 1000), "focused_frames=90; mean_ms=1000", early), 30);
        check(run.Hitches.Single().Seconds == 991 && Report.Single(run).Contains("1 archived hitches are left out"), "trace report: an older hitch counts only when it is surely past the warm-up, and the report says so");
        // 31 s overwritten before a ring that starts at 1000: a 2 s hitch ending there began at 29 s, one of 0.5 s at 30.5 s.
        var crossing = Rows(1, _ => 2000, 5); crossing[0].MonotonicSeconds = 1000;
        string crossed = Write("crossing", Rows(40, _ => 1000), "focused_frames=71; mean_ms=1000", crossing);
        check(Load(crossed, 30).Hitches.Count == 0 && Load(crossed, 29).Hitches.Count == 1, "trace report: a hitch that starts in the warm-up is left out even when it ends later");
        crossing[0].WallMs = 500;
        check(Load(Write("after", Rows(40, _ => 1000), "focused_frames=71; mean_ms=1000", crossing), 30).Hitches.Count == 1, "trace report: a hitch that starts just after the warm-up counts");
        crossing[0].MonotonicSeconds = 850;
        run = Load(Write("interrupted", Rows(40, _ => 1000), "focused_frames=71; mean_ms=1000", crossing));
        check(run.Hitches.Count == 1 && run.WarmUpHitches == 0, "trace report: without a warm-up no archived hitch is left out, whatever interrupted the recording");
    }

    static void Statistics(Action<bool, string> check)
    {
        // Same frames through the mod's histogram and the report: the report's exact values round up to the mod's bins.
        var random = new Random(1); var walls = Enumerable.Range(0, 5000).Select(_ => 10 + random.NextDouble() * 60).ToArray();
        var histogram = new FrameHistogram(); foreach (double w in walls) histogram.Add(w);
        var run = Load(Write("stats", Rows(walls.Length, i => walls[i])));
        double[] m = Stats.Measure(new[] { run });
        check(Math.Abs(m[0] - histogram.Sum / histogram.Count) < 1e-9 && Math.Ceiling(m[1]) == histogram.Percentile(.5) && Math.Ceiling(m[2]) == histogram.Percentile(.95) && Math.Ceiling(m[3]) == histogram.Percentile(.99),
            "trace report: mean and percentiles agree with the mod's histogram");
        check(Math.Abs(m[4] - histogram.Over50 / (walls.Sum() / 60000)) < 1e-9, "trace report: slow frames per minute of play");

        CityPerformance.TraceReport.Run Noisy(string name, double add, int seed, int count = 4000)
        { var r = new Random(seed); return Load(Write(name, Rows(count, i => 25 + add + r.NextDouble() * 10))); }
        CityPerformance.TraceReport.Run a = Noisy("a", 0, 2), same = Noisy("same", 0, 3), faster = Noisy("faster", -3, 4);
        var d = Stats.Difference(new[] { a }, new[] { faster });
        check(d[0].High < 0 && d[0].Low > -4 && d[0].Low < -3 + .5, "trace report: a real 3 ms gain is found with the right size");
        check(Stats.Difference(new[] { a }, new[] { faster })[2].Low == d[2].Low, "trace report: the same traces give the same intervals");
        var noise = Stats.Difference(new[] { a }, new[] { same });
        check(!noise[0].Excludes(0), "trace report: two equal runs show no mean change");
        check(Stats.Difference(new[] { a }, new[] { Noisy("short", 0, 5, 200) }) == null, "trace report: no interval from a few seconds of play");
        // One slow patch is one observation, however many frames it has. Treating frames as independent would call this a change.
        var patch = Load(Write("patch", Rows(4000, i => i < 150 ? 33 : 30)));
        var flat = Load(Write("flat", Rows(4000, _ => 30)));
        check(!Stats.Difference(new[] { flat }, new[] { patch })[0].Excludes(0), "trace report: one slow patch is not a general slowdown");
        var hang = Load(Write("hang", Rows(1000, i => i % 100 == 0 ? 20000 : 30)));
        check(Stats.Difference(new[] { hang }, new[] { hang }) != null, "trace report: frames longer than a block keep block numbering dense");

        var gain = new Interval { Low = -3, High = -1 };
        check(Stats.Verdict(new[] { 30.0 }, new[] { 28.0 }, gain) == "lower" && Stats.Verdict(new[] { 30.0 }, new[] { 32.0 }, new Interval { Low = 1, High = 3 }) == "higher", "trace report: verdict direction");
        check(Stats.Verdict(new[] { 30.0, 27 }, new[] { 28.0, 26 }, gain).StartsWith("unclear"), "trace report: overlapping repeated runs are not a gain");
        check(Stats.Verdict(new[] { 30.0, 29 }, new[] { 28.0, 26 }, gain) == "lower", "trace report: separated repeated runs are");
        check(Stats.Verdict(new[] { 30.0 }, new[] { 30.0 }, new Interval { Low = -1, High = 0 }) == "unclear" && Stats.Verdict(new[] { 30.0 }, new[] { 1.0 }, null) == "too short", "trace report: no verdict without evidence");
    }

    static void Comparison(Action<bool, string> check)
    {
        const string pc = "\nunity=1; os=W\ncpu=X; gpu=Y; api=D3D11\nscreen=1920x1080; quality=0; vsync=0; target_fps=30\nassembly=OtherMod, Version=1.0.0.0, Culture=neutral\nassembly=CityPerformance, Version=0.7.0.0, Culture=neutral";
        string off = "zones_requested=False; zones_faulted=False" + pc, on = "zones_requested=True; zones_faulted=False" + pc;
        string Compare(string x, string y) => Report.Compare(new[] { Load(x) }, new[] { Load(y) });
        string a = Write("base", Rows(3000, _ => 40), off), b = Write("new", Rows(3000, _ => 35), on);
        string text = Compare(a, b);
        check(text.Contains("- `zones_requested`: False -> True") && !text.Contains("Not a matched setup"), "trace report: the option under test is named and the setup matches");
        check(text.Contains("| Mean frame (ms) | 40 | 35 | -5 (-12.5%) | -5 to -5 | lower |"), "trace report: frame time row");
        check(text.Contains("single run"), "trace report: single runs carry the repeat warning");
        check(text.Contains("| tick | 0 | 0 | 0 |"), "trace report: equal costs show no change");

        text = Compare(a, Write("other-pc", Rows(3000, _ => 35), on.Replace("gpu=Y", "gpu=Z").Replace("OtherMod, Version=1.0", "OtherMod, Version=1.1")));
        check(text.Contains("Not a matched setup: `gpu` is Y in the baseline and Z in the candidate"), "trace report: different hardware is flagged");
        check(text.Contains("Assembly `OtherMod`: 1.0.0.0 -> 1.1.0.0"), "trace report: another mod's update is flagged");
        check(Compare(a, Write("again", Rows(3000, _ => 40), off)).Contains("No recorded option"), "trace report: a repeat of the baseline says so");
        text = Compare(a, Write("capped", Rows(3000, _ => 33.4), on.Replace("zones_faulted=False", "zones_faulted=True")));
        check(text.Contains("30 fps cap") && text.Contains("`zones` was on but had faulted"), "trace report: frame cap and faulted feature are flagged");
        // As the mod exports it: metadata has refill_requested but no refill fault; only the rows have that.
        TraceRow[] Refill(int requested) { var r = Rows(3000, _ => 40); for (int i = 0; i < 3000; i++) { r[i].RefillRequested = requested; r[i].RefillFaulted = i >= 2000 ? 1 : 0; } return r; }
        string refill = "verified_build=True; zones_requested=False; zones_faulted=False; refill_requested=";
        check(Compare(a, Write("refill-fault", Refill(1), refill + "True" + pc)).Contains("`refill` was on but had faulted"), "trace report: a refill fault recorded only in frame rows is flagged");
        check(!Compare(a, Write("refill-off", Refill(0), refill + "False" + pc)).Contains("had faulted"), "trace report: a fault of a switched-off feature is not");
        string pace = on + "\n";
        text = Report.Compare(new[] { Load(Write("cap-a", Rows(3000, _ => 33.5), pace)), Load(Write("cap-b", Rows(3000, _ => 33.6), pace)) }, new[] { Load(Write("cap-c", Rows(3000, _ => 33.1), pace)) });
        check(text.Contains("| at fps cap |") && text.Contains("Baseline (trace-cap-a, trace-cap-b): the median frame sits"), "trace report: jitter at the cap is no median gain, and shared warnings are listed once");
        var toggled = Rows(3000, _ => 40); for (int i = 1500; i < 3000; i++) toggled[i].ZonesRequested = 1;
        check(Compare(a, Write("toggled", toggled, on)).Contains("`zones_requested` changed during the trace"), "trace report: an option changed mid-trace is flagged");

        // Two exports of one session.
        string counters = off + "\nmethod_id=0; kind=Hourly; name=M; calls={0}; inclusive_ms={1}; max_ms=2; exceptions=0";
        string s1 = Write("seg1", Rows(3000, _ => 40), string.Format(counters, 10, 10), null, null, "one"), s2 = Write("seg2", Rows(3000, _ => 40, 3100), string.Format(counters, 30, 60), null, null, "one");
        string overlap = Write("overlap", Rows(3000, _ => 40, 2000), off, null, null, "one");
        check(Refusal(() => Compare(s1, overlap))?.Contains("same frames") == true, "trace report: overlapping exports are refused");
        check(Refusal(() => Compare(a, a))?.Contains("listed twice") == true, "trace report: the same trace on both sides is refused");
        text = Report.Compare(new[] { Load(s1), Load(s2) }, new[] { Load(b) });
        check(text.Contains("| M | 30 | 2 | 2 | 0 | NA | NA |"), "trace report: session counters are not added across exports of one session");
        check(Compare(s1, s2).Contains("Method and autosave totals are left out"), "trace report: session totals cannot be split between sides");
        check(Refusal(() => Report.Compare(new[] { Load(a, 1e6) }, new[] { Load(b) }))?.Contains("no usable frames") == true, "trace report: a warm-up longer than the trace is refused");

        var slow = Rows(200, _ => 30); var worst = Rows(1, _ => 400, 777); worst[0].TickMs = 390; worst[0].HourEvents = 1;
        text = Report.Single(Load(Write("single", slow, "method_id=7; kind=Hourly; name=Game:Hourly; calls=1; inclusive_ms=380; max_ms=380; exceptions=0", worst,
            new[] { new DetailSample { Method = 7, Frame = 777, Ms = 380 }, new DetailSample { Method = 8, Frame = 777, Ms = 3 } })));
        check(text.Contains("| 777 | 400 | tick 390 ms | new hour | Game:Hourly 380 ms |"), "trace report: a hitch names its cost, event and slowest method");
    }

    static void Cli(Action<bool, string> check)
    {
        string many = Path.Combine(folder, "many"); Directory.CreateDirectory(many);
        Write("2", Rows(2, _ => 20), directory: many); Write("1", Rows(2, _ => 20), directory: many);
        check(TraceFile.Expand(new[] { many }).Select(Path.GetFileName).SequenceEqual(new[] { "trace-1.csv", "trace-2.csv" }), "trace report: a folder lists frame traces only");
        check(TraceFile.Load(Path.Combine(many, "trace-1-hitches.csv")).Name == "trace-1", "trace report: any file of an export finds the trace");
        check(Refusal(() => TraceFile.Load(Path.Combine(many, "trace-3.csv"))) != null, "trace report: a missing trace is refused");

        Write("out", Rows(20, _ => 20)); string input = Path.Combine(folder, "trace-out.csv"), custom = Path.Combine(folder, "mine.csv"), report = Path.Combine(folder, "report.md");
        foreach (string end in new[] { ".csv", "-hitches.csv", "-methods.csv", "-capabilities.txt" }) File.Copy(input.Replace(".csv", end), custom.Replace(".csv", end));
        string Contents() => string.Join("|", Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Where(f => f != report).OrderBy(f => f, StringComparer.Ordinal).Select(f => f + Convert.ToBase64String(File.ReadAllBytes(f))));
        string before = Contents();
        foreach (string source in new[] { input, custom })
            foreach (string end in new[] { ".csv", "-hitches.csv", "-methods.csv", "-capabilities.txt" })
                check(Cli(source, "--warmup", "0", "--out", source.Replace(".csv", end)) == 2, "trace report: --out refuses " + Path.GetFileName(source.Replace(".csv", end)));
        check(Cli(custom, "--warmup", "0", "--out", Path.Combine(folder, "many", "..", "MINE.CSV")) == 2, "trace report: --out refuses another spelling of the input");
        check(Cli(custom, "--warmup", "0", "--out", Path.Combine(many, "trace-1.csv")) == 2, "trace report: --out refuses a trace that is not an input");
        check(Cli("--base", many, "--new", custom, "--warmup", "0", "--out", custom) == 2, "trace report: --out refuses inputs of a comparison");
        string link = Path.Combine(folder, "other.csv"), notes = Path.Combine(folder, "notes.md"), edited = Path.Combine(folder, "edited.md");
        check(HardLink(link, input), "trace report: hard link fixture"); check(Cli(custom, "--warmup", "0", "--out", edited) == 0, "trace report: edited report fixture"); File.AppendAllText(edited, "\nMy observations\n");
        foreach (string text in new[] { "", "# Trace notes", "# Trace comparison notes\n\nMy observations\n", "# Trace report: December playtest\n\nMy observations\n" })
        {
            File.WriteAllText(notes, text);
            check(Cli(input, "--warmup", "0", "--out", notes) == 2 && File.ReadAllText(notes) == text, "trace report: --out keeps a file this tool did not write: " + text.Split('\n')[0]);
        }
        before = Contents();
        check(Cli(input, "--warmup", "0", "--out", link) == 2, "trace report: --out refuses a hard link to an export");
        check(Cli(input, "--warmup", "0", "--out", edited) == 2, "trace report: --out keeps a report someone added notes to");
        check(Contents() == before, "trace report: refused output leaves every export byte for byte unchanged");
        check(Cli("--base", Path.Combine(many, "trace-1.csv"), "--new", custom, "--warmup", "0", "--out", report) == 0, "trace report: a comparison can be written");
        check(Cli(custom, "--warmup", "0", "--out", report) == 0 && Cli(custom, "--warmup", "0", "--out", report) == 0 && File.ReadAllText(report).Contains("\n# Trace report: mine\n") && Contents() == before, "trace report: a report can be written and rewritten");
    }
    [DllImport("kernel32", CharSet = CharSet.Unicode, EntryPoint = "CreateHardLinkW")] static extern bool CreateHardLink(string link, string existing, IntPtr security);
    [DllImport("libc", EntryPoint = "link")] static extern int UnixLink(string existing, string link);
    static bool HardLink(string link, string existing) => OperatingSystem.IsWindows() ? CreateHardLink(link, existing, IntPtr.Zero) : UnixLink(existing, link) == 0;
    static int Cli(params string[] args)
    {
        var output = Console.Out; var error = Console.Error;
        Console.SetOut(TextWriter.Null); Console.SetError(TextWriter.Null);
        try { return CityPerformance.TraceReport.Program.Main(args); }
        finally { Console.SetOut(output); Console.SetError(error); }
    }
}
