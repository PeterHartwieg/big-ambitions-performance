using System;
using System.Collections.Generic;

namespace CityPerformance
{
    internal enum GameOs { Unsupported, Windows, MacOS }
    internal enum GateState { Off, On, Forced }

    // Whether the behavior hooks (vanilla behavior features, the 0.6.0 options, background autosaves) may run.
    // Keyed on the operating system and the game's own version string, never on assembly hashes: a game version
    // is on by default only once a rig run on a large test save proved it on BOTH Windows and macOS.
    // Pure: no Unity or game types, so tests/Tests.csproj covers every rule.
    internal static class GameGate
    {
        // Rig/dev override only. Never shipped (tools/package.py refuses it) and off unless the file exists next to
        // CityPerformance.dll and its trimmed content equals the running game's version string exactly.
        internal const string MarkerFileName = "CityPerformance.force-unproven-game";

        // Game version string, exactly as GameVersion.GetFullVersionString() returns it (the main-menu version text;
        // Player.log shows it as "Loaded <version>"), mapped to a proof note per OS. null means no proof yet.
        // To add a proof: after a rig_test session ran City Performance's behavior features on that version with a
        // large test save on that OS and posted the evidence on the PR, put a one-line note naming that PR in the
        // OS's slot. Only a version with both slots filled is on by default, on both OSes.
        internal static readonly IReadOnlyDictionary<string, (string Windows, string Mac)> Proofs =
            new Dictionary<string, (string Windows, string Mac)>(StringComparer.Ordinal)
            {
                // Windows: outstanding. The earlier Windows rig proof ran the 3682-era build of City Performance,
                // not this one, on this version with a large save.
                ["Big Ambitions (Build 3682)"] = (null, "Mac agent rig, large test save, City Performance 0.6.0 version-gate PR (December 2026)"),
            };

        internal static GameOs ParseOs(string name)
        {
            if (string.Equals(name, "windows", StringComparison.OrdinalIgnoreCase)) return GameOs.Windows;
            if (string.Equals(name, "macos", StringComparison.OrdinalIgnoreCase)) return GameOs.MacOS;
            return GameOs.Unsupported;
        }
        internal static string OsName(GameOs os) => os == GameOs.Windows ? "Windows" : os == GameOs.MacOS ? "macOS" : "unsupported";

        // marker: the marker file's raw content, or null when there is no file.
        internal static GateDecision Decide(GameOs os, string version, string marker)
        {
            var d = new GateDecision { Os = os, Version = version };
            if (!string.IsNullOrEmpty(version) && Proofs.TryGetValue(version, out var proof))
            { d.ProvenWindows = proof.Windows != null; d.ProvenMac = proof.Mac != null; }
            string forced = marker?.Trim();
            if (os == GameOs.Unsupported)
            {
                d.State = GateState.Off;
                if (!string.IsNullOrEmpty(forced)) d.MarkerNote = "Game gate: " + MarkerFileName + " ignored; this operating system is not supported.";
                return d;
            }
            if (string.IsNullOrEmpty(version)) d.State = GateState.Off;
            else if (d.ProvenWindows && d.ProvenMac) d.State = GateState.On;
            else if (!string.IsNullOrEmpty(forced) && string.Equals(forced, version, StringComparison.Ordinal)) d.State = GateState.Forced;
            else d.State = GateState.Off;
            if (d.State == GateState.On && marker != null)
                d.MarkerNote = "Game gate: " + MarkerFileName + " ignored; this game version is already proven on Windows and Mac.";
            else if (d.State == GateState.Off && !string.IsNullOrEmpty(forced))
                d.MarkerNote = "Game gate: " + MarkerFileName + " does not match this game version (file has \"" +
                    (forced.Length > 80 ? forced.Substring(0, 80) + "..." : forced) + "\", game is " + Quote(version) + "); ignored.";
            return d;
        }
        internal static string Quote(string value) => value == null ? "<unreadable>" : "\"" + value + "\"";
    }

