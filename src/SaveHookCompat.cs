using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.ExceptionServices;
using HarmonyLib;

namespace CityPerformance
{
    // Audited composition with HART modpack save hooks on SaveGameManager / SaveGameSerializationHelper:
    // - FoodTrucks.SaveGuard.SerializePrefix: ensures FoodTrucks' save block is present in modData before snapshot capture.
    // - FoodTrucks.VehicleTodos.SerializePrefix / SerializeFinalizer: strips transient FoodTrucks todos
    //   before snapshot capture and restores them into live GameInstance immediately after capture.
    // - FoodTrucks.TestBridgeCommands.SerializeFinalizer / CompressFinalizer (-foodtrucks-test only): notifies
    //   the bridge's save watcher when BackgroundSaves completes serialization and publication off-thread.
    // - PersistentCity.Runtime.NativeSaveHandOff.SavePrefix / SavePostfix: run natively on SaveGameManager.Save
    //   (SavePostfix records the managed thread id of _saveGameSaveThread, which stays our Worker thread).
    // - PersistentCity.Runtime.NativeSaveHandOff.CompressPrefix: splices PersistentCity's background-encoded
    //   population payload into the serialized binary and compresses it into the worker's staging file.
    internal static class SaveHookCompat
    {
        private static MethodInfo saveGuardPrefix;
        private static MethodInfo vehicleTodosPrefix;
        private static MethodInfo vehicleTodosFinalizer;
        private static MethodInfo bridgeSerializeFinalizer;
        private static MethodInfo bridgeCompressFinalizer;
        private static MethodInfo pcCompressPrefix;
        private static bool loggedFoodTrucks;
        private static bool loggedPersistentCity;
        private static readonly List<string> conflicts = new List<string>();

        internal static bool HasPersistentCityCompress => pcCompressPrefix != null;
        internal static string LastReason => conflicts.Count == 0 ? null : string.Join("; ", conflicts);

        internal static void ResetBindings()
        {
            saveGuardPrefix = null;
            vehicleTodosPrefix = null;
            vehicleTodosFinalizer = null;
            bridgeSerializeFinalizer = null;
            bridgeCompressFinalizer = null;
            pcCompressPrefix = null;
            conflicts.Clear();
        }

        internal static bool CollectForeignConflicts(MethodBase target, Patches info)
        {
            if (info == null) return false;
            string targetType = target?.DeclaringType?.Name;
            string targetName = target?.Name;
            int before = conflicts.Count;

            CheckList(info.Prefixes, targetType, targetName, "prefix");
            CheckList(info.Postfixes, targetType, targetName, "postfix");
            CheckList(info.Finalizers, targetType, targetName, "finalizer");
            CheckList(info.Transpilers, targetType, targetName, "transpiler");
            return conflicts.Count > before;
        }

        private static void CheckList(IEnumerable<Patch> patches, string targetType, string targetName, string patchKind)
        {
            if (patches == null) return;
            foreach (var p in patches)
            {
                if (p == null || string.Equals(p.owner, PerformanceMod.Id, StringComparison.Ordinal)) continue;
                var m = p.PatchMethod;
                if (m == null || m.DeclaringType == null)
                {
                    conflicts.Add("null-patch on " + targetType + "." + targetName + " owner=" + p.owner + " kind=" + patchKind);
                    continue;
                }
                string asm;
                try { asm = m.DeclaringType.Assembly.GetName().Name; }
                catch
                {
                    conflicts.Add("asm-read-failed on " + targetType + "." + targetName + " owner=" + p.owner);
                    continue;
                }
                if (!SaveHookCompatCore.IsAuditedHook(p.owner, asm, targetType, targetName, m.DeclaringType.FullName, m.Name, patchKind))
                {
                    conflicts.Add("patch " + targetType + "." + targetName + " owner=" + p.owner + " asm=" + asm +
                        " method=" + m.DeclaringType.FullName + "." + m.Name + " kind=" + patchKind);
                    continue;
                }
                if (!BindAndVerifySignature(m))
                {
                    conflicts.Add("signature " + targetType + "." + targetName + " owner=" + p.owner +
                        " method=" + m.DeclaringType.FullName + "." + m.Name + " kind=" + patchKind);
                }
            }
        }

