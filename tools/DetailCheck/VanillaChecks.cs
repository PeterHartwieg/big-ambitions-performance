using System.Reflection;
using HarmonyLib;

// A game with no other mods loaded: run the mod entry's installers for CP's main Harmony owner with the game version
// gate as --game-version/--os/--force-unproven set it, then with the gate off (an unproven version or a game update),
// and check that nothing throws, nothing logs a failure, optional-mod features stay inert, the portrait cache mirrors
// the platform's own capture path, and the main owner keeps timing hooks only with the gate off. The
// presentation-only button-caption hook (OptionButtonCaptions) is not started here; --button-captions covers it.
// Managed contracts only, no Unity.
static class VanillaChecks
{
    internal static readonly List<string> Lines = new List<string>();
    public static void CaptureLog(string __0) { Lines.Add(__0); Console.WriteLine("MOD " + __0); }
    public static int Frame() => 1;
    public static IEnumerable<CodeInstruction> ReplaceClock(IEnumerable<CodeInstruction> code)
    {
        foreach (var instruction in code)
        {
            var copy = new CodeInstruction(instruction);
            if (copy.operand is MethodInfo m && m.DeclaringType?.FullName == "UnityEngine.Time" && m.Name == "get_frameCount")
                copy.operand = AccessTools.Method(typeof(VanillaChecks), nameof(Frame));
            yield return copy;
        }
    }

