using System;

namespace CityPerformance
{
    // Pure, Unity-free allowlist for audited HART modpack Harmony save hooks:
    // - FoodTrucks (foodtrucks.mod): SaveGuard, VehicleTodos, TestBridgeCommands on SaveGameSerializationHelper
    // - PersistentCity (persistentcity.save-handoff): NativeSaveHandOff on SaveGameManager.Save & CompressBinaryData
    // Requires exact audited assembly SHA-256 hashes, exact patch kinds, and complete hook groups.
    // Any other owner, assembly, hash, patch kind, transpiler, inner patch, target, or method
    // remains a hard conflict so BackgroundSaves fails closed to native saving.
    public static class SaveHookCompatCore
    {
        public const string FoodTrucksOwner = "foodtrucks.mod";
        public const string FoodTrucksAssembly = "FoodTrucks";
        public const string AuditedFoodTrucksSha256 = "ef8c0c3ec32ec9ee2975ef02911690828ead1b6540d4adaf2d459ea7c9b30d16";

        public const string PersistentCityOwner = "persistentcity.save-handoff";
        public const string PersistentCityAssembly = "PersistentCity";
        public const string AuditedPersistentCitySha256 = "ecc28228b99bc53ff0185d7b911c641a61f07912de052e56bcab46595a283bae";

        public static bool IsAuditedHook(string owner, string patchAssembly, string assemblySha256,
            string targetTypeName, string targetMethodName, string patchTypeFullName, string patchMethodName, string patchKind)
        {
            if (string.IsNullOrEmpty(patchKind) || string.IsNullOrEmpty(assemblySha256))
                return false;
            if (!string.Equals(patchKind, "prefix", StringComparison.Ordinal) &&
                !string.Equals(patchKind, "postfix", StringComparison.Ordinal) &&
                !string.Equals(patchKind, "finalizer", StringComparison.Ordinal))
                return false;

            if (string.Equals(owner, FoodTrucksOwner, StringComparison.Ordinal) &&
                string.Equals(patchAssembly, FoodTrucksAssembly, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(assemblySha256, AuditedFoodTrucksSha256, StringComparison.OrdinalIgnoreCase))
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
                string.Equals(patchAssembly, PersistentCityAssembly, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(assemblySha256, AuditedPersistentCitySha256, StringComparison.OrdinalIgnoreCase))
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

        public static bool ValidateHookGroups(bool hasVehicleTodosPrefix, bool hasVehicleTodosFinalizer, bool vehicleTodosStateMatches,
            bool hasPcSavePrefix, bool hasPcSavePostfix, bool hasPcCompressPrefix, out string reason)
        {
            if (hasVehicleTodosPrefix != hasVehicleTodosFinalizer)
            {
                reason = "incomplete FoodTrucks.VehicleTodos hook pair (prefix=" + hasVehicleTodosPrefix + ", finalizer=" + hasVehicleTodosFinalizer + ")";
                return false;
            }
            if (hasVehicleTodosPrefix && !vehicleTodosStateMatches)
            {
                reason = "mismatched FoodTrucks.VehicleTodos state parameter types between prefix and finalizer";
                return false;
            }
            if ((hasPcSavePrefix || hasPcSavePostfix || hasPcCompressPrefix) &&
                !(hasPcSavePrefix && hasPcSavePostfix && hasPcCompressPrefix))
            {
                reason = "incomplete PersistentCity.NativeSaveHandOff hook group (savePrefix=" + hasPcSavePrefix +
                    ", savePostfix=" + hasPcSavePostfix + ", compressPrefix=" + hasPcCompressPrefix + ")";
                return false;
            }
            reason = null;
            return true;
        }
    }
}
