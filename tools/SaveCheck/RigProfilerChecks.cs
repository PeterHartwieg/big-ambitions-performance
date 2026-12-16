using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

// The agent rig's save profiler (owner agent-rig.save-campaign, assembly AgentRigOps) as AUTOSAVE sees it: its 14 timing
// hooks on the guarded save methods plus its serialize-hold finalizer on Odin's BinaryDataWriter.FlushToStream. The
// patch methods are emitted stand-ins with the rig's names and signatures; the rig install is never read. Runs last in
// --hooks because an AgentTestRuntime assembly, once present, stays loaded for the process.
static class RigProfilerChecks
{
    private const string Owner = "agent-rig.save-campaign";

    public static void Run(Assembly game, Assembly mod, Action<bool, string> check)
    {
        var type = mod.GetType("CityPerformance.BackgroundSaves", true);
        var snapshot = mod.GetType("CityPerformance.GameSaveSnapshot", true);
        bool Conflict() => (bool)AccessTools.Method(type, "Conflict").Invoke(null, null);
        bool OdinRefused() => (bool)AccessTools.Method(snapshot, "ForeignFormatterOrMultiplayer").Invoke(null, null);
        string OdinReason() => (string)AccessTools.Field(snapshot, "LastForeignReason").GetValue(null);
        var manager = game.GetType("SaveGameManager", true);
        var helper = game.GetType("SaveGameSerializationHelper", true);
        var saveStruct = manager.GetNestedType("SaveGameStruct", BindingFlags.Public | BindingFlags.NonPublic);
        var odin = Assembly.Load("OdinSerializer");
        var flush = AccessTools.DeclaredMethod(odin.GetType("OdinSerializer.BinaryDataWriter", true), "FlushToStream", Type.EmptyTypes);
        var saveWorld = EmitSaveWorld();
        HarmonyMethod Hm(string name) => new HarmonyMethod(saveWorld.GetMethod(name, BindingFlags.Public | BindingFlags.Static));
        var rig = new Harmony(Owner);
        var other = new Harmony("cityperformance.offline-odin-conflict");
        AccessTools.Field(type, "Faulted").SetValue(null, false);
        try
        {
            void Pair(MethodBase target, string prefix, string finalizer) => rig.Patch(target, prefix: Hm(prefix), finalizer: Hm(finalizer));
            Pair(AccessTools.DeclaredMethod(manager, "Save", new[] { manager.GetNestedType("SaveType", BindingFlags.Public | BindingFlags.NonPublic), typeof(string), typeof(string) }), "SavePrefix", "SaveFinalizer");
            Pair(AccessTools.DeclaredMethod(manager, "SerializeSaveGame", new[] { typeof(object) }), "PhasePrefix", "PhaseFinalizer");
            Pair(AccessTools.DeclaredMethod(manager, "CompressSaveGame", new[] { typeof(object) }), "PhasePrefix", "PhaseFinalizer");
            Pair(AccessTools.DeclaredMethod(helper, "DeserializeBinaryData", new[] { typeof(string) }), "PhasePrefix", "PhaseFinalizer");
            Pair(AccessTools.DeclaredMethod(manager, "Load", new[] { saveStruct, typeof(bool) }), "LoadPrefix", "PhaseFinalizer");
            Pair(AccessTools.DeclaredMethod(manager, "LoadAsync", new[] { saveStruct, typeof(bool) }), "LoadPrefix", "AsyncFinalizer");
            Pair(AccessTools.DeclaredMethod(helper, "DeserializeBinaryDataAsync", new[] { typeof(string), typeof(IProgress<(float, string)>) }), "PhasePrefix", "AsyncFinalizer");
            rig.Patch(flush, finalizer: Hm("SerializeHoldFinalizer"));
            check(!(bool)AccessTools.Field(type, "Faulted").GetValue(null), "rig save profiler hooks install beside CP's save transpiler");

            bool rigLoaded = AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "AgentTestRuntime");
            if (!rigLoaded)
            {
                check(Conflict(), "rig save profiler refuses AUTOSAVE without the agent rig runtime");
                check(OdinRefused() && OdinReason().Contains("rig-only hooks present without the agent rig runtime"), "rig Odin serialize hold refuses without the agent rig runtime");
                AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("AgentTestRuntime"), AssemblyBuilderAccess.Run).DefineDynamicModule("AgentTestRuntime");
            }
            else Console.WriteLine("INFO AgentTestRuntime already loaded by this game copy; the no-runtime refusal is covered by tests/Tests.csproj");
            check(!Conflict(), "rig save profiler composes with AUTOSAVE with the agent rig runtime");
            check(!OdinRefused(), "rig save profiler and its Odin serialize hold together pass the Odin check");

            rig.Patch(flush, prefix: Hm("PhasePrefix"));
            check(OdinRefused() && OdinReason().Contains("hook set differs"), "an extra rig Odin hook refuses");
            rig.Unpatch(flush, saveWorld.GetMethod("PhasePrefix"));
            check(!OdinRefused(), "removing the extra rig Odin hook restores acceptance");

            other.Patch(AccessTools.PropertyGetter(odin.GetType("OdinSerializer.SerializationPolicies", true), "Unity"), prefix: new HarmonyMethod(typeof(RigProfilerChecks), nameof(Noop)));
            check(OdinRefused() && OdinReason().Contains("cityperformance.offline-odin-conflict"), "another owner's Odin patch still refuses beside the rig hold");
            other.UnpatchAll(other.Id);

            rig.Unpatch(flush, HarmonyPatchType.All, Owner);
            check(!OdinRefused(), "rig save hooks without the Odin hold pass the Odin check");
        }
        finally { other.UnpatchAll(other.Id); rig.UnpatchAll(Owner); }
        check(!Conflict() && !OdinRefused(), "save path is clean after the rig profiler is removed");
    }

    private static void Noop() { }

    // Public static void stand-ins named and typed like AgentRigOps.SaveWorld's hooks; each body only returns.
    private static Type EmitSaveWorld()
    {
        var module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("AgentRigOps"), AssemblyBuilderAccess.Run).DefineDynamicModule("AgentRigOps");
        var builder = module.DefineType("AgentRigOps.SaveWorld", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        void Method(string name, params (Type type, string name)[] parameters)
        {
            var m = builder.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, typeof(void), parameters.Select(p => p.type).ToArray());
            for (int i = 0; i < parameters.Length; i++) m.DefineParameter(i + 1, ParameterAttributes.None, parameters[i].name);
            m.GetILGenerator().Emit(OpCodes.Ret);
        }
        Method("SavePrefix", (typeof(object), "__0"), (typeof(string), "__1"));
        Method("SaveFinalizer", (typeof(Exception), "__exception"), (typeof(bool), "__result"));
        Method("PhasePrefix", (typeof(MethodBase), "__originalMethod"));
        Method("PhaseFinalizer", (typeof(MethodBase), "__originalMethod"), (typeof(Exception), "__exception"));
        Method("LoadPrefix", (typeof(MethodBase), "__originalMethod"));
        Method("AsyncFinalizer", (typeof(MethodBase), "__originalMethod"), (typeof(Exception), "__exception"), (typeof(object), "__result"));
        Method("SerializeHoldFinalizer", (typeof(object), "__instance"));
        return builder.CreateType();
    }
}
