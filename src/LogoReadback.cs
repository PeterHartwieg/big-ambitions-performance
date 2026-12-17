using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace CityPerformance
{
    // BusinessLogoGenerator.RequestReadback asks AsyncGPUReadback for every logo render texture whenever the device
    // supports async readback at all. Its textures come from RenderTexture.GetTemporary(w, h, 24), whose default format
    // is B8G8R8A8_SRGB on Metal, which Unity cannot read back there: every request fails with "'B8G8R8A8_SRGB' doesn't
    // support ReadPixels usage on this platform. Async GPU readback failed." and the game's CompleteCapture then reads
    // the same texture with ReadPixels. This rewrite replaces only the support read that sets PendingCapture.usesReadback,
    // so a texture Unity would refuse goes straight to that ReadPixels fallback (same pixels, no failed request, no error
    // line). Textures the device can read back, which is every logo on Windows, keep the async request.
    // See docs/reviews/2026-12-17-mac-readback-errors.md.
    internal static class LogoReadback
    {
        internal static volatile bool Enabled = true, Faulted;
        private static bool installed, skipLogged;
        private static MethodInfo target;
        private static long readbacks, skipped;
        private static readonly MethodInfo supportsAsync = AccessTools.PropertyGetter(typeof(SystemInfo), nameof(SystemInfo.supportsAsyncGPUReadback));

        internal static void Install()
        {
            installed = false; Faulted = false;
            try
            {
                if (!PerformanceMod.Verified)
                {
                    PerformanceMod.Log("Not active: logo readback check (game version gate off).");
                    return;
                }
                var found = AccessTools.GetDeclaredMethods(typeof(BusinessLogoGenerator)).Where(m => m.Name == "RequestReadback").ToList();
                target = found.Count == 1 ? found[0] : null;
                var parameters = target?.GetParameters();
                if (target == null || !target.IsStatic || parameters.Length != 3 || parameters[0].ParameterType != typeof(RenderTexture) ||
                    parameters[1].ParameterType != typeof(string) || target.ReturnType.Name != "PendingCapture")
                {
                    PerformanceMod.Log("Not active: logo readback check (BusinessLogoGenerator.RequestReadback layout changed; the game's own path runs).");
                    return;
                }
                if (Conflict())
                {
                    PerformanceMod.Log("Not active: logo readback check (conflicting patch).");
                    return;
                }
                // Refuse before patching when the body is not the reviewed one.
                Rewrite(DetailedTrace.Instructions(target)).ToArray();
                PerformanceMod.Harmony.Patch(target, transpiler: new HarmonyMethod(typeof(LogoReadback), nameof(Rewrite)));
                installed = true;
                PerformanceMod.Log("Active: logo readback check; defaults on; business logos the GPU cannot read back use the game's own ReadPixels fallback.");
            }
            catch (Exception e)
            {
                Faulted = true;
                try { if (target != null) PerformanceMod.Harmony.Unpatch(target, AccessTools.Method(typeof(LogoReadback), nameof(Rewrite))); } catch { /* Already logged below. */ }
                PerformanceMod.Log("Not active: logo readback check: " + e.Message);
            }
        }

        // Exactly one supportsAsyncGPUReadback read, stored straight into PendingCapture.usesReadback, and exactly one
        // AsyncGPUReadback.Request after it. The read becomes UsesReadback(renderTexture); nothing else changes.
        internal static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.Select(i => new CodeInstruction(i)).ToList();
            var reads = Enumerable.Range(0, code.Count).Where(i => code[i].opcode == OpCodes.Call && Equals(code[i].operand, supportsAsync)).ToList();
            var requests = Enumerable.Range(0, code.Count).Where(i => code[i].operand is MethodInfo m &&
                m.DeclaringType?.FullName == "UnityEngine.Rendering.AsyncGPUReadback" && m.Name == "Request").ToList();
            if (reads.Count != 1 || requests.Count != 1 || reads[0] > requests[0] || reads[0] + 1 >= code.Count ||
                code[reads[0] + 1].opcode != OpCodes.Stfld || !(code[reads[0] + 1].operand is FieldInfo field) ||
                field.Name != "usesReadback" || field.FieldType != typeof(bool) || field.DeclaringType?.Name != "PendingCapture")
                throw new InvalidOperationException("RequestReadback must read supportsAsyncGPUReadback once into PendingCapture.usesReadback before its one AsyncGPUReadback.Request.");
            // The copied read becomes ldarg.0 (renderTexture) and keeps any labels and exception blocks on it.
            int at = reads[0];
            code[at].opcode = OpCodes.Ldarg_0;
            code[at].operand = null;
            code.Insert(at + 1, new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(LogoReadback), nameof(UsesReadback))));
            return code;
        }

        // Main thread, from the game's logo coroutine. Any failure here keeps the game's own value.
        internal static bool UsesReadback(RenderTexture texture)
        {
            bool device = SystemInfo.supportsAsyncGPUReadback;
            try
            {
                bool active = installed && Enabled && !Faulted && PerformanceMod.Loaded && texture != null;
                if (active && Conflict())
                {
                    Faulted = true;
                    PerformanceMod.Log("Logo readback check disabled: foreign patch detected (owners in the Foreign patch lines above).");
                    return device;
                }
                bool uses = CaptureReadbackPolicy.UsesReadback(device, active, () => SystemInfo.IsFormatSupported(texture.graphicsFormat, FormatUsage.ReadPixels));
                if (uses) readbacks++;
                else if (device)
                {
                    skipped++;
                    if (!skipLogged)
                    {
                        skipLogged = true;
                        PerformanceMod.Log("Logo readback check: this GPU cannot read back " + texture.graphicsFormat +
                            " logo textures, so they go straight to the game's own ReadPixels fallback (logged once per session).");
                    }
                }
                return uses;
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Logo readback check disabled after error; the game's own readback runs: " + e.Message);
                return device;
            }
        }

        private static bool Conflict() => ForeignPatches.Conflict(ForeignPatchCatalog.LogoReadback, "logo readback check", target);

        internal static void SetEnabled(bool value)
        {
            Enabled = value;
            PerformanceMod.Log("Logo readback check requested=" + value + "; installed=" + installed + "; faulted=" + Faulted);
        }

        internal static void Describe(List<string> output)
        {
            output.Add("logo_readback_requested=" + Enabled + "; installed=" + installed + "; faulted=" + Faulted +
                "; async_readbacks=" + readbacks + "; skipped_unreadable=" + skipped);
        }
    }
}
