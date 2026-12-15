using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using HarmonyLib;

namespace CityPerformance
{
    // Audited composition with HART modpack save hooks on SaveGameManager / SaveGameSerializationHelper:
    // - FoodTrucks (exact audited SHA-256): SaveGuard.SerializePrefix, VehicleTodos.SerializePrefix/Finalizer,
    //   and TestBridgeCommands.SerializeFinalizer/CompressFinalizer.
    // - PersistentCity (exact audited SHA-256): NativeSaveHandOff.SavePrefix/SavePostfix (native on Save)
    //   and CompressPrefix (invoked on our worker thread to splice PersistentCity's population payload).
    internal static class SaveHookCompat
    {
        private static readonly FieldInfo innerPrefixesField = typeof(Patches).GetField("InnerPrefixes", BindingFlags.Public | BindingFlags.Instance);
        private static readonly FieldInfo innerPostfixesField = typeof(Patches).GetField("InnerPostfixes", BindingFlags.Public | BindingFlags.Instance);
        private static readonly Dictionary<Assembly, string> assemblyHashCache = new Dictionary<Assembly, string>();

        private static MethodInfo saveGuardPrefix;
        private static MethodInfo vehicleTodosPrefix;
        private static Type vehicleTodosPrefixStateType;
        private static MethodInfo vehicleTodosFinalizer;
        private static Type vehicleTodosFinalizerStateType;
        private static MethodInfo bridgeSerializeFinalizer;
        private static MethodInfo bridgeCompressFinalizer;
        private static MethodInfo pcSavePrefix;
        private static MethodInfo pcSavePostfix;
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
            vehicleTodosPrefixStateType = null;
            vehicleTodosFinalizer = null;
            vehicleTodosFinalizerStateType = null;
            bridgeSerializeFinalizer = null;
            bridgeCompressFinalizer = null;
            pcSavePrefix = null;
            pcSavePostfix = null;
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
            if (innerPrefixesField == null || innerPostfixesField == null)
            {
                conflicts.Add("Harmony InnerPrefixes/InnerPostfixes fields unreadable on " + targetType + "." + targetName);
            }
            else
            {
                CheckList(innerPrefixesField.GetValue(info) as IEnumerable<Patch>, targetType, targetName, "innerprefix");
                CheckList(innerPostfixesField.GetValue(info) as IEnumerable<Patch>, targetType, targetName, "innerpostfix");
            }
            return conflicts.Count > before;
        }

        internal static bool ValidateCompleteGroups()
        {
            bool stateMatch = vehicleTodosPrefixStateType != null && vehicleTodosPrefixStateType == vehicleTodosFinalizerStateType;
            if (!SaveHookCompatCore.ValidateHookGroups(
                vehicleTodosPrefix != null, vehicleTodosFinalizer != null, stateMatch,
                pcSavePrefix != null, pcSavePostfix != null, pcCompressPrefix != null,
                out string reason))
            {
                conflicts.Add(reason);
                return false;
            }
            return true;
        }

