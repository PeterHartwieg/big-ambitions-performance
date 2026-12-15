using System;

namespace CityPerformance
{
    // Pure, Unity-free allowlist for audited HART modpack Harmony save hooks:
    // - FoodTrucks (foodtrucks.mod): SaveGuard, VehicleTodos, TestBridgeCommands on SaveGameSerializationHelper
    // - PersistentCity (persistentcity.save-handoff): NativeSaveHandOff on SaveGameManager.Save & CompressBinaryData
    // Any other owner, assembly, patch kind, transpiler, target, or method remains a hard conflict
    // so BackgroundSaves fails closed to native saving.
    public static class SaveHookCompatCore
    {
        public const string FoodTrucksOwner = "foodtrucks.mod";
        public const string FoodTrucksAssembly = "FoodTrucks";
        public const string PersistentCityOwner = "persistentcity.save-handoff";
        public const string PersistentCityAssembly = "PersistentCity";

        public static bool IsAuditedHook(string owner, string patchAssembly, string targetTypeName, string targetMethodName,
            string patchTypeFullName, string patchMethodName, string patchKind)
        {
            if (string.IsNullOrEmpty(patchKind) || string.Equals(patchKind, "transpiler", StringComparison.Ordinal))
                return false;

            if (string.Equals(owner, FoodTrucksOwner, StringComparison.Ordinal) &&
                string.Equals(patchAssembly, FoodTrucksAssembly, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(targetTypeName, "SaveGameSerializationHelper", StringComparison.Ordinal))
                    return false;

                if (string.Equals(targetMethodName, "SerializeBinaryData", StringComparison.Ordinal))
                {
                    if (string.Equals(patchKind, "prefix", StringComparison.Ordinal) &&
                        string.Equals(patchTypeFullName, "FoodTrucks.SaveGuard", StringComparison.Ordinal) &&
                        string.Equals(patchMethodName, "SerializePrefix", StringComparison.Ordinal))
                        return true;
                    if (string.Equals(patchTypeFullName, "FoodTrucks.VehicleTodos", StringComparison.Ordinal) &&
                        ((string.Equals(patchKind, "prefix", StringComparison.Ordinal) && string.Equals(patchMethodName, "SerializePrefix", StringComparison.Ordinal)) ||
                         (string.Equals(patchKind, "finalizer", StringComparison.Ordinal) && string.Equals(patchMethodName, "SerializeFinalizer", StringComparison.Ordinal))))
                        return true;
                    if (string.Equals(patchKind, "finalizer", StringComparison.Ordinal) &&
                        string.Equals(patchTypeFullName, "FoodTrucks.TestBridgeCommands", StringComparison.Ordinal) &&
                        string.Equals(patchMethodName, "SerializeFinalizer", StringComparison.Ordinal))
                        return true;
                    return false;
                }

                if (string.Equals(targetMethodName, "CompressBinaryData", StringComparison.Ordinal))
                {
                    return string.Equals(patchKind, "finalizer", StringComparison.Ordinal) &&
                        string.Equals(patchTypeFullName, "FoodTrucks.TestBridgeCommands", StringComparison.Ordinal) &&
                        string.Equals(patchMethodName, "CompressFinalizer", StringComparison.Ordinal);
                }

                return false;
            }

            if (string.Equals(owner, PersistentCityOwner, StringComparison.Ordinal) &&
                string.Equals(patchAssembly, PersistentCityAssembly, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(patchTypeFullName, "PersistentCity.Runtime.NativeSaveHandOff", StringComparison.Ordinal))
                    return false;

                if (string.Equals(targetTypeName, "SaveGameManager", StringComparison.Ordinal) &&
                    string.Equals(targetMethodName, "Save", StringComparison.Ordinal))
                {
                    if (string.Equals(patchKind, "prefix", StringComparison.Ordinal) &&
                        string.Equals(patchMethodName, "SavePrefix", StringComparison.Ordinal))
                        return true;
                    if (string.Equals(patchKind, "postfix", StringComparison.Ordinal) &&
                        string.Equals(patchMethodName, "SavePostfix", StringComparison.Ordinal))
                        return true;
                    return false;
                }

                if (string.Equals(targetTypeName, "SaveGameSerializationHelper", StringComparison.Ordinal) &&
                    string.Equals(targetMethodName, "CompressBinaryData", StringComparison.Ordinal))
                {
                    return string.Equals(patchKind, "prefix", StringComparison.Ordinal) &&
                        string.Equals(patchMethodName, "CompressPrefix", StringComparison.Ordinal);
                }

                return false;
            }

            return false;
        }
    }
}
