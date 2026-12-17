using System;
using System.Reflection;
using HarmonyLib;

namespace CityPerformance
{
    internal static class CinematicDecals
    {
        private static MethodInfo getter;
        private static bool faulted;
        private static double nextConflict;
        internal static void Install()
        {
            try
            {
                var type = Type.GetType("UnityEngine.Rendering.HighDefinition.DecalSystem, Unity.RenderPipelines.HighDefinition.Runtime", false);
                getter = type == null ? null : AccessTools.PropertyGetter(type, "DrawDistance");
                // The game version gate covers the game's HDRP build; the getter's shape is checked here.
                if (!PerformanceMod.Verified || getter == null || getter.ReturnType != typeof(int) || ForeignPatches.Conflict(ForeignPatchCatalog.CinemaDecals, "CINEMA decals", getter)) return;
                PerformanceMod.Harmony.Patch(getter, postfix: new HarmonyMethod(typeof(CinematicDecals), nameof(Distance)));
                PerformanceMod.Log("CINEMA decal distance hook active; authored projector limits retained, global extension capped at 400m.");
            }
            catch (Exception e) { faulted = true; PerformanceMod.Log("CINEMA decals unavailable: " + e.Message); }
        }
        private static void Distance(ref int __result)
        {
            if (faulted || !CinematicWorld.Active) return;
            if (UnityEngine.Time.realtimeSinceStartupAsDouble >= nextConflict)
            { nextConflict = UnityEngine.Time.realtimeSinceStartupAsDouble + 2; if (ForeignPatches.Conflict(ForeignPatchCatalog.CinemaDecals, "CINEMA decals", getter)) { faulted = true; return; } }
            __result = Math.Max(__result, Math.Min(400, (int)Math.Ceiling(__result * CinematicCore.Scale(CinematicWorld.DistancePercent))));
        }
    }
}