    internal sealed class GateDecision
    {
        internal GameOs Os;
        internal string Version, MarkerNote;
        internal bool ProvenWindows, ProvenMac;
        internal GateState State;
        internal bool Enabled => State != GateState.Off;
        internal string StateName => State == GateState.On ? "on" : State == GateState.Forced ? "forced" : "off";
        // The one startup line, e.g. Game gate: os=macOS version="Big Ambitions (Build 3682)" (source=...) proven windows=no mac=yes -> off
        internal string Line(string source, string osDetail = null) =>
            "Game gate: os=" + GameGate.OsName(Os) + (string.IsNullOrEmpty(osDetail) ? "" : " (" + osDetail + ")") +
            " version=" + GameGate.Quote(Version) + " (source=" + source + ") proven windows=" + (ProvenWindows ? "yes" : "no") +
            " mac=" + (ProvenMac ? "yes" : "no") + " -> " + StateName;
        internal string Warning(string gameDllSha256) =>
            "WARNING: UNPROVEN GAME VERSION FORCED: os=" + GameGate.OsName(Os) + " version=" + GameGate.Quote(Version) +
            " BigAmbitions.dll SHA-256=" + (gameDllSha256 ?? "unreadable") + " (information only, not a gate). " + GameGate.MarkerFileName +
            " turned on City Performance's behavior hooks for a game version without Windows and Mac rig proof. For rig and developer testing only; delete the file for normal play.";
    }

    // Generation check for callbacks that cannot be unregistered from the game's late-load queue.
    public sealed class SessionLifetime
    {
        private int generation;
        private bool active;
        public int Begin() { active = true; return ++generation; }
        public bool IsCurrent(int ticket) => active && ticket == generation;
        public void End() { active = false; }
    }

    // One pending target, not a new timer for every request. No game objects or allocations here.
    public sealed class RefillPlan
    {
        public bool Pending { get; private set; }
        public int Target { get; private set; }
        public int Remaining { get; private set; }
        public int Request(int target, int count, int batch)
        {
            Target = target;
            Remaining = Math.Max(0, target - count);
            Pending = Remaining > 0;
            return Next(count, batch);
        }
        public int Next(int count, int batch)
        {
            if (batch < 1) throw new ArgumentOutOfRangeException(nameof(batch));
            if (count >= Target || Remaining == 0) { Pending = false; return count; }
            return count + Math.Min(Remaining, Math.Min(batch, Target - count));
        }
        public void Consume(int attempts)
        {
            if (attempts < 0) throw new ArgumentOutOfRangeException(nameof(attempts));
            Remaining = Math.Max(0, Remaining - attempts);
            Pending = Remaining > 0;
        }
        public void Cancel() { Pending = false; Remaining = 0; }
    }

    public sealed class FrameQuota
    {
        private readonly int limit;
        private int frame = -1, used;
        public FrameQuota(int limit) { if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit)); this.limit = limit; }
        public int Take(int frameNumber, int requested)
        {
            if (frame != frameNumber) { frame = frameNumber; used = 0; }
            int allowed = Math.Max(0, Math.Min(limit - used, requested));
            used += allowed;
            return allowed;
        }
    }

    public sealed class FrameWindow
    {
        public FrameHistogram Frames { get; } = new FrameHistogram();
        private readonly double interval;
        private double lastReport, lastFrame;
        private bool wasRecording;
        public FrameWindow(double intervalSeconds)
        {
            if (intervalSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(intervalSeconds));
            interval = intervalSeconds;
        }
        public bool Observe(double now, bool recording)
        {
            if (!recording || !wasRecording || now < lastFrame)
            {
                Frames.Clear(); lastFrame = lastReport = now; wasRecording = recording; return false;
            }
            Frames.Add((now - lastFrame) * 1000); lastFrame = now;
            if (now - lastReport < interval) return false;
            lastReport = now;
            return true;
        }
    }

    // Fixed memory; percentile is the upper edge of a 1ms bin, overflow reported separately.
    public sealed class FrameHistogram
    {
        private readonly long[] bins = new long[251];
        public long Count { get; private set; }
        public double Sum { get; private set; }
        public double Max { get; private set; }
        public long Over50 { get; private set; }
        public long Overflow => bins[250];
        public void Add(double ms)
        {
            if (double.IsNaN(ms) || double.IsInfinity(ms) || ms < 0) return;
            Count++; Sum += ms; Max = Math.Max(Max, ms);
            if (ms > 50) Over50++;
            bins[Math.Min(250, (int)Math.Min(250, Math.Ceiling(ms)))]++;
        }
        public double Percentile(double quantile)
        {
            if (Count == 0) return 0;
            long rank = Math.Max(1, (long)Math.Ceiling(Count * quantile)), total = 0;
            for (int i = 0; i < bins.Length; i++) { total += bins[i]; if (total >= rank) return i; }
            return 250;
        }
        public void Clear() { Array.Clear(bins, 0, bins.Length); Count = Over50 = 0; Sum = Max = 0; }
    }
}
