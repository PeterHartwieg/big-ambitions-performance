using System;
using System.Collections.Generic;
using System.Text;

namespace CityPerformance
{
    // Pure, Unity-free portrait caching and key-generation helpers.
    public sealed class PortraitByteCache
    {
        private readonly int capacity;
        private readonly Dictionary<string, LinkedListNode<Entry>> map = new Dictionary<string, LinkedListNode<Entry>>(StringComparer.Ordinal);
        private readonly LinkedList<Entry> order = new LinkedList<Entry>();

        private sealed class Entry
        {
            public string Key;
            public byte[] Bytes;
        }

        public PortraitByteCache(int maxEntries = 16)
        {
            capacity = Math.Max(1, maxEntries);
        }

        public int Count => map.Count;
        public long Hits { get; private set; }
        public long Misses { get; private set; }

        public bool TryGet(string key, out byte[] bytes)
        {
            if (string.IsNullOrEmpty(key) || !map.TryGetValue(key, out var node))
            {
                Misses++;
                bytes = null;
                return false;
            }
            if (node != order.First)
            {
                order.Remove(node);
                order.AddFirst(node);
            }
            Hits++;
            bytes = node.Value.Bytes;
            return true;
        }

        public void Store(string key, byte[] bytes)
        {
            if (string.IsNullOrEmpty(key) || bytes == null || bytes.Length == 0) return;
            if (map.TryGetValue(key, out var existing))
            {
                existing.Value.Bytes = bytes;
                if (existing != order.First)
                {
                    order.Remove(existing);
                    order.AddFirst(existing);
                }
                return;
            }
            var node = new LinkedListNode<Entry>(new Entry { Key = key, Bytes = bytes });
            order.AddFirst(node);
            map[key] = node;
            while (map.Count > capacity)
            {
                var tail = order.Last;
                if (tail == null) break;
                order.RemoveLast();
                map.Remove(tail.Value.Key);
            }
        }

        public void Clear()
        {
            map.Clear();
            order.Clear();
            Hits = 0;
            Misses = 0;
        }

        public static string BuildKey(int gender, int visualAgeYears, int skinR, int skinG, int skinB, int skinA,
            int eyeR, int eyeG, int eyeB, int eyeA, float strength, float fatness,
            IReadOnlyList<string> elementTokens, IReadOnlyList<string> blendshapeTokens)
        {
            var sb = new StringBuilder(256);
            sb.Append(gender).Append('|').Append(visualAgeYears).Append('|')
              .Append(skinR).Append(',').Append(skinG).Append(',').Append(skinB).Append(',').Append(skinA).Append('|')
              .Append(eyeR).Append(',').Append(eyeG).Append(',').Append(eyeB).Append(',').Append(eyeA).Append('|')
              .Append(Math.Round(strength, 3)).Append('|').Append(Math.Round(fatness, 3));
            if (elementTokens != null)
            {
                sb.Append("|E:");
                for (int i = 0; i < elementTokens.Count; i++)
                {
                    if (i > 0) sb.Append(';');
                    sb.Append(elementTokens[i]);
                }
            }
            if (blendshapeTokens != null)
            {
                sb.Append("|B:");
                for (int i = 0; i < blendshapeTokens.Count; i++)
                {
                    if (i > 0) sb.Append(';');
                    sb.Append(blendshapeTokens[i]);
                }
            }
            return sb.ToString();
        }
    }

    // Whether a capture asks AsyncGPUReadback for its texture. The game asks whenever the device supports async readback;
    // with the check active, a texture format the device cannot read back (FormatUsage.ReadPixels, the same test Unity
    // applies before failing the request) goes to the game's own ReadPixels fallback instead. formatReadable is only
    // evaluated when it can change the answer.
    public static class CaptureReadbackPolicy
    {
        public static bool UsesReadback(bool deviceSupportsAsync, bool checkActive, Func<bool> formatReadable)
        {
            if (!deviceSupportsAsync) return false;
            if (!checkActive || formatReadable == null) return true;
            return formatReadable();
        }
    }
}
