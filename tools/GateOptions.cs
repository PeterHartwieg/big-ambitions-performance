using System.Reflection;
using HarmonyLib;

// Offline stand-in for the game-side inputs of City Performance's version gate. The tools run without Unity, so
// Application.platform and GameVersion cannot be read; --os and --game-version supply them. --force-unproven
// simulates the rig/dev marker file in memory only: nothing is written next to any CityPerformance.dll.
// Linked into DetailCheck and SaveCheck.
static class GateOptions
{
    internal static string Version, Os;
    internal static bool ForceUnproven;
    internal static bool Given => Version != null || Os != null || ForceUnproven;

    // Removes --game-version <v>, --os <windows|macos> and --force-unproven; returns the remaining arguments.
    internal static string[] Strip(string[] args)
    {
        var rest = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--game-version" && i + 1 < args.Length) Version = args[++i];
            else if (args[i] == "--os" && i + 1 < args.Length) Os = args[++i];
            else if (args[i] == "--force-unproven") ForceUnproven = true;
            else if (args[i] == "--game-version" || args[i] == "--os") throw new ArgumentException(args[i] + " needs a value");
            else rest.Add(args[i]);
        }
        if (Given && (Version == null || Os == null)) throw new ArgumentException("--game-version and --os go together");
        if (Os != null && Os != "windows" && Os != "macos") throw new ArgumentException("--os must be windows or macos");
        return rest.ToArray();
    }

    // Runs the mod's own gate (PerformanceMod.ApplyGate) on these inputs and prints its result. Returns the state:
    // "on", "forced" or "off".
    internal static string Apply(Assembly mod)
    {
        if (!Given) throw new ArgumentException("this check needs --game-version <v> --os <windows|macos> [--force-unproven]");
        var perf = mod.GetType("CityPerformance.PerformanceMod", true);
        var gate = mod.GetType("CityPerformance.GameGate", true);
        object os = AccessTools.Method(gate, "ParseOs").Invoke(null, new object[] { Os });
        string source = "offline --game-version";
        var decision = AccessTools.Method(perf, "ApplyGate").Invoke(null, new object[] { os, Version, source, ForceUnproven ? Version : null, null });
        string state = (string)AccessTools.PropertyGetter(decision.GetType(), "StateName").Invoke(decision, null);
        Console.WriteLine("GATE gate=" + state + " | " + AccessTools.Method(decision.GetType(), "Line").Invoke(decision, new object[] { source, null }) +
            (ForceUnproven ? " (--force-unproven: marker simulated in memory)" : ""));
        string note = (string)AccessTools.Field(decision.GetType(), "MarkerNote").GetValue(decision);
        if (note != null) Console.WriteLine("GATE " + note);
        if (state == "forced") Console.WriteLine("GATE " + AccessTools.Method(decision.GetType(), "Warning").Invoke(decision, new object[] { AccessTools.Method(perf, "GameDllSha256").Invoke(null, null) }));
        if ((bool)AccessTools.Field(perf, "Verified").GetValue(null) != (state != "off")) throw new Exception("FAIL gate state and PerformanceMod.Verified disagree");
        return state;
    }
}
