using System;
using System.Collections.Generic;
using System.Linq;
using CityPerformance;

// ItemIndexCore without the game: when it answers from the source, when it builds, and that a stale list never escapes.
static class ItemIndexChecks
{
    private sealed class Thing { public string Name; public int Kind; }
    private const int Even = 0, Third = 1;

    // Stands in for the game Mono dictionary's own change counter (.NET's is not bumped by Remove or Clear).
    private sealed class Store
    {
        internal readonly Dictionary<string, Thing> Items = new Dictionary<string, Thing>();
        internal int Version;
        internal void Put(string key, int kind) { Items[key] = new Thing { Name = key, Kind = kind }; Version++; }
        internal void Remove(string key) { if (Items.Remove(key)) Version++; }
        internal void Clear() { Items.Clear(); Version++; }
    }

    internal static void Run(Action<bool, string> check)
    {
        var stores = new List<Store>();
        int matched = 0;
        ItemMatch Match(int filter, Thing t)
        {
            matched++;
            if (t == null || t.Kind < 0) return ItemMatch.Unknown;
            return (filter == Even ? t.Kind % 2 == 0 : t.Kind % 3 == 0) ? ItemMatch.Keep : ItemMatch.Drop;
        }
        Store New(int count) { var s = new Store(); for (int i = 0; i < count; i++) s.Put("k" + i, i); stores.Add(s); return s; }
        ItemIndexCore<Thing> Core(int minimum = 4) => new ItemIndexCore<Thing>(2, minimum, d => stores.Single(s => ReferenceEquals(s.Items, d)).Version, Match);

        var core = Core();
        check(core.Get(null, Even) == null, "item index: a null source stays null");
        var small = New(3);
        for (int i = 0; i < 3; i++) check(ReferenceEquals(core.Get(small.Items, Even), small.Items), "item index: a short list is served as it is");
        check(core.Sources == 0, "item index: a short list is not remembered");

        var store = New(20);
        check(ReferenceEquals(core.Get(store.Items, Even), store.Items) && matched == 0, "item index: the first request walks the source and builds nothing");
        var built = core.Get(store.Items, Even);
        check(!ReferenceEquals(built, store.Items) && built.Keys.SequenceEqual(store.Items.Where(p => p.Value.Kind % 2 == 0).Select(p => p.Key)), "item index: the second request returns the kept items in source order");
        int after = matched;
        check(ReferenceEquals(core.Get(store.Items, Even), built) && matched == after && core.Hits == 1 && core.ItemsSkipped == 10, "item index: later requests reuse the list without testing an item");
        check(ReferenceEquals(core.Get(store.Items, Third), store.Items) && core.Get(store.Items, Third).Count == 7, "item index: each filter warms up and builds on its own");

        store.Put("new", 100);
        check(ReferenceEquals(core.Get(store.Items, Even), store.Items), "item index: an added item drops the list at once");
        check(core.Get(store.Items, Even).ContainsKey("new") && !built.ContainsKey("new"), "item index: the rebuilt list has the new item and the old list is never written to");
        store.Remove("k2"); core.Get(store.Items, Even);
        check(!core.Get(store.Items, Even).ContainsKey("k2"), "item index: a removed item is gone");
        // Same count as before: only the version tells.
        store.Remove("k4"); store.Put("k5b", 44); core.Get(store.Items, Even);
        var swapped = core.Get(store.Items, Even);
        check(!swapped.ContainsKey("k4") && swapped.ContainsKey("k5b"), "item index: a swap that keeps the count is noticed");
        store.Put("k6", 7); core.Get(store.Items, Even);
        check(!core.Get(store.Items, Even).ContainsKey("k6"), "item index: a replaced value is noticed");

        // Freed slots are reused, so a dictionary's order is not insertion order; the list follows the source's order.
        var holes = New(12); holes.Remove("k2"); holes.Remove("k8"); holes.Put("late", 50); holes.Put("later", 52);
        core.Get(holes.Items, Even);
        check(core.Get(holes.Items, Even).Keys.SequenceEqual(holes.Items.Where(p => p.Value.Kind % 2 == 0).Select(p => p.Key)) &&
            holes.Items.Keys.Last() != "later", "item index: order follows the source after freed slots are reused");

        // Unknown items: the game's own walk decides, and the filter is not retried until the list changes.
        store.Put("odd", -1); core.Get(store.Items, Even);
        check(ReferenceEquals(core.Get(store.Items, Even), store.Items) && core.Unknowns == 1, "item index: an unknown item hands back the source");
        after = matched;
        check(ReferenceEquals(core.Get(store.Items, Even), store.Items) && matched == after, "item index: a list with an unknown item is not tested again while unchanged");
        store.Remove("odd"); core.Get(store.Items, Even);
        check(!ReferenceEquals(core.Get(store.Items, Even), store.Items), "item index: filtering resumes once the unknown item is gone");

        // Changes between every two requests: always the source, never a build.
        var churn = New(10); long builds = core.Builds;
        for (int i = 0; i < 20; i++) { churn.Put("c" + i, i); check(ReferenceEquals(core.Get(churn.Items, Even), churn.Items), "item index: a list that keeps changing costs no build"); }
        check(core.Builds == builds, "item index: no list was built for the changing source");

        // Two buildings with equal contents are still two sources.
        var twinA = New(8); var twinB = New(8); core.Get(twinA.Items, Even); core.Get(twinA.Items, Even);
        check(ReferenceEquals(core.Get(twinB.Items, Even), twinB.Items), "item index: sources are told apart by reference");
        core.Clear();
        check(core.Sources == 0 && ReferenceEquals(core.Get(twinA.Items, Even), twinA.Items), "item index: clearing starts over");

        bool threw = false;
        var broken = new ItemIndexCore<Thing>(1, 1, d => 0, (f, t) => throw new InvalidOperationException());
        broken.Get(twinA.Items, 0);
        try { broken.Get(twinA.Items, 0); } catch (InvalidOperationException) { threw = true; }
        check(threw, "item index: a filter error reaches the caller, which turns the feature off");

        // Random changes and requests against a fresh filter of the source each time.
        var random = new Random(42); var fuzz = Core(); var all = Enumerable.Range(0, 4).Select(n => New(n * 10)).ToArray(); int serial = 0; bool same = true;
        for (int step = 0; step < 20000; step++)
        {
            var s = all[random.Next(all.Length)]; int what = random.Next(100);
            if (what < 8) s.Put("f" + serial++, random.Next(100));
            else if (what < 15 && s.Items.Count > 0) s.Remove(s.Items.Keys.ElementAt(random.Next(s.Items.Count)));
            else if (what == 15 && random.Next(20) == 0) s.Clear();
            else
            {
                int filter = random.Next(2);
                bool Keeps(Thing t) => filter == Even ? t.Kind % 2 == 0 : t.Kind % 3 == 0;
                same &= fuzz.Get(s.Items, filter).Where(p => Keeps(p.Value)).SequenceEqual(s.Items.Where(p => Keeps(p.Value)));
            }
        }
        check(same && fuzz.Hits > 1000 && fuzz.Builds > 100, "item index: 20,000 random changes and requests always match a fresh walk");

        // Persistent City's food-contract postfix on the shelf refill is the one audited foreign hook on these scans.
        ForeignHook Pc(string patch, string kind = "postfix") => new ForeignHook("ItemHelper", "FillUpShowcaseShelfOrPointOfSale", "persistentcity.food-contract", "PersistentCity", "1.0.0.0",
            "PersistentCity.Runtime.LoadedCatalogueLifecycleMembers+Postfixes", patch, kind);
        bool Refused(string scan, ForeignHook hook) => ForeignPatchPolicy.Evaluate(ForeignPatchCatalog.ItemIndex + scan, new[] { hook }, false, ForeignPatchCatalog.All).Refused;
        check(!Refused("fill", Pc("Hook9")), "item index: Persistent City's refill postfix composes");
        check(Refused("fill", Pc("Hook10")) && Refused("fill", Pc("Hook9", "prefix")) && Refused("restock-count", Pc("Hook9")), "item index: another hook, kind or scan refuses");
    }
}
