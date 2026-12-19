using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;

namespace CityPerformance
{
    // Reads other owners' Harmony patches on a guard's methods, applies ForeignPatchCatalog and logs every foreign
    // patch it saw, once per distinct decision per guard. A null method or an unreadable patch refuses.
    internal static class ForeignPatches
    {
        private static readonly FieldInfo innerPrefixes = typeof(Patches).GetField("InnerPrefixes", BindingFlags.Public | BindingFlags.Instance);
        private static readonly FieldInfo innerPostfixes = typeof(Patches).GetField("InnerPostfixes", BindingFlags.Public | BindingFlags.Instance);
        private static readonly Dictionary<string, Cached> cache = new Dictionary<string, Cached>(StringComparer.Ordinal);
        private static readonly object gate = new object();
        private static int rigRuntime = -1;

        private sealed class Cached { internal int Fingerprint; internal bool Refused; internal string Logged; internal ForeignDecision Decision; }

        internal static bool RigRuntimeLoaded
        {
            get
            {
                if (rigRuntime < 0)
                {
                    // Cached once found; until then re-checked, since the rig runtime may load after CP.
                    foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        string name;
                        try { name = assembly.GetName().Name; } catch { continue; }
                        if (string.Equals(name, ForeignPatchCatalog.RigRuntimeAssembly, StringComparison.Ordinal)) { rigRuntime = 1; break; }
                    }
                }
                return rigRuntime == 1;
            }
        }

        // True when the guard must stand down. "feature" names the guard in the log.
        internal static bool Conflict(string guard, string feature, params MethodBase[] methods) =>
            Decide(guard, feature, methods, out _);

        internal static bool Decide(string guard, string feature, MethodBase[] methods, out ForeignDecision decision)
        {
            decision = null;
            if (methods == null) return true;
            int fingerprint = 17;
            bool anyForeign = false;
            var infos = new Patches[methods.Length];
            for (int i = 0; i < methods.Length; i++)
            {
                if (methods[i] == null) { Log(guard, feature, "refused: a watched method is missing", "missing"); return true; }
                var info = Harmony.GetPatchInfo(methods[i]);
                infos[i] = info;
                if (info == null) continue;
                foreach (string owner in info.Owners)
                    if (owner != PerformanceMod.Id) { anyForeign = true; break; }
                fingerprint = Fingerprint(fingerprint, info);
            }
            lock (gate)
            {
                cache.TryGetValue(guard, out var cached);
                if (!anyForeign)
                {
                    if (cached != null && !string.IsNullOrEmpty(cached.Logged))
                    {
                        cached.Logged = ""; cached.Fingerprint = 17; cached.Refused = false; cached.Decision = null;
                        PerformanceMod.Log("Foreign patches [" + feature + "]: none on the watched methods now.");
                    }
                    return false;
                }
                bool rig = RigRuntimeLoaded;
                fingerprint = fingerprint * 31 + (rig ? 1 : 0);
                if (cached != null && cached.Fingerprint == fingerprint && cached.Decision != null)
                {
                    decision = cached.Decision;
                    return cached.Refused;
                }
                var hooks = new List<ForeignHook>();
                bool unreadable = false;
                for (int i = 0; i < methods.Length; i++)
                    if (infos[i] != null) unreadable |= !Collect(methods[i], infos[i], hooks);
                decision = ForeignPatchPolicy.Evaluate(guard, hooks, rig, ForeignPatchCatalog.All);
                if (unreadable) { decision.Refused = true; decision.RefusedOwners.Add("unreadable Harmony patch data"); }
                if (cached == null) cache[guard] = cached = new Cached();
                cached.Fingerprint = fingerprint; cached.Refused = decision.Refused; cached.Decision = decision;
                string text = string.Join("\n", decision.Lines) + "\n" + decision.Summary;
                if (cached.Logged != text)
                {
                    cached.Logged = text;
                    PerformanceMod.Log("Foreign patches [" + feature + "]: " + (decision.Refused ? "STAND DOWN" : "compose") + "; " + decision.Summary +
                        "; agent rig runtime " + (rig ? "loaded" : "absent") + ".");
                    foreach (var line in decision.Lines) PerformanceMod.Log("Foreign patch [" + feature + "]: " + line);
                }
                return decision.Refused;
            }
        }

        // Harmony patch objects are stable per installed patch, so their identities fingerprint the patch set cheaply.
        private static int Fingerprint(int seed, Patches info)
        {
            unchecked
            {
                int h = seed;
                h = Mix(h, info.Prefixes, 1); h = Mix(h, info.Postfixes, 2); h = Mix(h, info.Finalizers, 3); h = Mix(h, info.Transpilers, 4);
                h = Mix(h, innerPrefixes?.GetValue(info) as IEnumerable<Patch>, 5);
                h = Mix(h, innerPostfixes?.GetValue(info) as IEnumerable<Patch>, 6);
                return h;
            }
        }