        private static bool BindAndVerifySignature(MethodInfo m)
        {
            if (!m.IsStatic) return false;
            string typeName = m.DeclaringType.FullName;
            var ps = m.GetParameters();
            if (typeName == "FoodTrucks.SaveGuard" && m.Name == "SerializePrefix")
            {
                if (ps.Length != 1 || ps[0].ParameterType != typeof(GameInstance)) return false;
                saveGuardPrefix = m;
                return true;
            }
            if (typeName == "FoodTrucks.VehicleTodos" && m.Name == "SerializePrefix")
            {
                if (ps.Length != 2 || ps[0].ParameterType != typeof(GameInstance) || !ps[1].IsOut) return false;
                vehicleTodosPrefix = m;
                return true;
            }
            if (typeName == "FoodTrucks.VehicleTodos" && m.Name == "SerializeFinalizer")
            {
                if (ps.Length != 3 || ps[0].ParameterType != typeof(Exception) || ps[1].ParameterType != typeof(GameInstance)) return false;
                vehicleTodosFinalizer = m;
                return true;
            }
            if (typeName == "FoodTrucks.TestBridgeCommands" && m.Name == "SerializeFinalizer")
            {
                if (ps.Length != 3 || ps[0].ParameterType != typeof(string) || ps[1].ParameterType != typeof(bool) || ps[2].ParameterType != typeof(Exception)) return false;
                bridgeSerializeFinalizer = m;
                return true;
            }
            if (typeName == "FoodTrucks.TestBridgeCommands" && m.Name == "CompressFinalizer")
            {
                if (ps.Length != 4 || ps[0].ParameterType != typeof(string) || ps[1].ParameterType != typeof(string) || ps[2].ParameterType != typeof(bool) || ps[3].ParameterType != typeof(Exception)) return false;
                bridgeCompressFinalizer = m;
                return true;
            }
            if (typeName == "PersistentCity.Runtime.NativeSaveHandOff")
            {
                if ((m.Name == "SavePrefix" || m.Name == "SavePostfix") && m.ReturnType == typeof(void) && ps.Length == 0)
                    return true;
                if (m.Name == "CompressPrefix" && m.ReturnType == typeof(bool) && ps.Length == 3 &&
                    ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(string) &&
                    ps[2].ParameterType == typeof(bool).MakeByRefType())
                {
                    pcCompressPrefix = m;
                    return true;
                }
            }
            return false;
        }

        // Runs FoodTrucks SaveGuard + VehicleTodos prefix before BackgroundSaves captures GameInstance.
        // Returns the opaque VehicleTodos __state to pass to AfterCapture in a finally block.
        internal static object BeforeCapture(GameInstance source)
        {
            if (source == null) return null;
            if (!loggedFoodTrucks && (saveGuardPrefix != null || vehicleTodosPrefix != null || bridgeSerializeFinalizer != null))
            {
                loggedFoodTrucks = true;
                PerformanceMod.Log("AUTOSAVE composing with audited FoodTrucks save hooks (SaveGuard/VehicleTodos" +
                    (bridgeSerializeFinalizer != null ? "/TestBridge" : "") + ").");
            }
            if (!loggedPersistentCity && pcCompressPrefix != null)
            {
                loggedPersistentCity = true;
                PerformanceMod.Log("AUTOSAVE composing with audited PersistentCity NativeSaveHandOff.");
            }
            if (saveGuardPrefix != null)
                saveGuardPrefix.Invoke(null, new object[] { source });
            if (vehicleTodosPrefix != null)
            {
                object[] args = new object[] { source, null };
                vehicleTodosPrefix.Invoke(null, args);
                return args[1];
            }
            return null;
        }

        internal static void AfterCapture(GameInstance source, object todoState, Exception exception)
        {
            if (vehicleTodosFinalizer != null && source != null)
                vehicleTodosFinalizer.Invoke(null, new object[] { exception, source, todoState });
        }

        // Invokes PersistentCity's CompressPrefix on the worker thread.
        // Returns true if PersistentCity handled compression (with pcSuccess indicating whether splice/compression succeeded);
        // returns false if PersistentCity had no pending hand-off and CityPerformance should compress normally.
        internal static bool TryPersistentCityCompress(string nativeTempPath, string outputPath, out bool pcSuccess)
        {
            pcSuccess = false;
            var prefix = pcCompressPrefix;
            if (prefix == null) return false;
            try
            {
                object[] args = new object[] { nativeTempPath, outputPath, false };
                bool runOriginal = (bool)prefix.Invoke(null, args);
                if (runOriginal) return false;
                pcSuccess = (bool)args[2];
                return true;
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                return false;
            }
        }

        internal static void NotifyBridgeSerialize(string tempPath, bool ok, Exception exception)
        {
            if (bridgeSerializeFinalizer == null || string.IsNullOrEmpty(tempPath)) return;
            try { bridgeSerializeFinalizer.Invoke(null, new object[] { tempPath, ok, exception }); }
            catch (Exception e) { PerformanceMod.Log("AUTOSAVE FoodTrucks bridge serialize notify error: " + e.Message); }
        }

        internal static void NotifyBridgeCompress(string tempPath, string outputPath, bool ok, Exception exception)
        {
            if (bridgeCompressFinalizer == null || string.IsNullOrEmpty(outputPath)) return;
            try { bridgeCompressFinalizer.Invoke(null, new object[] { tempPath ?? "", outputPath, ok, exception }); }
            catch (Exception e) { PerformanceMod.Log("AUTOSAVE FoodTrucks bridge compress notify error: " + e.Message); }
        }
    }
}
