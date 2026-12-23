using System;
using CityPerformance;
class Tests
{
    static int checks;
    static void Check(bool ok, string text) { checks++; if (!ok) throw new Exception(text); }
    // The game version gate (Core.cs). Proof data is swapped in a scratch table so these rules hold whatever the
    // shipped table says; the shipped entry is checked separately against Peter's 16 December 2026 decision.
    static void GateChecks()
    {
        const string current = "Big Ambitions (Build 3682)";
        var shipped = GameGate.Proofs[current];
        Check(shipped.Mac != null && shipped.Windows != null, "shipped table: current version has Windows and Mac proof");
        foreach (var os in new[] { GameOs.Windows, GameOs.MacOS })
        {
            var d = GameGate.Decide(os, current, null);
            Check(d.State == GateState.On && d.ProvenWindows && d.ProvenMac && d.MarkerNote == null, "shipped table: current version is on by default on " + GameGate.OsName(os));
            Check(d.Line("x").EndsWith("proven windows=yes mac=yes -> on", StringComparison.Ordinal), "shipped table: gate line says proven on both: " + GameGate.OsName(os));
        }
        var table = (System.Collections.Generic.Dictionary<string, (string Windows, string Mac)>)GameGate.Proofs;
        var saved = new System.Collections.Generic.Dictionary<string, (string Windows, string Mac)>(table);
        try
        {
            table.Clear();
            table["Both"] = ("win note", "mac note");
            table["WinOnly"] = ("win note", null);
            table["MacOnly"] = (null, "mac note");
            foreach (var os in new[] { GameOs.Windows, GameOs.MacOS })
            {
                string name = GameGate.OsName(os);
                var both = GameGate.Decide(os, "Both", null);
                Check(both.State == GateState.On && both.Enabled && both.ProvenWindows && both.ProvenMac && both.MarkerNote == null, "proven on both -> on: " + name);
                Check(!GameGate.Decide(os, "WinOnly", null).Enabled && !GameGate.Decide(os, "MacOnly", null).Enabled, "proven on one OS only -> off: " + name);
                Check(GameGate.Decide(os, "Unknown 1.2", null).State == GateState.Off, "unknown version -> off: " + name);
                Check(GameGate.Decide(os, null, null).State == GateState.Off && GameGate.Decide(os, "", null).State == GateState.Off, "null/empty version -> off: " + name);
                Check(GameGate.Decide(os, "both", null).State == GateState.Off && GameGate.Decide(os, "Both ", null).State == GateState.Off, "version match is exact: " + name);
                var forced = GameGate.Decide(os, "MacOnly", "  MacOnly\r\n");
                Check(forced.State == GateState.Forced && forced.Enabled && forced.MarkerNote == null, "matching marker (trimmed) -> forced: " + name);
                Check(forced.Warning("abc123").StartsWith("WARNING: UNPROVEN GAME VERSION FORCED", StringComparison.Ordinal) &&
                    forced.Warning("abc123").Contains("os=" + name) && forced.Warning("abc123").Contains("\"MacOnly\"") && forced.Warning("abc123").Contains("SHA-256=abc123"),
                    "forced warning names OS, version and DLL hash: " + name);
                Check(GameGate.Decide(os, "Unknown 1.2", "Unknown 1.2").State == GateState.Forced, "marker forces an unknown version: " + name);
                var mismatch = GameGate.Decide(os, "MacOnly", "Other");
                Check(mismatch.State == GateState.Off && mismatch.MarkerNote != null && mismatch.MarkerNote.Contains("does not match"), "mismatching marker -> off with a note: " + name);
                Check(GameGate.Decide(os, "MacOnly", "macOnly").State == GateState.Off, "marker match is case-sensitive: " + name);
                foreach (var empty in new[] { "", "   ", "\r\n\t" })
                {
                    var d = GameGate.Decide(os, "MacOnly", empty);
                    Check(d.State == GateState.Off && d.MarkerNote == null, "empty or whitespace-only marker does nothing: " + name);
                }
                Check(GameGate.Decide(os, "MacOnly", null).State == GateState.Off, "missing marker -> off: " + name);
                Check(GameGate.Decide(os, null, "").State == GateState.Off && GameGate.Decide(os, "", "   ").State == GateState.Off &&
                    GameGate.Decide(os, null, "Both").State == GateState.Off, "marker cannot force an unreadable version: " + name);
                var ignored = GameGate.Decide(os, "Both", "Both");
                Check(ignored.State == GateState.On && ignored.MarkerNote != null && ignored.MarkerNote.Contains("already proven"), "marker on a proven version is ignored and says so: " + name);
            }
            foreach (var marker in new[] { null, "Both", "MacOnly" })
            {
                var d = GameGate.Decide(GameOs.Unsupported, marker == "MacOnly" ? "MacOnly" : "Both", marker);
                Check(d.State == GateState.Off, "unsupported OS -> off, marker or not");
            }
            Check(GameGate.ParseOs("windows") == GameOs.Windows && GameGate.ParseOs("macOS") == GameOs.MacOS && GameGate.ParseOs("linux") == GameOs.Unsupported && GameGate.ParseOs(null) == GameOs.Unsupported, "OS names parse");
            var line = GameGate.Decide(GameOs.MacOS, "MacOnly", null).Line("GameVersion.GetFullVersionString");
            Check(line == "Game gate: os=macOS version=\"MacOnly\" (source=GameVersion.GetFullVersionString) proven windows=no mac=yes -> off", "one-line gate log: " + line);
            Check(GameGate.Decide(GameOs.Windows, null, null).Line("x").Contains("version=<unreadable>"), "unreadable version is named in the gate line");
        }
        finally { table.Clear(); foreach (var pair in saved) table[pair.Key] = pair.Value; }
        Check(GameGate.MarkerFileName == "CityPerformance.force-unproven-game", "marker file name");
        Console.WriteLine("PASS gate checks");
    }
    static void Main()
    {
        SaveChecks.Run((ok, label) => { Check(ok, label); Console.WriteLine("PASS save: " + label); });
        GateChecks();
        var lifetime = new SessionLifetime();
        Check(!lifetime.IsCurrent(0), "no callback before initialization");
        int first = lifetime.Begin();
        Check(lifetime.IsCurrent(first), "current callback accepted");
        lifetime.End();
        Check(!lifetime.IsCurrent(first), "late callback after unload rejected");
        int second = lifetime.Begin();
        Check(!lifetime.IsCurrent(first) && lifetime.IsCurrent(second), "old callback cannot affect new city");
        lifetime.End(); lifetime.End();
        Check(!lifetime.IsCurrent(second), "repeated teardown is safe");
        var p = new RefillPlan();
        Check(p.Request(100, 0, 2) == 2 && p.Target == 100 && p.Pending, "large refill bounded, target retained");
        p.Consume(2);
        int count = 2, steps = 0;
        while (p.Pending) { int next = p.Next(count, 2); Check(next-count <= 2, "batch bound"); p.Consume(next-count); count=next; steps++; }
        Check(count == 100 && steps == 49, "eventual exact convergence");
        p.Request(100, 5, 2); Check(p.Request(8, 5, 2) == 7 && p.Target == 8, "new lower target supersedes");
        Check(p.Request(1, 5, 2) == 5 && !p.Pending, "decrease cancels refill");
        Check(p.Request(0, 0, 2) == 0 && !p.Pending, "zero target");
        p.Request(10, 0, 2); p.Cancel(); Check(!p.Pending, "unload cancellation");
        p.Request(10, 0, 2); Check(p.Next(20, 2) == 20 && !p.Pending, "external spawn convergence");
        p.Request(6, 2, 2); p.Consume(2);
        Check(p.Remaining == 2 && p.Next(0, 10) == 2, "departures do not expand original acquisition budget");
        p.Consume(2);
        Check(!p.Pending && p.Next(0, 2) == 0, "no endless refill if active count keeps falling");
        p.Request(20, 2, 2); p.Cancel();
        Check(p.Remaining == 0 && !p.Pending, "teardown removes unused acquisition budget");
        var q = new FrameQuota(2);
        Check(q.Take(42, 1)==1 && q.Take(42, 2)==1 && q.Take(42, 2)==0, "repeated requests share cap");
        Check(q.Take(43, 10)==2 && q.Take(43, 1)==0, "frame rollover");
        Check(q.Take(44, -10)==0 && q.Take(44, 2)==2, "bad request cannot refund quota");
        var window = new FrameWindow(30);
        Check(!window.Observe(1000, true) && window.Frames.Count == 0, "no first-frame uptime spike or immediate report");
        Check(!window.Observe(1000.016, true) && window.Frames.Count == 1, "consecutive frame cadence");
        Check(window.Observe(1030, true), "full wall-clock window before report");
        window.Frames.Clear();
        Check(!window.Observe(1030.016, true) && window.Frames.Count == 1, "report preserves next frame interval");
        Check(!window.Observe(1050, false) && window.Frames.Count == 0, "focus/load suspension drops partial window");
        Check(!window.Observe(3000, true) && window.Frames.Count == 0, "resume does not count background gap");
        Check(!window.Observe(2999, true) && window.Frames.Count == 0, "clock reset starts fresh window");
        var h = new FrameHistogram();
        for(int i=0;i<95;i++) h.Add(16.2);
        for(int i=0;i<4;i++) h.Add(51);
        h.Add(1234); h.Add(double.NaN); h.Add(-1); h.Add(double.PositiveInfinity);
        Check(h.Count==100 && h.Percentile(.95)==17 && h.Percentile(.99)==51, "nearest-rank bins");
        Check(h.Over50==5 && h.Overflow==1 && h.Max==1234, "hitches and overflow retained");
        h.Clear(); Check(h.Count==0 && h.Max==0 && h.Overflow==0 && h.Percentile(.99)==0, "reset");
        AdvancedChecks.Run(Check);
        CleanupChecks.Run(Check);
        TreeChecks.Run(Check);
        CinematicChecks.Run(Check);
        OptimizationChecks.Run(Check);
        RefillOwnershipChecks.Run(Check);
        RloDistrictSaveChecks.Run(Check);
        TraceReportChecks.Run(Check);
        Console.WriteLine($"PASS: {checks} checks");
    }
}
