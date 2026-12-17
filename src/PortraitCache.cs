using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Character.Customization;
using System.Reflection.Emit;
using HarmonyLib;
using Helpers;
using Player.SaveSystem.CompatibilityFixes.CompatibilityFixesEA08;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace CityPerformance
{
    // Caches player character portrait JPEG bytes by appearance/visual-age fingerprint,
    // writes cached portraits asynchronously on save, skips unchanged HUD midnight redraws,
    // and avoids the vanilla Texture2D/_cachedScreenShot leaks.
    internal static class PortraitCache
    {
        internal static volatile bool Enabled = true, Faulted;
        private static bool installed, unsupportedLogged;
        private static CaptureShape shape;
        private static MethodInfo target;
        private static FieldInfo fInstance, fAppearanceSetter, fCamera, fSetUp, fBgRenderer, fDefaultBg, fWidth, fHeight, fRect, fRt, fShot;
        private static readonly PortraitByteCache byteCache = new PortraitByteCache(16);
        private static readonly Dictionary<int, (string Key, int SpriteId)> appliedImageKeys = new Dictionary<int, (string, int)>();
        private static readonly HashSet<int> ownedTextureIds = new HashSet<int>();
        private static readonly HashSet<int> ownedSpriteIds = new HashSet<int>();
        private static readonly Dictionary<string, long> latestWriteSeq = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private static readonly object writeLock = new object();
        private static int cityGeneration;
        private static long nextWriteSeq;
        private static int inFlightWrites;
        private static long skippedRenders, freshRenders, readbacks, readbackFailures;
        private static bool readbackFailureLogged;

        internal static void Install()
        {
            installed = false;
            Faulted = false;
            try
            {
                if (!PerformanceMod.Verified)
                {
                    PerformanceMod.Log("Not active: portrait cache (game version gate off).");
                    return;
                }
                var pg = typeof(PortraitGenerator);
                target = AccessTools.DeclaredMethod(pg, "Create", new[] { typeof(CharacterData), typeof(string), typeof(Image), typeof(Action<Sprite>) });
                fInstance = AccessTools.Field(pg, "_instance");
                fAppearanceSetter = AccessTools.Field(pg, "portraitAppearanceSetter");
                fCamera = AccessTools.Field(pg, "portraitCamera");
                fSetUp = AccessTools.Field(pg, "setUp");
                fBgRenderer = AccessTools.Field(pg, "backgroundRenderer");
                fDefaultBg = AccessTools.Field(pg, "defaultBackgroundTexture");
                fWidth = AccessTools.Field(pg, "widthPixels");
                fHeight = AccessTools.Field(pg, "heightPixels");
                fRect = AccessTools.Field(pg, "_cachedRect");
                fRt = AccessTools.Field(pg, "_cachedRenderTexture");
                fShot = AccessTools.Field(pg, "_cachedScreenShot");
                if (target == null || new[] { fInstance, fAppearanceSetter, fCamera, fSetUp, fBgRenderer, fDefaultBg, fWidth, fHeight, fRect, fRt, fShot }.Any(f => f == null))
                {
                    PerformanceMod.Log("Not active: portrait cache (PortraitGenerator layout changed).");
                    return;
                }
                // Mirror the running platform's own capture path (Windows and Mac differ in formats and device checks).
                var capture = AccessTools.DeclaredMethod(pg, "CaptureScreenRenderAsync", new[] { typeof(Action<Texture2D>) });
                var readback = AccessTools.Field(pg, "ReadbackFormat");
                var depth = AccessTools.Field(pg, "DepthBufferBits");
                if (capture == null || readback == null || !readback.IsLiteral || depth == null || !depth.IsLiteral)
                {
                    PerformanceMod.Log("Not active: portrait cache (PortraitGenerator capture layout changed; the game's own portrait path runs).");
                    return;
                }
                shape = CaptureShape.Read(DetailedTrace.Instructions(capture).ToList(),
                    Convert.ToInt32(readback.GetRawConstantValue()), Convert.ToInt32(depth.GetRawConstantValue()), out string reason);
                if (shape == null)
                {
                    PerformanceMod.Log("Not active: portrait cache (PortraitGenerator capture path not recognised: " + reason + "; the game's own portrait path runs).");
                    return;
                }
                if (Conflict())
                {
                    PerformanceMod.Log("Not active: portrait cache (conflicting patch).");
                    return;
                }
                PerformanceMod.Harmony.Patch(target, prefix: new HarmonyMethod(typeof(PortraitCache), nameof(CreatePrefix)));
                installed = true;
                PerformanceMod.Log("Active: PortraitGenerator cache and texture-leak guard; defaults on; capture path " + shape + ".");
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Not active: portrait cache: " + e.Message);
            }
        }

        private static bool Conflict() => ForeignPatches.Conflict(ForeignPatchCatalog.Portrait, "portrait cache", target);

        private static bool CreatePrefix(CharacterData data, string savePortraitPath, Image image, Action<Sprite> onPortraitCreated)
        {
            if (!installed || !Enabled || Faulted || !PerformanceMod.Loaded || !CityEntry.Ready || data == null) return true;
            try
            {
                if (Conflict()) { Faulted = true; PerformanceMod.Log("Portrait cache disabled: foreign patch detected (owners in the Foreign patch lines above)."); return true; }
                var instance = (PortraitGenerator)fInstance.GetValue(null);
                if (instance == null) return false;
                if (data.color.r + data.color.g + data.color.b + data.color.a == 0)
                {
#pragma warning disable 0618
                    data.color = UpdateCharactersSkinColors.GetColorFromOldSkinColor(data.skinColor);
#pragma warning restore 0618
                }

                string key = ComputeKey(data);

                // Fast path 1: save-only portrait (no HUD image/callback) and we have cached JPG bytes.
                if (image == null && onPortraitCreated == null && !string.IsNullOrEmpty(savePortraitPath))
                {
                    if (byteCache.TryGet(key, out var cachedJpg))
                    {
                        skippedRenders++;
                        long seq = ReserveWriteSeq(savePortraitPath);
                        WritePortraitAsync(savePortraitPath, cachedJpg, seq);
                        return false;
                    }
                }

                // Fast path 2: midnight HUD avatar refresh when appearance/age has not changed and sprite is still ours.
                if (image != null && onPortraitCreated == null && string.IsNullOrEmpty(savePortraitPath))
                {
                    int imageId = image.GetInstanceID();
                    if (image.sprite != null && appliedImageKeys.TryGetValue(imageId, out var applied) &&
                        applied.Key == key && applied.SpriteId == image.sprite.GetInstanceID())
                    {
                        skippedRenders++;
                        return false;
                    }
                    if (byteCache.TryGet(key, out var cachedJpg))
                    {
                        skippedRenders++;
                        ApplyJpgToImage(image, cachedJpg, key, instance);
                        return false;
                    }
                }

                // Cache miss: run leak-free render path once and populate cache. A device that cannot read back
                // the game's format gets the game's own Create, which handles that case itself.
                if (!RenderAndCache(instance, data, key, savePortraitPath, image, onPortraitCreated)) return true;
                freshRenders++;
                return false;
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Portrait cache disabled after error; falling back to vanilla: " + e.Message);
                return true;
            }
        }

        private static bool RenderAndCache(PortraitGenerator instance, CharacterData data, string key,
            string savePortraitPath, Image image, Action<Sprite> onPortraitCreated)
        {
            // The Mac body checks readback support before AsyncGPUReadback; Windows has no check, so nothing runs here.
            if (shape.ChecksSupport)
            {
                var probe = EnsureRenderTexture(instance, (int)fWidth.GetValue(instance), (int)fHeight.GetValue(instance));
                if (!SystemInfo.supportsAsyncGPUReadback || !SystemInfo.IsFormatSupported(probe.graphicsFormat, (FormatUsage)shape.Usage))
                {
                    if (!unsupportedLogged) PerformanceMod.Log("Portrait cache: this device cannot read back portraits in the game's format; the game's own portrait path runs.");
                    unsupportedLogged = true;
                    return false;
                }
            }
            var setter = (AppearanceSetter)fAppearanceSetter.GetValue(instance);
            var animator = setter.GetComponentInChildren<Animator>();
            if (animator != null) animator.enabled = false;
            setter.SetAppearance(data.Copy());

            var setUp = (GameObject)fSetUp.GetValue(instance);
            var cam = (Camera)fCamera.GetValue(instance);
            var bg = (MeshRenderer)fBgRenderer.GetValue(instance);
            var defaultBg = (Texture2D)fDefaultBg.GetValue(instance);
            int width = (int)fWidth.GetValue(instance);
            int height = (int)fHeight.GetValue(instance);

            setUp.SetActive(true);
            InstanceBehavior<GameManager>.Instance?.timeOfDayController?.SetShadowTint(Color.black);
            bg.material.mainTexture = defaultBg;

            var rect = (Rect)fRect.GetValue(instance);
            if (rect == default(Rect))
            {
                rect = new Rect(0f, 0f, width, height);
                fRect.SetValue(instance, rect);
            }

            var rt = EnsureRenderTexture(instance, width, height);
            var shot = (Texture2D)fShot.GetValue(instance);
            if (!shot)
            {
                shot = new Texture2D(width, height, (TextureFormat)shape.TextureFormat, false);
                fShot.SetValue(instance, shot);
            }

            cam.targetTexture = rt;
            cam.Render();
            cam.targetTexture = null;
            setUp.SetActive(false);

            int gen = cityGeneration;
            long reservedSeq = !string.IsNullOrEmpty(savePortraitPath) ? ReserveWriteSeq(savePortraitPath) : 0;
            readbacks++;
            AsyncGPUReadback.Request(rt, 0, (TextureFormat)shape.TextureFormat, request =>
            {
                // Counted for the trace even when the city has changed: Unity's own readback message names no owner.
                if (request.hasError) NoteReadbackFailure(rt);
                if (gen != cityGeneration || !Enabled || Faulted || !PerformanceMod.Loaded || !CityEntry.Ready)
                    return;
                if (request.hasError)
                {
                    Debug.LogError("AsyncGPUReadback encountered an error while reading the texture.");
                    return;
                }
                var currentShot = (Texture2D)fShot.GetValue(instance);
                if (currentShot == null) return;
                currentShot.LoadRawTextureData(request.GetData<byte>());
                currentShot.Apply();
                byte[] jpg = currentShot.EncodeToJPG();
                // Keep _cachedScreenShot alive for reuse instead of destroying it every call.
                byteCache.Store(key, jpg);

                if (!string.IsNullOrEmpty(savePortraitPath))
                    WritePortraitAsync(savePortraitPath, jpg, reservedSeq);

                // Only allocate a Texture2D + Sprite when a caller actually needs one (fixes save leak).
                if (image != null)
                {
                    var sprite = ApplyJpgToImage(image, jpg, key, instance);
                    onPortraitCreated?.Invoke(sprite);
                }
                else if (onPortraitCreated != null)
                {
                    var tex = new Texture2D(2, 2);
                    tex.LoadImage(jpg);
                    var r = (Rect)fRect.GetValue(instance);
                    if (r == default(Rect)) r = new Rect(0f, 0f, tex.width, tex.height);
                    onPortraitCreated.Invoke(Sprite.Create(tex, r, new Vector2(0.5f, 0.5f)));
                }
            });
            return true;
        }

        private static void NoteReadbackFailure(RenderTexture rt)
        {
            readbackFailures++;
            if (readbackFailureLogged) return;
            readbackFailureLogged = true;
            string format;
            try { format = rt ? rt.graphicsFormat.ToString() : "released texture"; } catch (Exception e) { format = "unreadable (" + e.GetType().Name + ")"; }
            PerformanceMod.Log("Portrait cache: a portrait readback failed (render texture " + format + ", capture path " + shape + "); logged once per session, count in the trace.");
        }

        // Same construction as the game's capture: (w, h, depth) on Windows, (w, h, depth, GraphicsFormat) on the Mac.
        private static RenderTexture EnsureRenderTexture(PortraitGenerator instance, int width, int height)
        {
            var rt = (RenderTexture)fRt.GetValue(instance);
            if (!rt)
            {
                rt = shape.GraphicsFormat < 0 ? new RenderTexture(width, height, shape.Depth)
                    : new RenderTexture(width, height, shape.Depth, (GraphicsFormat)shape.GraphicsFormat);
                fRt.SetValue(instance, rt);
            }
            return rt;
        }

        private static Sprite ApplyJpgToImage(Image image, byte[] jpg, string key, PortraitGenerator instance)
        {
            var tex = new Texture2D(2, 2);
            tex.LoadImage(jpg);
            int newTexId = tex.GetInstanceID();
            ownedTextureIds.Add(newTexId);

            if (image.sprite != null)
            {
                int oldSpriteId = image.sprite.GetInstanceID();
                var oldTex = image.sprite.texture;
                if (ownedSpriteIds.Remove(oldSpriteId))
                    UnityEngine.Object.Destroy(image.sprite);
                if (oldTex != null && ownedTextureIds.Remove(oldTex.GetInstanceID()))
                    UnityEngine.Object.Destroy(oldTex);
            }
            var rect = (Rect)fRect.GetValue(instance);
            if (rect == default(Rect)) rect = new Rect(0f, 0f, tex.width, tex.height);
            var sprite = Sprite.Create(tex, rect, new Vector2(0.5f, 0.5f));
            int newSpriteId = sprite.GetInstanceID();
            ownedSpriteIds.Add(newSpriteId);
            image.sprite = sprite;
            appliedImageKeys[image.GetInstanceID()] = (key, newSpriteId);
            return sprite;
        }

        private static long ReserveWriteSeq(string path)
        {
            long seq = Interlocked.Increment(ref nextWriteSeq);
            lock (writeLock) latestWriteSeq[path] = seq;
            return seq;
        }

        private static void WritePortraitAsync(string path, byte[] jpg, long seq)
        {
            Interlocked.Increment(ref inFlightWrites);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    lock (writeLock)
                    {
                        if (latestWriteSeq.TryGetValue(path, out long latest) && seq < latest) return;
                        string dir = Path.GetDirectoryName(path);
                        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                        File.WriteAllBytes(path, jpg);
                    }
                }
                catch (Exception e)
                {
                    PerformanceMod.Log("Portrait async write failed: " + e.Message);
                }
                finally
                {
                    Interlocked.Decrement(ref inFlightWrites);
                }
            });
        }

        internal static void FlushWrites(int timeoutMs = 2000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (Volatile.Read(ref inFlightWrites) > 0 && sw.ElapsedMilliseconds < timeoutMs)
                Thread.Sleep(5);
        }

        private static string ComputeKey(CharacterData data)
        {
            int years = TimeHelper.GetYearsByDays(data.ageInDays);
            List<string> elemTokens = null;
            if (data.elements != null && data.elements.Count > 0)
            {
                elemTokens = new List<string>(data.elements.Count);
                for (int i = 0; i < data.elements.Count; i++)
                {
                    var e = data.elements[i];
                    if (e == null) continue;
                    elemTokens.Add(((int)e.type) + ":" + (e.variantId ?? "") + ":" + (e.colorId ?? ""));
                }
                elemTokens.Sort(StringComparer.Ordinal);
            }
            List<string> blendTokens = null;
            if (data.blendshapes != null && data.blendshapes.Count > 0)
            {
                blendTokens = new List<string>(data.blendshapes.Count);
                for (int i = 0; i < data.blendshapes.Count; i++)
                {
                    var b = data.blendshapes[i];
                    if (b == null) continue;
                    blendTokens.Add((b.name ?? "") + ":" + Math.Round(b.value, 2));
                }
                blendTokens.Sort(StringComparer.Ordinal);
            }
            return PortraitByteCache.BuildKey((int)data.gender, years,
                data.color.r, data.color.g, data.color.b, data.color.a,
                data.eyesColor.r, data.eyesColor.g, data.eyesColor.b, data.eyesColor.a,
                data.strength, data.fatness, elemTokens, blendTokens);
        }

        internal static void OnApplicationQuit()
        {
            cityGeneration++;
            FlushWrites();
        }

        internal static void StartCity()
        {
            cityGeneration++;
            byteCache.Clear();
            appliedImageKeys.Clear();
            lock (writeLock) latestWriteSeq.Clear();
            skippedRenders = 0;
            freshRenders = 0;
            readbacks = 0;
            readbackFailures = 0;
        }

        internal static void EndCity()
        {
            cityGeneration++;
            FlushWrites();
            byteCache.Clear();
            appliedImageKeys.Clear();
            ownedTextureIds.Clear();
            ownedSpriteIds.Clear();
            lock (writeLock) latestWriteSeq.Clear();
        }

        internal static void SetEnabled(bool value)
        {
            Enabled = value;
            PerformanceMod.Log("Portrait cache requested=" + value + "; installed=" + installed + "; faulted=" + Faulted);
        }

        internal static void Describe(List<string> output)
        {
            output.Add("portrait_cache_requested=" + Enabled + "; installed=" + installed + "; faulted=" + Faulted +
                "; cached_entries=" + byteCache.Count + "; skipped_renders=" + skippedRenders + "; fresh_renders=" + freshRenders +
                "; readbacks=" + readbacks + "; readback_failures=" + readbackFailures);
        }
    }
    // The formats and device checks of the game's own PortraitGenerator.CaptureScreenRenderAsync, read from its IL.
    // Windows 3682: RenderTexture(w,h,24), Texture2D ARGB32, readback ARGB32, no device check. The Mac build:
    // RenderTexture(w,h,24,R8G8B8A8_SRGB), RGBA32, and SupportsAsyncGPUReadback + IsFormatSupported(ReadPixels) first.
    // Any other body is not mirrored: the portrait cache stays off and the game's own path runs.
    internal sealed class CaptureShape
    {
        internal int Depth, TextureFormat, GraphicsFormat = -1, Usage = -1;
        internal bool ChecksSupport => Usage >= 0;
        public override string ToString() =>
            "RenderTexture(depth " + Depth + (GraphicsFormat < 0 ? "" : ", GraphicsFormat " + GraphicsFormat) + "), TextureFormat " + TextureFormat +
            (ChecksSupport ? ", device check FormatUsage " + Usage : ", no device check");

        internal static CaptureShape Read(IList<CodeInstruction> code, int readbackFormat, int depthBits, out string reason)
        {
            reason = null;
            var result = new CaptureShape { Depth = depthBits, TextureFormat = readbackFormat };
            int[] Find(Func<CodeInstruction, bool> match) => Enumerable.Range(0, code.Count).Where(i => match(code[i])).ToArray();
            bool Const(int index, out int value)
            {
                value = 0;
                if (index < 0 || index >= code.Count) return false;
                var op = code[index].opcode;
                if (op == OpCodes.Ldc_I4 || op == OpCodes.Ldc_I4_S) { value = Convert.ToInt32(code[index].operand); return true; }
                var shortForms = new[] { OpCodes.Ldc_I4_0, OpCodes.Ldc_I4_1, OpCodes.Ldc_I4_2, OpCodes.Ldc_I4_3, OpCodes.Ldc_I4_4, OpCodes.Ldc_I4_5, OpCodes.Ldc_I4_6, OpCodes.Ldc_I4_7, OpCodes.Ldc_I4_8 };
                int at = Array.IndexOf(shortForms, op);
                if (at >= 0) { value = at; return true; }
                return false;
            }
            bool Is(int index, int expected) => Const(index, out int value) && value == expected;
            Type[] Params(CodeInstruction i) => (i.operand as MethodBase)?.GetParameters().Select(p => p.ParameterType).ToArray() ?? Type.EmptyTypes;

            var targets = Find(i => i.opcode == OpCodes.Newobj && (i.operand as ConstructorInfo)?.DeclaringType == typeof(RenderTexture));
            if (targets.Length != 1) { reason = targets.Length + " RenderTexture constructions"; return null; }
            int t = targets[0]; var tp = Params(code[t]);
            if (tp.SequenceEqual(new[] { typeof(int), typeof(int), typeof(int) }))
            { if (!Is(t - 1, depthBits)) { reason = "RenderTexture depth"; return null; } }
            else if (tp.SequenceEqual(new[] { typeof(int), typeof(int), typeof(int), typeof(GraphicsFormat) }))
            {
                if (!Is(t - 2, depthBits) || !Const(t - 1, out result.GraphicsFormat) || result.GraphicsFormat < 0) { reason = "RenderTexture depth or GraphicsFormat"; return null; }
            }
            else { reason = "RenderTexture constructor overload"; return null; }

            var shots = Find(i => i.opcode == OpCodes.Newobj && (i.operand as ConstructorInfo)?.DeclaringType == typeof(Texture2D));
            if (shots.Length != 1 || !Params(code[shots[0]]).SequenceEqual(new[] { typeof(int), typeof(int), typeof(TextureFormat), typeof(bool) }) ||
                !Is(shots[0] - 2, readbackFormat) || !Is(shots[0] - 1, 0))
            { reason = "screenshot Texture2D construction"; return null; }

            var readbacks = Find(i => (i.operand as MethodInfo)?.DeclaringType == typeof(AsyncGPUReadback));
            if (readbacks.Length != 1 || code[readbacks[0]].opcode != OpCodes.Call || ((MethodInfo)code[readbacks[0]].operand).Name != "Request" ||
                !Params(code[readbacks[0]]).SequenceEqual(new[] { typeof(Texture), typeof(int), typeof(TextureFormat), typeof(Action<AsyncGPUReadbackRequest>) }) ||
                !Is(readbacks[0] - 4, readbackFormat) || !Is(readbacks[0] - 5, 0))
            { reason = "AsyncGPUReadback.Request call"; return null; }

            var system = Find(i => (i.operand as MethodInfo)?.DeclaringType == typeof(SystemInfo));
            var supports = system.Where(i => ((MethodInfo)code[i].operand).Name == "get_supportsAsyncGPUReadback").ToArray();
            var formats = system.Where(i => ((MethodInfo)code[i].operand).Name == "IsFormatSupported").ToArray();
            if (system.Length == 0) return result;
            if (system.Length != 2 || supports.Length != 1 || formats.Length != 1 ||
                !Params(code[formats[0]]).SequenceEqual(new[] { typeof(GraphicsFormat), typeof(FormatUsage) }) ||
                !Const(formats[0] - 1, out result.Usage) || result.Usage < 0 ||
                !((code[formats[0] - 2].operand as MethodInfo)?.DeclaringType == typeof(RenderTexture) && ((MethodInfo)code[formats[0] - 2].operand).Name == "get_graphicsFormat") ||
                supports[0] > formats[0] || formats[0] > readbacks[0])
            { reason = "device readback check"; result.Usage = -1; return null; }
            return result;
        }
    }
}
