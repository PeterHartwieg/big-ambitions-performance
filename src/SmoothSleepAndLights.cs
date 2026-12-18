using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UI;
using UnityEngine;

namespace CityPerformance
{
    // Prevents multi-hour single-frame stalls ("Not Responding") during TimeMachine sleep/skip,
    // and spreads distant CityBuildingController hourly light updates across frames.
    internal static class SmoothSleepAndLights
    {
        internal static volatile bool Enabled = true, Faulted;
        private static bool installed;
        private static MethodInfo mRunTick, mUpdateLight, mRunMidnightAutoSave, mTryRunPendingMidnightAutoSave;
        private static FieldInfo fPendingMidnightAutoSave;
        private static readonly SleepPacer pacer = new SleepPacer(60f, 30f, 14.0);
        private static readonly DeferredLightQueue lightQueue = new DeferredLightQueue(32, 1.0);
        private static bool inMainTick, drainingLights, deferredMidnightSave;
        private const float NearDistanceSq = 120f * 120f;
        private static long sleepStepsClamped, lightsDeferred, midnightSavesDecoupled;

        internal static void Install()
        {
            installed = false;
            Faulted = false;
            try
            {
                if (!PerformanceMod.Verified)
                {
                    PerformanceMod.Log("Not active: smooth sleep & hourly lights (game version gate off).");
                    return;
                }
                mRunTick = AccessTools.DeclaredMethod(typeof(GameManager), "RunMainGameTick", new[] { typeof(float) });
                mUpdateLight = AccessTools.DeclaredMethod(typeof(CityBuildingController), "UpdateIndoorOutdoorLight", Type.EmptyTypes);
                mRunMidnightAutoSave = AccessTools.DeclaredMethod(typeof(GameManager), "RunMidNightAutoSave", Type.EmptyTypes);
                mTryRunPendingMidnightAutoSave = AccessTools.DeclaredMethod(typeof(GameManager), "TryRunPendingMidnightAutoSave", Type.EmptyTypes);
                fPendingMidnightAutoSave = AccessTools.Field(typeof(GameManager), "PendingMidnightAutoSave");
                if (mRunTick == null || mUpdateLight == null)
                {
                    PerformanceMod.Log("Not active: smooth sleep & hourly lights (method signatures changed).");
                    return;
                }
                if (Conflict())
                {
                    PerformanceMod.Log("Not active: smooth sleep & hourly lights (conflicting patch).");
                    return;
                }
                PerformanceMod.Harmony.Patch(mRunTick,
                    prefix: new HarmonyMethod(typeof(SmoothSleepAndLights), nameof(RunTickPrefix)),
                    finalizer: new HarmonyMethod(typeof(SmoothSleepAndLights), nameof(RunTickFinalizer)));
                PerformanceMod.Harmony.Patch(mUpdateLight,
                    prefix: new HarmonyMethod(typeof(SmoothSleepAndLights), nameof(UpdateLightPrefix)));
                if (mRunMidnightAutoSave != null && mTryRunPendingMidnightAutoSave != null && fPendingMidnightAutoSave != null)
                {
                    PerformanceMod.Harmony.Patch(mRunMidnightAutoSave,
                        prefix: new HarmonyMethod(typeof(SmoothSleepAndLights), nameof(RunMidnightAutoSavePrefix)));
                }
                installed = true;
                PerformanceMod.Log("Active: TimeMachine per-frame pacing, deferred distant hourly building lights, and decoupled Hour-23 midnight autosave; defaults on.");
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Not active: smooth sleep & hourly lights: " + e.Message);
            }
        }

        private static bool Conflict() =>
            ForeignPatches.Conflict(ForeignPatchCatalog.SmoothSleep, "smooth sleep & hourly lights",
                mRunMidnightAutoSave != null ? new[] { mRunTick, mUpdateLight, mRunMidnightAutoSave } : new[] { mRunTick, mUpdateLight });

        private static bool Active => installed && Enabled && !Faulted && PerformanceMod.Loaded && CityEntry.Ready;

        private static void RunTickPrefix(ref float deltaTimeWithMultiplier, out long __state)
        {
            __state = 0;
            if (!Active) return;
            inMainTick = true;
            try
            {
                var tm = InstanceBehavior<UIs>.Instance?.timeMachine;
                if (tm != null && tm.isRunning)
                {
                    float clamped = pacer.ClampStep(deltaTimeWithMultiplier);
                    if (clamped < deltaTimeWithMultiplier)
                    {
                        deltaTimeWithMultiplier = clamped;
                        sleepStepsClamped++;
                    }
                    __state = Stopwatch.GetTimestamp();
                }
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Smooth sleep disabled: " + e.Message);
            }
        }

        private static Exception RunTickFinalizer(long __state, Exception __exception)
        {
            inMainTick = false;
            if (__state != 0)
            {
                double ms = (Stopwatch.GetTimestamp() - __state) * 1000.0 / Stopwatch.Frequency;
                pacer.ObserveFrameMs(ms);
            }
            return __exception;
        }