        private static string GetAssemblySha256(Assembly asm)
        {
            if (asm == null) return null;
            if (assemblyHashCache.TryGetValue(asm, out string cached)) return cached;
            try
            {
                string path = asm.Location;
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                using (var sha = SHA256.Create())
                using (var file = File.OpenRead(path))
                {
                    string hex = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
                    assemblyHashCache[asm] = hex;
                    return hex;
                }
            }
            catch { return null; }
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
                var asm = m.DeclaringType.Assembly;
                string asmName;
                try { asmName = asm.GetName().Name; }
                catch
                {
                    conflicts.Add("asm-read-failed on " + targetType + "." + targetName + " owner=" + p.owner);
                    continue;
                }
                string sha = GetAssemblySha256(asm);
                if (!SaveHookCompatCore.IsAuditedHook(p.owner, asmName, sha, targetType, targetName, m.DeclaringType.FullName, m.Name, patchKind))
                {
                    conflicts.Add("patch " + targetType + "." + targetName + " owner=" + p.owner + " asm=" + asmName +
                        " sha=" + (sha ?? "unreadable") + " method=" + m.DeclaringType.FullName + "." + m.Name + " kind=" + patchKind);
                    continue;
                }
                if (!BindAndVerifySignature(m))
                {
                    conflicts.Add("signature/duplicate " + targetType + "." + targetName + " owner=" + p.owner +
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
                if (saveGuardPrefix != null || m.ReturnType != typeof(void) || ps.Length != 1 || ps[0].ParameterType != typeof(GameInstance)) return false;
                saveGuardPrefix = m;
                return true;
            }
            if (typeName == "FoodTrucks.VehicleTodos" && m.Name == "SerializePrefix")
            {
                if (vehicleTodosPrefix != null || m.ReturnType != typeof(void) || ps.Length != 2 ||
                    ps[0].ParameterType != typeof(GameInstance) || !ps[1].IsOut || !ps[1].ParameterType.IsByRef) return false;
                vehicleTodosPrefix = m;
                vehicleTodosPrefixStateType = ps[1].ParameterType.GetElementType();
                return true;
            }
            if (typeName == "FoodTrucks.VehicleTodos" && m.Name == "SerializeFinalizer")
            {
                if (vehicleTodosFinalizer != null || m.ReturnType != typeof(Exception) || ps.Length != 3 ||
                    ps[0].ParameterType != typeof(Exception) || ps[1].ParameterType != typeof(GameInstance)) return false;
                vehicleTodosFinalizer = m;
                vehicleTodosFinalizerStateType = ps[2].ParameterType;
                return true;
            }
            if (typeName == "FoodTrucks.TestBridgeCommands" && m.Name == "SerializeFinalizer")
            {
                if (bridgeSerializeFinalizer != null || m.ReturnType != typeof(Exception) || ps.Length != 3 ||
                    ps[0].ParameterType != typeof(string) || ps[1].ParameterType != typeof(bool) || ps[2].ParameterType != typeof(Exception)) return false;
                bridgeSerializeFinalizer = m;
                return true;
            }
            if (typeName == "FoodTrucks.TestBridgeCommands" && m.Name == "CompressFinalizer")
            {
                if (bridgeCompressFinalizer != null || m.ReturnType != typeof(Exception) || ps.Length != 4 ||
                    ps[0].ParameterType != typeof(string) || ps[1].ParameterType != typeof(string) ||
                    ps[2].ParameterType != typeof(bool) || ps[3].ParameterType != typeof(Exception)) return false;
                bridgeCompressFinalizer = m;
                return true;
            }
            if (typeName == "PersistentCity.Runtime.NativeSaveHandOff")
            {
                if (m.Name == "SavePrefix" && m.ReturnType == typeof(void) && ps.Length == 0 && pcSavePrefix == null)
                { pcSavePrefix = m; return true; }
                if (m.Name == "SavePostfix" && m.ReturnType == typeof(void) && ps.Length == 0 && pcSavePostfix == null)
                { pcSavePostfix = m; return true; }
                if (m.Name == "CompressPrefix" && m.ReturnType == typeof(bool) && ps.Length == 3 && pcCompressPrefix == null &&
                    ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(string) &&
                    ps[2].ParameterType == typeof(bool).MakeByRefType())
                { pcCompressPrefix = m; return true; }
            }
            return false;
        }

        internal static void BeginCapture(GameInstance source, out bool todosStripped, out object todoState)
        {
            todosStripped = false;
            todoState = null;
            if (source == null) return;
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
            try
            {
                if (saveGuardPrefix != null)
                    saveGuardPrefix.Invoke(null, new object[] { source });
                if (vehicleTodosPrefix != null)
                {
                    object[] args = new object[] { source, null };
                    try
                    {
                        vehicleTodosPrefix.Invoke(null, args);
                        todoState = args[1];
                        todosStripped = true;
                    }
                    catch
                    {
                        todoState = args[1];
                        todosStripped = todoState != null;
                        throw;
                    }
                }
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            }
        }

        internal static void EndCapture(GameInstance source, object todoState, Exception exception)
        {
            if (vehicleTodosFinalizer == null || source == null) return;
            try
            {
                vehicleTodosFinalizer.Invoke(null, new object[] { exception, source, todoState });
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            }
        }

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