    internal static void Run(Assembly mod, Assembly game)
    {
        int checks = 0;
        void Check(bool ok, string label) { if (!ok) throw new Exception("FAIL " + label); checks++; Console.WriteLine("PASS " + label); }
        Type Feature(string name) => mod.GetType("CityPerformance." + name, true);
        var perf = Feature("PerformanceMod");
        var owner = (Harmony)AccessTools.Field(perf, "Harmony").GetValue(null);
        var fixture = new Harmony("cityperformance.check.vanilla");
        fixture.Patch(AccessTools.Method(perf, "Log"), prefix: new HarmonyMethod(typeof(VanillaChecks), nameof(CaptureLog)));
        // Native frame counter, as in the ownership harness; the guard logic itself stays real.
        fixture.Patch(AccessTools.Method(Feature("ZoneScheduling"), "Conflict"), transpiler: new HarmonyMethod(typeof(VanillaChecks), nameof(ReplaceClock)));
        var timingTargets = new (Type, string, Type[])[]
        {
            (game.GetType("PedestrianSpawner", true), "SetActivePedestrians", new[] { typeof(int) }),
            (game.GetType("GameManager", true), "RunMainGameTick", new[] { typeof(float) }),
            (game.GetType("SaveGameManager", true), "SerializeSaveGame", new[] { typeof(object) }),
            (game.GetType("Culling.CullingGroupController", true), "Update", Type.EmptyTypes),
            (Assembly.Load("ExternalPlugins").GetType("GleyTrafficSystem.TrafficManager", true), "FixedUpdate", Type.EmptyTypes),
        };
        string[] installers = { "Refill", "ZoneScheduling", "MidnightCleanup", "BackgroundSaves", "PortraitCache", "LogoReadback", "MidnightOptimization", "AlertOptimization", "StaffingOptimization", "SmoothSleepAndLights", "BuildingItemIndex", "TreeLods", "CinematicWorld", "CinematicAudioZones", "CinematicPopulation", "CinematicDecals", "FrameTrace" };
        HashSet<string> PatchedBy()
        {
            var types = new HashSet<string>();
            foreach (var method in Harmony.GetAllPatchedMethods())
            {
                var info = Harmony.GetPatchInfo(method);
                foreach (var p in info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers))
                    if (p.owner.StartsWith(owner.Id, StringComparison.Ordinal)) types.Add(p.PatchMethod.DeclaringType.Name);
            }
            return types;
        }
        void Load(bool verified)
        {
            Lines.Clear();
            AccessTools.Field(perf, "Verified").SetValue(null, verified);
            AccessTools.Field(perf, "Loaded").SetValue(null, true);
            AccessTools.Field(perf, "Faulted").SetValue(null, false);
            var step = AccessTools.Method(perf, "Step");
            foreach (var name in installers)
            {
                var install = AccessTools.Method(Feature(name), "Install");
                step.Invoke(null, new object[] { name, (Action)(() => install.Invoke(null, null)) });
            }
            foreach (var name in new[] { "HyperrealDiscovery", "BakeryHelp", "DetailedTrace" })
            {
                var init = AccessTools.Method(Feature(name), "Initialize");
                step.Invoke(null, new object[] { name, (Action)(() => init.Invoke(null, null)) });
            }
            var timing = AccessTools.Method(Feature("Timings"), "Install");
            foreach (var t in timingTargets) step.Invoke(null, new object[] { "timing", (Action)(() => timing.Invoke(null, new object[] { t.Item1, t.Item2, t.Item3 })) });
            // City-ready discovery of the optional mods, with neither loaded.
            AccessTools.Method(Feature("HyperrealDiscovery"), "StartCity").Invoke(null, null);
            AccessTools.Method(Feature("BakeryHelp"), "StartCity").Invoke(null, null);
        }
        bool Clean() => !Lines.Any(l => l.Contains("failed") || l.Contains("unavailable") || l.Contains("Exception") || l.Contains("error") || l.Contains("setup failed"));
        void Unload()
        {
            AccessTools.Method(Feature("HyperrealDiscovery"), "Shutdown").Invoke(null, null);
            AccessTools.Method(Feature("BakeryHelp"), "Shutdown").Invoke(null, null);
            owner.UnpatchAll(owner.Id);
        }
        try
        {
            DefaultsChecks.Run(mod, Check);
            Check(!AppDomain.CurrentDomain.GetAssemblies().Any(a => new[] { "PolyModsHyperreal", "Bakery", "HARTFreeCamera", "CameraTools", "FoodTrucks", "HardModePatch", "RealLifeOverhaul" }.Contains(a.GetName().Name)),
                "fixture process has no other mod assemblies loaded");

            string gameHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(game.Location))).ToLowerInvariant();
            // Set by GateOptions.Apply (Program.cs) from --game-version/--os/--force-unproven; the hash is information only.
            bool gateOn = (bool)AccessTools.Field(perf, "Verified").GetValue(null);
            var decision = AccessTools.Field(perf, "Gate").GetValue(null);
            Console.WriteLine("GAME BigAmbitions.dll SHA-256=" + gameHash + " (information only) gate=" + AccessTools.PropertyGetter(decision.GetType(), "StateName").Invoke(decision, null));
            PortraitShapeChecks(mod, game, Check);
            LogoReadbackChecks(mod, game, Check);
            if (gateOn) {
            Load(true);
            Check(Clean(), "gate on, no other mods: installers for CP's main Harmony owner run without a failure or exception log");
            var verified = PatchedBy();
            foreach (var name in new[] { "Refill", "ZoneScheduling", "MidnightCleanup", "PortraitCache", "LogoReadback", "MidnightOptimization", "AlertOptimization", "StaffingOptimization", "SmoothSleepAndLights", "BuildingItemIndex", "TreeLods", "CinematicWorld", "CinematicAudioZones", "CinematicPopulation", "CinematicTraffic", "CinematicDecals", "FrameTrace", "Timings" })
                Check(verified.Contains(name), "gate on installs vanilla feature: " + name);
            Check(verified.Contains("BackgroundSaves"), "background autosaves install with the release default on");
            var shape = AccessTools.Field(Feature("PortraitCache"), "shape").GetValue(null);
            Check(shape != null && Lines.Any(l => l.StartsWith("Active: PortraitGenerator cache", StringComparison.Ordinal) && l.Contains("capture path " + shape)),
                "portrait cache installs with the capture path read from the game: " + shape);
            var logoInfo = Harmony.GetPatchInfo(AccessTools.DeclaredMethod(game.GetType("BusinessLogoGenerator", true), "RequestReadback"));
            Check(logoInfo != null && logoInfo.Transpilers.Count(p => p.owner == owner.Id) == 1 && logoInfo.Owners.All(o => o == owner.Id) &&
                Lines.Any(l => l.StartsWith("Active: logo readback check", StringComparison.Ordinal)),
                "logo readback check installs one transpiler on BusinessLogoGenerator.RequestReadback");
            var pasteMethod = AccessTools.DeclaredMethod(game.GetType("UI.Smartphone.Apps.BizMan.Schedule.ScheduleDayButton", true), "OnPasteScheduleClick", new[] { typeof(bool) });
            var pasteInfo = Harmony.GetPatchInfo(pasteMethod);
            Check(pasteInfo != null && pasteInfo.Prefixes.Any(p => p.owner == owner.Id) && pasteInfo.Finalizers.Any(p => p.owner == owner.Id),
                "staffing optimization hooks ScheduleDayButton.OnPasteScheduleClick with prefix+finalizer");
            var bizSimMethod = AccessTools.DeclaredMethod(game.GetType("BusinessSimulatorHelper", true), "RunHourly", Type.EmptyTypes);
            var bizSimInfo = Harmony.GetPatchInfo(bizSimMethod);
            Check(bizSimInfo == null || !bizSimInfo.Transpilers.Any(p => p.owner == owner.Id),
                "midnight optimization keeps vanilla BusinessSimulatorHelper.RunHourly 23:00 completion barrier intact");
            Check(!verified.Contains("HyperrealDiscovery") && Lines.Any(l => l.Contains("Hyperreal discovery: Hyperreal absent")), "Hyperreal absent: no hook, one plain status line");
            Check(!verified.Contains("BakeryHelp") && Lines.Any(l => l.Contains("Bakery Help: Bakery absent")), "Bakery absent: no hook, one plain status line");
            Check(!(bool)AccessTools.PropertyGetter(Feature("CinematicWorld"), "BridgeConnected").Invoke(null, null), "HART Free Camera absent: bridge not connected, so coverage stays vanilla");
            Check(!(bool)AccessTools.PropertyGetter(Feature("CinematicWorld"), "Active").Invoke(null, null), "camera coverage inactive without the bridge");
            Check(!(bool)AccessTools.Field(perf, "Faulted").GetValue(null), "refill is not marked faulted in a vanilla game");
            Unload();
            } else Console.WriteLine("SKIP gate-on pass: gate=off for this OS and game version, so the behavior features are not installed");

            Load(false);
            Check(Clean(), "gate off (unproven version or game update): installers withdraw without a failure or exception log");
            var unverified = PatchedBy();
            Check(unverified.SetEquals(new[] { "FrameTrace", "Timings" }), "gate off: CP's main Harmony owner keeps only timing/trace hooks (got: " + string.Join(",", unverified) + ")");
            Check(Lines.Any(l => l.Contains("Not active: pedestrian refill")) && Lines.Any(l => l.Contains("Not active: midnight cleanup")) && Lines.Any(l => l.Contains("Not active: tree detail")) &&
                Lines.Any(l => l.Contains("Not active: portrait cache (game version gate off)")) && Lines.Any(l => l.Contains("Not active: logo readback check (game version gate off)")),
                "gate off says which behavioral features stay off");
            Unload();

            var step = AccessTools.Method(perf, "Step");
            Lines.Clear();
            step.Invoke(null, new object[] { "probe", (Action)(() => throw new TypeLoadException("missing game type fixture")) });
            Check(Lines.Count == 1 && Lines[0].StartsWith("Not active: probe", StringComparison.Ordinal), "a setup step that throws (e.g. a removed game type) is logged once and does not escape");
            var contain = AccessTools.Method(perf, "Contain");
            Lines.Clear();
            bool kept = (bool)contain.Invoke(null, new object[] { "probe", (Action)(() => throw new TypeInitializationException("Probe", null)) });
            Check(!kept && Lines.Count == 1, "a lifecycle call failing to load is contained and logged once");
            try { contain.Invoke(null, new object[] { "probe", (Action)(() => throw new InvalidOperationException("game exception fixture")) }); Check(false, "game exception escapes lifecycle guard"); }
            catch (TargetInvocationException e) { Check(e.InnerException is InvalidOperationException, "a game exception is not swallowed by the lifecycle guard"); }
            Console.WriteLine($"ALL {checks} VANILLA CHECKS PASSED (offline; Unity/Mono loading and the in-game log remain a playtest item)");
        }
        finally { owner.UnpatchAll(owner.Id); fixture.UnpatchAll(fixture.Id); AccessTools.Field(perf, "Verified").SetValue(null, false); }
    }
    // LogoReadback.Rewrite against the game's own BusinessLogoGenerator.RequestReadback (the same body on Windows 3682 and
    // the Mac game): exactly the support read becomes ldarg.0 + UsesReadback, and changed bodies refuse.
    static void LogoReadbackChecks(Assembly mod, Assembly game, Action<bool, string> Check)
    {
        var feature = mod.GetType("CityPerformance.LogoReadback", true);
        var rewrite = AccessTools.Method(feature, "Rewrite");
        var uses = AccessTools.Method(feature, "UsesReadback");
        var method = AccessTools.DeclaredMethod(game.GetType("BusinessLogoGenerator", true), "RequestReadback");
        bool IsCall(CodeInstruction i, string type, string name) => i.operand is MethodBase m && m.DeclaringType?.FullName == type && m.Name == name;
        bool IsSupport(CodeInstruction i) => IsCall(i, "UnityEngine.SystemInfo", "get_supportsAsyncGPUReadback");
        var original = PatchProcessor.GetOriginalInstructions(method);
        List<CodeInstruction> Rewrite(List<CodeInstruction> code) => ((IEnumerable<CodeInstruction>)rewrite.Invoke(null, new object[] { code })).ToList();
        var changed = Rewrite(original);
        int at = original.FindIndex(IsSupport);
        Check(at > 0 && changed.Count == original.Count + 1 && changed[at].opcode == System.Reflection.Emit.OpCodes.Ldarg_0 &&
            changed[at + 1].opcode == System.Reflection.Emit.OpCodes.Call && Equals(changed[at + 1].operand, uses) &&
            Enumerable.Range(0, at).All(i => changed[i].opcode == original[i].opcode && Equals(changed[i].operand, original[i].operand)) &&
            Enumerable.Range(at + 1, original.Count - at - 1).All(i => changed[i + 1].opcode == original[i].opcode && Equals(changed[i + 1].operand, original[i].operand)),
            "logo readback rewrite replaces only the supportsAsyncGPUReadback read with UsesReadback(renderTexture)");
        Check(changed.Count(IsSupport) == 0 && changed.Count(i => IsCall(i, "UnityEngine.Rendering.AsyncGPUReadback", "Request")) == 1,
            "logo readback rewrite keeps the game's one AsyncGPUReadback.Request");
        Check(IsSupport(original[at]) && original.Count == changed.Count - 1, "logo readback rewrite never mutates another transpiler's instructions");
        bool Refuses(Func<List<CodeInstruction>, List<CodeInstruction>> change)
        {
            try { Rewrite(change(original.Select(i => new CodeInstruction(i)).ToList())); return false; }
            catch (TargetInvocationException e) { return e.InnerException is InvalidOperationException; }
        }
        Check(Refuses(c => c.Where(i => !IsSupport(i)).ToList()), "logo readback: a body without the support read refuses");
        Check(Refuses(c => { int i = c.FindIndex(IsSupport); c.Insert(i, new CodeInstruction(c[i])); c.Insert(i + 1, new CodeInstruction(System.Reflection.Emit.OpCodes.Pop)); return c; }),
            "logo readback: a body with two support reads refuses");
        Check(Refuses(c => c.Where(i => !IsCall(i, "UnityEngine.Rendering.AsyncGPUReadback", "Request")).ToList()), "logo readback: a body without its AsyncGPUReadback.Request refuses");
        Check(Refuses(c => { int i = c.FindIndex(IsSupport); c.Insert(i + 1, new CodeInstruction(System.Reflection.Emit.OpCodes.Nop)); return c; }),
            "logo readback: a support read not stored straight into usesReadback refuses");
    }

    // PortraitCache.CaptureShape against the game's own CaptureScreenRenderAsync, plus changed bodies that must refuse.
    // Expected values per OS are the ones docs/reviews/2026-12-16-macos-build.md records for Windows 3682 and the Mac game.
    static void PortraitShapeChecks(Assembly mod, Assembly game, Action<bool, string> Check)
    {
        var generator = game.GetType("Character.Customization.PortraitGenerator", true);
        var shapeType = mod.GetType("CityPerformance.CaptureShape", true);
        var read = AccessTools.Method(shapeType, "Read");
        var capture = AccessTools.DeclaredMethod(generator, "CaptureScreenRenderAsync");
        int format = Convert.ToInt32(AccessTools.Field(generator, "ReadbackFormat").GetRawConstantValue());
        int depth = Convert.ToInt32(AccessTools.Field(generator, "DepthBufferBits").GetRawConstantValue());
        object Read(List<CodeInstruction> code) { var a = new object[] { code, format, depth, null }; return read.Invoke(null, a); }
        int Get(object shape, string field) => (int)AccessTools.Field(shapeType, field).GetValue(shape);
        var original = PatchProcessor.GetOriginalInstructions(capture);
        var actual = Read(original);
        Check(actual != null, "portrait capture shape recognised in this game: " + actual);
        string os = GateOptions.Os;
        if (os == "windows")
            Check(format == 5 && Get(actual, "TextureFormat") == 5 && Get(actual, "GraphicsFormat") == -1 && Get(actual, "Usage") == -1 && Get(actual, "Depth") == 24,
                "Windows: RenderTexture(w,h,24), ARGB32 screenshot and readback, no device check (unchanged from 0.6.0 before the fix)");
        else
            Check(format == 4 && Get(actual, "TextureFormat") == 4 && Get(actual, "GraphicsFormat") == 4 && Get(actual, "Usage") == 9 && Get(actual, "Depth") == 24,
                "Mac: RenderTexture(w,h,24,R8G8B8A8_SRGB), RGBA32 screenshot and readback, readback support check with FormatUsage.ReadPixels");
        bool Refuses(Func<CodeInstruction, bool> pick, Func<List<CodeInstruction>, List<CodeInstruction>> change)
        {
            var copy = original.Select(i => new CodeInstruction(i)).ToList();
            return original.Any(pick) && Read(change(copy)) == null;
        }
        bool IsCall(CodeInstruction i, string type, string name) => i.operand is MethodBase m && m.DeclaringType?.FullName == type && m.Name == name;
        Check(Refuses(i => IsCall(i, "UnityEngine.Rendering.AsyncGPUReadback", "Request"), c => c.Where(i => !IsCall(i, "UnityEngine.Rendering.AsyncGPUReadback", "Request")).ToList()),
            "body without its AsyncGPUReadback.Request is not mirrored");
        Check(Refuses(i => IsCall(i, "UnityEngine.RenderTexture", ".ctor"), c => { int at = c.FindIndex(i => IsCall(i, "UnityEngine.RenderTexture", ".ctor")); c.Insert(at, new CodeInstruction(c[at])); return c; }),
            "body with two RenderTexture constructions is not mirrored");
        Check(Refuses(i => IsCall(i, "UnityEngine.Texture2D", ".ctor"), c => { int at = c.FindIndex(i => IsCall(i, "UnityEngine.Texture2D", ".ctor")); c[at - 2] = new CodeInstruction(System.Reflection.Emit.OpCodes.Ldc_I4, 63); return c; }),
            "screenshot format that differs from ReadbackFormat is not mirrored");
        if (os != "windows")
            Check(Refuses(i => IsCall(i, "UnityEngine.SystemInfo", "IsFormatSupported"), c => c.Where(i => !IsCall(i, "UnityEngine.SystemInfo", "IsFormatSupported")).ToList()),
                "half a device check (support flag without format check) is not mirrored");
    }
}
