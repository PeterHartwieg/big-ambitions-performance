using System;

namespace CityPerformance
{
    // Pure, Unity-free checks for the HART modpack save hooks AUTOSAVE calls itself. Which owners may hook the
    // save methods at all is decided structurally by ForeignPatchPolicy with the ForeignPatchCatalog.Autosave
    // entries (owner, assembly name, exact set of hooked methods and patch kinds); this class only checks that
    // the hook groups AUTOSAVE invokes are complete.
    public static class SaveHookCompatCore
    {
        public const string FoodTrucksOwner = "foodtrucks.mod";
        public const string PersistentCityOwner = "persistentcity.save-handoff";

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
