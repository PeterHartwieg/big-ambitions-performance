using System;
using System.Collections.Generic;

namespace CityPerformance
{
    // Answer of one filter for one item. Unknown means the filter cannot tell (no item, or a name the game does not know),
    // so the caller must see the unfiltered source and the game's own code decides what happens.
    public enum ItemMatch : byte { Drop, Keep, Unknown }

    // Remembers, per source dictionary and filter, the smaller dictionary holding only the items that filter keeps, in the
    // source's own enumeration order. Unity- and Harmony-free so tests can drive it.
    //
    // A filtered dictionary is served only while the source has the version and count it was built from; every add, replace,
    // remove or clear changes one of them. It is never written to after it is handed out: a change builds a new one, so a
    // loop already running over the old one is unaffected.
    //
    // The first request after a change returns the source itself and only the second one builds. A building whose items
    // change between every two requests therefore costs one native scan each time, as without the cache.
    public sealed class ItemIndexCore<TItem> where TItem : class
    {
        private enum SlotState : byte { Unseen, SeenOnce, Built, Native }
        private struct Slot { internal SlotState State; internal Dictionary<string, TItem> Items; }
        private sealed class Entry { internal int Version, Count; internal Slot[] Slots; }

        private sealed class ByReference : IEqualityComparer<Dictionary<string, TItem>>
        {
            public bool Equals(Dictionary<string, TItem> a, Dictionary<string, TItem> b) => ReferenceEquals(a, b);
            public int GetHashCode(Dictionary<string, TItem> d) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(d);
        }

        private readonly Dictionary<Dictionary<string, TItem>, Entry> entries = new Dictionary<Dictionary<string, TItem>, Entry>(new ByReference());
        private readonly Func<Dictionary<string, TItem>, int> version;
        private readonly Func<int, TItem, ItemMatch> match;
        private readonly int filters, minimum;

        public long Hits, Builds, Passes, Unknowns, ItemsSkipped;
        public int Sources => entries.Count;

        public ItemIndexCore(int filters, int minimum, Func<Dictionary<string, TItem>, int> version, Func<int, TItem, ItemMatch> match)
        {
            this.filters = filters; this.minimum = minimum;
            this.version = version ?? throw new ArgumentNullException(nameof(version));
            this.match = match ?? throw new ArgumentNullException(nameof(match));
        }

        public void Clear() => entries.Clear();

        public Dictionary<string, TItem> Get(Dictionary<string, TItem> source, int filter)
        {
            // A scan this short costs about as much as the lookup.
            if (source == null || source.Count < minimum) return source;
            int now = version(source), count = source.Count;
            if (!entries.TryGetValue(source, out var entry))
                entries.Add(source, entry = new Entry { Version = now, Count = count, Slots = new Slot[filters] });
            else if (entry.Version != now || entry.Count != count)
            {
                entry.Version = now; entry.Count = count;
                Array.Clear(entry.Slots, 0, entry.Slots.Length);
            }
            ref var slot = ref entry.Slots[filter];
            switch (slot.State)
            {
                case SlotState.Built:
                    Hits++; ItemsSkipped += count - slot.Items.Count;
                    return slot.Items;
                case SlotState.SeenOnce:
                    var built = Build(source, filter);
                    if (built == null) { slot.State = SlotState.Native; Unknowns++; return source; }
                    slot.Items = built; slot.State = SlotState.Built; Builds++;
                    return built;
                case SlotState.Unseen:
                    slot.State = SlotState.SeenOnce;
                    break;
            }
            Passes++;
            return source;
        }

        private Dictionary<string, TItem> Build(Dictionary<string, TItem> source, int filter)
        {
            var result = new Dictionary<string, TItem>();
            foreach (var pair in source)
            {
                var answer = match(filter, pair.Value);
                if (answer == ItemMatch.Unknown) return null;
                // Insert-only, so this dictionary enumerates in insertion order: the source's order.
                if (answer == ItemMatch.Keep) result.Add(pair.Key, pair.Value);
            }
            return result;
        }
    }
}