        private static bool UpdateLightPrefix(CityBuildingController __instance)
        {
            if (!Active || !inMainTick || drainingLights || __instance == null) return true;
            var tm = InstanceBehavior<UIs>.Instance?.timeMachine;
            if (tm != null && tm.isRunning) return true;
            try
            {
                var cam = GameManager.GetMainCamera();
                if (cam != null)
                {
                    Vector3 diff = __instance.transform.position - cam.transform.position;
                    if (diff.sqrMagnitude <= NearDistanceSq) return true;
                }
                lightQueue.Enqueue(__instance.GetInstanceID(), __instance);
                lightsDeferred++;
                return false;
            }
            catch (Exception e)
            {
                Faulted = true;
                lightQueue.Clear();
                PerformanceMod.Log("Deferred hourly lights disabled: " + e.Message);
                return true;
            }
        }

        private static bool RunMidnightAutoSavePrefix()
        {
            if (!Active || !inMainTick || fPendingMidnightAutoSave == null || mTryRunPendingMidnightAutoSave == null) return true;
            var tm = InstanceBehavior<UIs>.Instance?.timeMachine;
            if (tm != null && tm.isRunning) return true;
            try
            {
                var current = SaveGameManager.Current;
                if (current == null || current.Hour != 23 || Helpers.EnergyHelper.goingToHospital || GameManager.preventAutoSave) return true;
                // Decouple the Hour-23 midnight autosave off the hourly tick frame onto the very next quiet frame
                // using the game's own PendingMidnightAutoSave mechanism (0 game-time drift, avoids stacking spikes).
                fPendingMidnightAutoSave.SetValue(null, true);
                deferredMidnightSave = true;
                midnightSavesDecoupled++;
                return false;
            }
            catch (Exception e)
            {
                deferredMidnightSave = false;
                PerformanceMod.Log("Decoupled midnight autosave fell back to native: " + e.Message);
                return true;
            }
        }

        internal static void Tick()
        {
            if (deferredMidnightSave)
            {
                if (UI.Load.LoadScene.isLoading || !PerformanceMod.Loaded || !CityEntry.Ready)
                {
                    deferredMidnightSave = false;
                }
                else if (!GameManager.preventAutoSave && !Helpers.EnergyHelper.goingToHospital && !SaveGameManager.SavingGameInProgress)
                {
                    deferredMidnightSave = false;
                    mTryRunPendingMidnightAutoSave?.Invoke(null, null);
                }
            }
            if (lightQueue.PendingCount == 0) return;
            if (UI.Load.LoadScene.isLoading || !PerformanceMod.Loaded || !CityEntry.Ready)
            {
                lightQueue.Clear();
                return;
            }
            if (!Enabled || Faulted)
            {
                FlushPendingLights();
                return;
            }
            drainingLights = true;
            try
            {
                lightQueue.Drain(target =>
                {
                    var ctrl = target as CityBuildingController;
                    if (ctrl == null) return 0;
                    long start = Stopwatch.GetTimestamp();
                    ctrl.UpdateIndoorOutdoorLight();
                    return (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                });
            }
            finally { drainingLights = false; }
        }

        private static void FlushPendingLights()
        {
            if (lightQueue.PendingCount == 0) return;
            if (UI.Load.LoadScene.isLoading || !PerformanceMod.Loaded || !CityEntry.Ready)
            {
                lightQueue.Clear();
                return;
            }
            drainingLights = true;
            try
            {
                while (lightQueue.PendingCount > 0)
                {
                    lightQueue.Drain(target =>
                    {
                        var ctrl = target as CityBuildingController;
                        if (ctrl != null) ctrl.UpdateIndoorOutdoorLight();
                        return 0;
                    });
                }
            }
            finally { drainingLights = false; }
        }

        internal static void StartCity()
        {
            if (installed && Conflict())
            {
                Faulted = true;
                PerformanceMod.Log("Smooth sleep & hourly lights disabled: late foreign patch detected (owners in the Foreign patch lines above).");
            }
            pacer.Reset();
            lightQueue.Clear();
            inMainTick = false;
            drainingLights = false;
            deferredMidnightSave = false;
            sleepStepsClamped = lightsDeferred = midnightSavesDecoupled = 0;
        }

        internal static void EndCity()
        {
            pacer.Reset();
            lightQueue.Clear();
            inMainTick = false;
            drainingLights = false;
            deferredMidnightSave = false;
        }

        internal static void SetEnabled(bool value)
        {
            Enabled = value;
            if (!value)
            {
                FlushPendingLights();
                if (deferredMidnightSave)
                {
                    deferredMidnightSave = false;
                    if (!GameManager.preventAutoSave && !Helpers.EnergyHelper.goingToHospital && !UI.Load.LoadScene.isLoading)
                        mTryRunPendingMidnightAutoSave?.Invoke(null, null);
                }
            }
            PerformanceMod.Log("Smooth sleep & hourly lights requested=" + value + "; installed=" + installed + "; faulted=" + Faulted);
        }

        internal static void Describe(List<string> output)
        {
            output.Add("smooth_sleep_requested=" + Enabled + "; installed=" + installed + "; faulted=" + Faulted +
                "; sleep_steps_clamped=" + sleepStepsClamped + "; lights_deferred=" + lightsDeferred +
                "; midnight_saves_decoupled=" + midnightSavesDecoupled);
        }
    }
}