        private static int Mix(int h, IEnumerable<Patch> patches, int kind)
        {
            unchecked
            {
                h = h * 31 + kind;
                if (patches == null) return h * 31 + 7;
                foreach (var p in patches) h = h * 31 + (p == null ? 0 : RuntimeHelpers.GetHashCode(p));
                return h;
            }
        }

        // True if any Harmony patch (including inner prefixes/postfixes) is attached, or if Harmony metadata is unreadable.
        internal static bool HasAnyPatch(MethodBase target)
        {
            if (target == null) return true;
            var info = Harmony.GetPatchInfo(target);
            if (info == null) return false;
            if (info.Prefixes.Count > 0 || info.Postfixes.Count > 0 || info.Transpilers.Count > 0 || info.Finalizers.Count > 0) return true;
            if (innerPrefixes == null || innerPostfixes == null) return true;
            var ip = innerPrefixes.GetValue(info) as IEnumerable<Patch>;
            if (ip != null) foreach (var _ in ip) return true;
            var ipo = innerPostfixes.GetValue(info) as IEnumerable<Patch>;
            if (ipo != null) foreach (var _ in ipo) return true;
            return false;
        }

        // Adds the method's foreign patches; false when Harmony data cannot be read completely.
        internal static bool Collect(MethodBase target, Patches info, List<ForeignHook> hooks)
        {
            bool ok = true;
            ok &= Add(target, info.Prefixes, "prefix", hooks);
            ok &= Add(target, info.Postfixes, "postfix", hooks);
            ok &= Add(target, info.Finalizers, "finalizer", hooks);
            ok &= Add(target, info.Transpilers, "transpiler", hooks);
            if (innerPrefixes == null || innerPostfixes == null) return false;
            ok &= Add(target, innerPrefixes.GetValue(info) as IEnumerable<Patch>, "innerprefix", hooks);
            ok &= Add(target, innerPostfixes.GetValue(info) as IEnumerable<Patch>, "innerpostfix", hooks);
            return ok;
        }

        private static bool Add(MethodBase target, IEnumerable<Patch> patches, string kind, List<ForeignHook> hooks)
        {
            if (patches == null) return true;
            bool ok = true;
            foreach (var p in patches)
            {
                if (p == null || p.owner == PerformanceMod.Id) continue;
                var m = p.PatchMethod;
                string asm = null, version = null;
                try
                {
                    var name = m?.DeclaringType?.Assembly.GetName();
                    asm = name?.Name; version = name?.Version?.ToString();
                }
                catch { ok = false; }
                if (m?.DeclaringType == null) ok = false;
                hooks.Add(new ForeignHook(target.DeclaringType?.Name ?? "?", target.Name, p.owner, asm, version,
                    m?.DeclaringType?.FullName ?? "?", m?.Name ?? "?", kind));
            }
            return ok;
        }

        // For guards with their own decision rules (Hyperreal, Bakery, Odin): names every patch the rule counted.
        internal static string Describe(MethodBase target, Patches info, Func<Patch, bool> counted)
        {
            if (target == null || info == null) return "";
            var parts = new List<string>();
            void List(IEnumerable<Patch> patches, string kind)
            {
                if (patches == null) return;
                foreach (var p in patches)
                {
                    if (p == null || !counted(p)) continue;
                    string asm = "?", version = "?";
                    try { var n = p.PatchMethod?.DeclaringType?.Assembly.GetName(); asm = n?.Name ?? "?"; version = n?.Version?.ToString() ?? "?"; } catch { }
                    parts.Add(new ForeignHook(target.DeclaringType?.Name ?? "?", target.Name, p.owner, asm, version,
                        p.PatchMethod?.DeclaringType?.FullName ?? "?", p.PatchMethod?.Name ?? "?", kind).Describe());
                }
            }
            List(info.Prefixes, "prefix"); List(info.Postfixes, "postfix"); List(info.Finalizers, "finalizer"); List(info.Transpilers, "transpiler");
            return parts.Count == 0 ? "" : " [" + string.Join("; ", parts) + "]";
        }

        private static void Log(string guard, string feature, string summary, string key)
        {
            lock (gate)
            {
                cache.TryGetValue(guard, out var cached);
                if (cached == null) cache[guard] = cached = new Cached();
                if (cached.Logged == key) return;
                cached.Logged = key; cached.Decision = null;
                PerformanceMod.Log("Foreign patches [" + feature + "]: STAND DOWN; " + summary + ".");
            }
        }
    }
}
