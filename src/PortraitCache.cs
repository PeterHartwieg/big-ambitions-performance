using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Character.Customization;
using HarmonyLib;
using Helpers;
using Player.SaveSystem.CompatibilityFixes.CompatibilityFixesEA08;
using UnityEngine;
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
        private static bool installed;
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
        private static long skippedRenders, freshRenders;

        internal static void Install()
        {
            installed = false;
            Faulted = false;
            try
            {
                if (!PerformanceMod.Verified)
                {
                    PerformanceMod.Log("Not active: portrait cache (unverified build).");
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
                if (Conflict())
                {
                    PerformanceMod.Log("Not active: portrait cache (conflicting patch).");
                    return;
                }
                PerformanceMod.Harmony.Patch(target, prefix: new HarmonyMethod(typeof(PortraitCache), nameof(CreatePrefix)));
                installed = true;
                PerformanceMod.Log("Active: PortraitGenerator cache and texture-leak guard; defaults on.");
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Not active: portrait cache: " + e.Message);
            }
        }

        private static bool Conflict()
        {
            if (target == null) return true;
            var info = Harmony.GetPatchInfo(target);
            return info != null && info.Owners.Any(o => o != PerformanceMod.Id);
        }

        private static bool CreatePrefix(CharacterData data, string savePortraitPath, Image image, Action<Sprite> onPortraitCreated)
        {
            if (!installed || !Enabled || Faulted || !PerformanceMod.Loaded || !CityEntry.Ready || data == null) return true;
            try
            {
                if (Conflict()) { Faulted = true; PerformanceMod.Log("Portrait cache disabled: foreign patch detected."); return true; }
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

                // Cache miss: run leak-free render path once and populate cache.
                freshRenders++;
                RenderAndCache(instance, data, key, savePortraitPath, image, onPortraitCreated);
                return false;
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Portrait cache disabled after error; falling back to vanilla: " + e.Message);
                return true;
            }
        }

        private static void RenderAndCache(PortraitGenerator instance, CharacterData data, string key,
            string savePortraitPath, Image image, Action<Sprite> onPortraitCreated)
        {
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

            var rt = (RenderTexture)fRt.GetValue(instance);
            if (!rt)
            {
                rt = new RenderTexture(width, height, 24);
                fRt.SetValue(instance, rt);
            }
            var shot = (Texture2D)fShot.GetValue(instance);
            if (!shot)
            {
                shot = new Texture2D(width, height, TextureFormat.ARGB32, false);
                fShot.SetValue(instance, shot);
            }

            cam.targetTexture = rt;
            cam.Render();
            cam.targetTexture = null;
            setUp.SetActive(false);

            int gen = cityGeneration;
            long reservedSeq = !string.IsNullOrEmpty(savePortraitPath) ? ReserveWriteSeq(savePortraitPath) : 0;
            AsyncGPUReadback.Request(rt, 0, TextureFormat.ARGB32, request =>
            {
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
                "; cached_entries=" + byteCache.Count + "; skipped_renders=" + skippedRenders + "; fresh_renders=" + freshRenders);
        }
    }
}
