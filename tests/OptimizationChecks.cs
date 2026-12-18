using System;
using System.Collections.Generic;
using System.Linq;
using CityPerformance;

static class OptimizationChecks
{
    private sealed class SubtreeNode
    {
        public string Name;
        public List<int> Values;
        public object Shared;
    }

    private sealed class RootGraph
    {
        public List<SubtreeNode> Subtrees;
        public object ExternalRef;
    }

    internal static void Run(Action<bool, string> check)
    {
        CheckPortraitCache(check);
        CheckCaptureReadbackPolicy(check);
        CheckAlertCore(check);
        CheckMidnightCore(check);
        CheckStaffingCore(check);
        CheckSleepCore(check);
        CheckSaveSnapshotCache(check);
        CheckSaveHookCompat(check);
    }

    private static void CheckPortraitCache(Action<bool, string> check)
    {
        var cache = new PortraitByteCache(2);
        check(!cache.TryGet("a", out _) && cache.Misses == 1 && cache.Hits == 0, "portrait cache miss increments misses");
        byte[] imgA = { 1, 2, 3 };
        byte[] imgB = { 4, 5, 6 };
        byte[] imgC = { 7, 8, 9 };
        cache.Store("a", imgA);
        cache.Store("b", imgB);
        check(cache.Count == 2 && cache.TryGet("a", out var gotA) && ReferenceEquals(gotA, imgA) && cache.Hits == 1, "portrait cache hit refreshes LRU order");
        cache.Store("c", imgC);
        check(cache.Count == 2 && !cache.TryGet("b", out _) && cache.TryGet("a", out _) && cache.TryGet("c", out _), "portrait cache evicts least recently used");
        string k1 = PortraitByteCache.BuildKey(1, 32, 200, 150, 120, 255, 10, 20, 30, 255, 0.5f, 0.25f, new[] { "hair:1", "shirt:2" }, new[] { "0:0.1" });
        string k2 = PortraitByteCache.BuildKey(1, 32, 200, 150, 120, 255, 10, 20, 30, 255, 0.5f, 0.25f, new[] { "hair:1", "shirt:2" }, new[] { "0:0.1" });
        string k3 = PortraitByteCache.BuildKey(1, 33, 200, 150, 120, 255, 10, 20, 30, 255, 0.5f, 0.25f, new[] { "hair:1", "shirt:2" }, new[] { "0:0.1" });
        check(k1 == k2 && k1 != k3, "portrait key deterministic and sensitive to visual age");
        cache.Clear();
        check(cache.Count == 0 && cache.Hits == 0 && cache.Misses == 0, "portrait cache clear resets state");
    }

    private static void CheckCaptureReadbackPolicy(Action<bool, string> check)
    {
        int asked = 0;
        Func<bool> readable = () => { asked++; return true; }, unreadable = () => { asked++; return false; };
        check(!CaptureReadbackPolicy.UsesReadback(false, true, readable) && asked == 0,
            "logo readback: no async support means the game's ReadPixels path, format not queried");
        check(CaptureReadbackPolicy.UsesReadback(true, false, unreadable) && asked == 0,
            "logo readback: check off keeps the game's request even for an unreadable format, format not queried");
        check(CaptureReadbackPolicy.UsesReadback(true, true, readable) && asked == 1,
            "logo readback: a readable format (Windows logos) keeps the async request");
        check(!CaptureReadbackPolicy.UsesReadback(true, true, unreadable) && asked == 2,
            "logo readback: an unreadable format (B8G8R8A8_SRGB on Metal) skips the request that Unity would fail");
        check(CaptureReadbackPolicy.UsesReadback(true, true, null), "logo readback: no format probe keeps the game's request");
        bool threw = false;
        try { CaptureReadbackPolicy.UsesReadback(true, true, () => throw new InvalidOperationException("probe")); }
        catch (InvalidOperationException) { threw = true; }
        check(threw, "logo readback: a failing format probe reaches the caller, which keeps the game's value and turns the check off");
    }

    private static void CheckAlertCore(Action<bool, string> check)
    {
        check(AlertCore.CategoriesForEvent("ba:gameevent_moneychange") == AlertCategoryMask.Money, "money event maps to Money");
        check(AlertCore.CategoriesForEvent("ba:gameevent_cleanedfloor") == AlertCategoryMask.Cleanliness, "cleanedfloor maps to Cleanliness");
        check(AlertCore.CategoriesForEvent("ba:gameevent_employeeassigned") == AlertCategoryMask.Employee, "employeeassigned maps to Employee");
        check(AlertCore.CategoriesForEvent("ba:gameevent_interiorelementschanged") == (AlertCategoryMask.Building | AlertCategoryMask.Stock | AlertCategoryMask.Employee), "interiorelementschanged includes Employee");
        check(AlertCore.CategoriesForEvent("ba:gameevent_unknown_custom") == AlertCategoryMask.All, "unknown event falls back to All");
        check(AlertCore.CategoriesForEvent("") == AlertCategoryMask.All, "empty event falls back to All");
        check(AlertCore.CategoriesForEvents(new[] { "ba:gameevent_moneychange", "ba:gameevent_cleanedfloor" }, false) == (AlertCategoryMask.Money | AlertCategoryMask.Cleanliness), "event list combines masks");
        check(AlertCore.CategoriesForEvents(new[] { "ba:gameevent_moneychange" }, true) == AlertCategoryMask.All, "forceAll overrides mask");
        check(AlertCore.CategoriesForEvents(Array.Empty<string>(), false) == AlertCategoryMask.None, "empty event set produces None");
        check(AlertCore.CategoryForTaskTypeName("DirtyFloors") == AlertCategoryMask.Cleanliness, "DirtyFloors task maps to Cleanliness");
        check(AlertCore.CategoryForTaskTypeName("PayTaxes") == AlertCategoryMask.Money, "PayTaxes task maps to Money");
        check(AlertCore.CategoryForTaskTypeName("SomethingNew") == AlertCategoryMask.All, "unknown task maps to All");
        check(AlertCore.IsAlreadySorted(new[] { 1, 2, 2, 5 }, (a, b) => a.CompareTo(b)), "sorted list detected");
        check(!AlertCore.IsAlreadySorted(new[] { 1, 3, 2, 5 }, (a, b) => a.CompareTo(b)), "unsorted list detected");
    }

    private static void CheckMidnightCore(Action<bool, string> check)
    {
        var scope = new MoneyBatchScope();
        check(!scope.Active && !scope.RecordTopbarDelta(-50f) && !scope.RecordMoneyChangeEvent(), "inactive money scope does not capture");
        scope.Enter();
        scope.Enter();
        check(scope.Active, "nested money scope active");
        check(scope.RecordTopbarDelta(-100f) && scope.RecordTopbarDelta(-250f) && scope.RecordTopbarDelta(400f), "scope aggregates positive and negative deltas");
        check(!scope.ShouldSuppressSpendSound() && scope.ShouldSuppressSpendSound(), "scope plays at most one spend sound");
        check(scope.RecordMoneyChangeEvent(), "scope captures money change event");
        check(!scope.Exit(out _, out _, out _), "inner exit does not flush");
        check(scope.Exit(out float pos, out float neg, out bool evt) && pos == 400f && neg == -350f && evt && !scope.Active, "outer exit flushes exact totals and resets");
        check(!scope.Exit(out _, out _, out _), "extra exit is safe no-op");

        var expenses = new BusinessExpenseIndex<string>(StringComparer.Ordinal);
        expenses.Add("addr1", 100f, true, false, false, false);
        expenses.Add("addr1", 50f, true, false, false, false);
        expenses.Add("addr1", 500f, false, true, false, false);
        expenses.Add("addr1", 200f, false, false, true, false);
        expenses.Add("addr1", 75f, false, false, false, true);
        var t = expenses.Get("addr1");
        check(t.Salary == 150f && t.Rent == 500f && t.Marketing == 200f && t.Licensing == 75f, "expense index aggregates per address and category");
        check(expenses.Get("missing").Salary == 0f, "missing address returns zero totals");

        var market = new MarketDemandIndex();
        market.AddActiveMarketEvent("coffee", "", 15);
        market.AddActiveMarketEvent("coffee", "midtown", -5);
        market.AddActiveMarketEvent("coffee", "midtown", 10);
        market.AddWeeklyExport("coffee", 300);
        market.AddWeeklyExport("coffee", 150);
        check(market.GetMarketEventImpact("coffee", "midtown") == 20, "market demand combines global and neighborhood impacts");
        check(market.GetMarketEventImpact("coffee", "garment") == 15, "market demand excludes other neighborhoods");
        check(market.GetWeeklyExport("coffee") == 450 && market.GetWeeklyExport("tea") == 0, "weekly exports aggregate by item");

        // OrderHistoryAccumulator exact order & multi-price parity
        var acc = new OrderHistoryAccumulator();
        acc.RecordCustomer(14, true);
        acc.RecordSale("burger", 10f, 3f);
        acc.RecordSale("fries", 5f, 1.5f);
        acc.RecordCustomer(9, true);
        acc.RecordSale("burger", 10f, 3f);
        acc.RecordCustomer(14, true);
        acc.RecordSale("burger", 12f, 3f);
        acc.RecordCustomer(0, false); // null timestamp still counts customer
        check(acc.TotalCustomers == 4, "order history counts all paid customers including null timestamp");
        check(acc.Hours.Count == 2 && acc.Hours[0].Hour == 14 && acc.Hours[0].Customers == 2 && acc.Hours[1].Hour == 9 && acc.Hours[1].Customers == 1,
            "order history preserves first-seen hour order and aggregates counts");
        check(acc.Items.Count == 2 && acc.Items[0].ItemName == "burger" && acc.Items[0].Amount == 3 && acc.Items[0].TotalPrice == 32.0 &&
            acc.Items[0].MultiPrices.Count == 2 && acc.Items[0].MultiPrices[0] == (10f, 2) && acc.Items[0].MultiPrices[1] == (12f, 1),
            "order history multi-price breakdown preserves exact prices and counts");
        check(acc.Items[1].ItemName == "fries" && acc.Items[1].HasSinglePrice && acc.Items[1].SinglePrice == 5f && acc.Items[1].SinglePriceAmount == 1 &&
            (acc.Items[1].MultiPrices == null || acc.Items[1].MultiPrices.Count == 0),
            "single-price items stay on zero-dictionary inline fast path");
        acc.Reset();
        acc.RecordCustomer(8, true);
        acc.RecordSale("coffee", 4f, 1f);
        acc.RecordSale(null, 2f, 0.5f);
        acc.RecordSale("", 3f, 0.5f);
        check(acc.TotalCustomers == 1 && acc.Hours.Count == 1 && acc.Hours[0].Hour == 8 &&
            acc.Items.Count == 3 && acc.Items[0].ItemName == "coffee" && acc.Items[1].ItemName == null && acc.Items[2].ItemName == "",
            "order history accumulator resets cleanly and keeps null and empty item names distinct");

        // DemandRanker precomputed descending sort
        var ranker = new DemandRanker<string>();
        ranker.Add("low", 20f);
        ranker.Add("high", 95f);
        ranker.Add("mid", 60f);
        ranker.SortDescending();
        check(ranker.Count == 3 && ranker.EntryAt(0) == "high" && ranker.EntryAt(1) == "mid" && ranker.EntryAt(2) == "low",
            "demand ranker sorts entries descending by precomputed demand");

        // IndoorDirtSnapshot exact per-spot change detection
        var bldg = new object();
        var dirtValues = new List<float> { 0f, 12.5f, 3.0f };
        var snap = new IndoorDirtSnapshot();
        check(!snap.Active && !snap.MatchesUnchanged(bldg, dirtValues, dirtValues.Count, i => dirtValues[i]),
            "inactive indoor dirt snapshot never skips refresh");
        snap.Capture(bldg, dirtValues, dirtValues.Count, i => dirtValues[i]);
        check(snap.MatchesUnchanged(bldg, dirtValues, dirtValues.Count, i => dirtValues[i]),
            "unchanged indoor dirt list matches snapshot");
        dirtValues[1] = 12.4f;
        check(!snap.MatchesUnchanged(bldg, dirtValues, dirtValues.Count, i => dirtValues[i]),
            "in-place dirtiness change breaks snapshot match immediately");
        dirtValues[1] = 12.5f;
        check(!snap.MatchesUnchanged(new object(), dirtValues, dirtValues.Count, i => dirtValues[i]) &&
            !snap.MatchesUnchanged(bldg, new List<float> { 0f, 12.5f, 3.0f }, 3, i => dirtValues[i]),
            "building or list reference swap breaks snapshot match");
        snap.Clear();
        check(!snap.Active, "indoor dirt snapshot clears cleanly");
    }

    private static void CheckStaffingCore(Action<bool, string> check)
    {
        var idx = new BuildingShiftIndex();
        var listRef0 = new object();
        var listRef0Replaced = new object();
        idx.BeginRebuild();
        idx.SetDayHeader(0, true, 2, listRef0);
        idx.SetDayHeader(1, false, 1);
        var shift1 = new object();
        var shift2 = new object();
        var shiftClosed = new object();
        idx.AddShift(0, new IndexedShift { StartHour = 8, EndHour = 16, EmployeeId = "e1", StationId = "st1", ShiftType = 0, RawShift = shift1 });
        idx.AddShift(0, new IndexedShift { StartHour = 16, EndHour = 20, EmployeeId = "e1", StationId = "st2", ShiftType = 1, RawShift = shift2 });
        idx.AddShift(1, new IndexedShift { StartHour = 9, EndHour = 17, EmployeeId = "e1", StationId = "st1", ShiftType = 0, RawShift = shiftClosed });

        check(idx.MatchesDayHeader(0, true, 2, listRef0) && !idx.MatchesDayHeader(0, true, 3, listRef0) && !idx.MatchesDayHeader(0, true, 2, listRef0Replaced) && idx.MatchesDayHeader(1, false, 1), "day header validation detects count and list-reference changes");
        check(idx.HasAnyShift("e1") && !idx.HasAnyShift("e2"), "HasAnyShift reflects indexed shifts");
        check(idx.GetFirstStationId("e1") == "st1" && idx.GetFirstStationId("e2") == null, "GetFirstStationId returns first station");
        check(idx.GetOpenDayHours(0, "e1") == 12 && idx.GetOpenDayHours(1, "e1") == 0, "open-day hours sum only open days");
        check(ReferenceEquals(idx.FindEmployeeShiftAt(0, "e1", 10, false, 0), shift1), "active hour finds matching shift");
        check(ReferenceEquals(idx.FindEmployeeShiftAt(0, "e1", 16, true, 1), shift2), "hour boundary and type filter match");
        check(idx.FindEmployeeShiftAt(0, "e1", 16, true, 0) == null, "mismatched shift type returns null");
        check(idx.FindEmployeeShiftAt(1, "e1", 10, false, 0) == null, "closed day returns null");
        check(idx.FindStationEmployeeIdAt(0, "st1", 8) == "e1" && idx.FindStationEmployeeIdAt(0, "st1", 15) == "e1" && idx.FindStationEmployeeIdAt(0, "st1", 16) == null, "station employee lookup uses inclusive [start, end-1]");

        var q = new StationSpawnQueue(2, 2.0);
        check(q.CanRunImmediate(1), "empty queue allows immediate spawn");
        q.RecordImmediate(1, 0.5);
        check(q.CanRunImmediate(1), "second immediate spawn allowed within cap and budget");
        q.RecordImmediate(1, 0.5);
        check(!q.CanRunImmediate(1), "frame cap blocks third immediate spawn");
        check(q.Enqueue(101, true, "a") && !q.Enqueue(101, true, "a") && q.Enqueue(102, false, "b") && q.PendingCount == 2, "station spawn queue deduplicates station IDs");
        check(!q.TryDequeue(1, out _), "dequeue respects same-frame cap");
        check(q.TryDequeue(2, out var e1) && e1.StationId == 101, "next frame unlocks dequeue");
        q.Account(2, 2.5);
        check(!q.TryDequeue(2, out _), "soft time budget stops further spawns in same frame");
        check(q.TryDequeue(3, out var e2) && e2.StationId == 102 && q.PendingCount == 0, "remaining entry drains on following frame");
    }

    private static void CheckSleepCore(Action<bool, string> check)
    {
        var pacer = new SleepPacer(60f, 30f, 14.0);
        check(pacer.ClampStep(240f) == 60f, "sleep pacer clamps fast-forward step to 60m on normal frame");
        check(pacer.ClampStep(20f) == 20f, "sleep pacer preserves small step");
        pacer.ObserveFrameMs(18.0);
        check(pacer.ClampStep(240f) == 30f, "sleep pacer lowers cap to 30m after slow frame");
        pacer.Reset();
        check(pacer.ClampStep(240f) == 60f, "sleep pacer reset restores normal cap");

        var lights = new DeferredLightQueue(2, 1.0);
        check(lights.Enqueue(1, "b1") && !lights.Enqueue(1, "b1") && lights.Enqueue(2, "b2") && lights.Enqueue(3, "b3") && lights.PendingCount == 3, "light queue deduplicates targets");
        int ran = lights.Drain(_ => 0.4);
        check(ran == 2 && lights.PendingCount == 1, "light queue caps work per frame");
        ran = lights.Drain(_ => 0.2);
        check(ran == 1 && lights.PendingCount == 0, "light queue finishes remainder on next tick");
        lights.Enqueue(4, "b4");
        lights.Enqueue(5, "b5");
        ran = lights.Drain(_ => 1.5);
        check(ran == 1 && lights.PendingCount == 1, "light queue stops when soft ms budget exceeded");
        lights.Clear();
        check(lights.PendingCount == 0, "light queue clear empties pending");
    }

    private static void CheckSaveSnapshotCache(Action<bool, string> check)
    {
        var schema = new SaveSnapshotSchema(t => t.GetFields());
        var cache = new SaveSnapshotCache(o => o is SubtreeNode);

        var shared = new object();
        var cleanNode = new SubtreeNode { Name = "clean", Values = new List<int> { 1, 2, 3 } };
        var dirtyNode = new SubtreeNode { Name = "dirty", Values = new List<int> { 4, 5 } };
        var aliasedNode = new SubtreeNode { Name = "aliased", Values = new List<int> { 6 }, Shared = shared };
        var root = new RootGraph { Subtrees = new List<SubtreeNode> { cleanNode, dirtyNode, aliasedNode }, ExternalRef = shared };

        // Capture 1: populates cache; cleanNode & dirtyNode isolated, aliasedNode shares ExternalRef and must be disqualified.
        var c1 = new SaveSnapshotCopy(schema, 5000, cache, 64);
        var snap1 = (RootGraph)c1.Copy(root);
        c1.CommitCache();
        check(c1.CacheHits == 0 && cache.CachedCount == 2 && cache.Disqualified == 1, "isolated subtrees cached and cross-scope aliased subtree disqualified");
        check(ReferenceEquals(snap1.Subtrees[2].Shared, snap1.ExternalRef), "disqualified aliased subtree preserves exact reference identity");

        // Capture 2: mark dirtyNode dirty, mutate dirtyNode, keep cleanNode untouched.
        dirtyNode.Name = "dirty-v2";
        dirtyNode.Values.Add(99);
        cache.MarkDirty(dirtyNode);
        var c2 = new SaveSnapshotCopy(schema, 5000, cache, 64);
        var snap2 = (RootGraph)c2.Copy(root);
        c2.CommitCache();
        check(c2.CacheHits == 1, "clean subtree hits cache on second capture");
        check(ReferenceEquals(snap2.Subtrees[0], snap1.Subtrees[0]), "clean subtree reuses cached immutable clone");
        check(!ReferenceEquals(snap2.Subtrees[1], snap1.Subtrees[1]) && snap2.Subtrees[1].Name == "dirty-v2" && snap2.Subtrees[1].Values.Count == 3, "dirty subtree re-copied with updated data");
        check(snap1.Subtrees[1].Name == "dirty" && snap1.Subtrees[1].Values.Count == 2, "previous snapshot remained isolated from mutation");
        check(ReferenceEquals(snap2.Subtrees[2].Shared, snap2.ExternalRef), "disqualified aliased subtree still preserves identity on second capture");

        // Intra-scope self-alias must NOT disqualify an otherwise isolated subtree.
        var intraShared = new List<int> { 7, 8 };
        var intraNode = new SubtreeNode { Name = "intra", Values = intraShared, Shared = intraShared };
        var root2 = new RootGraph { Subtrees = new List<SubtreeNode> { intraNode } };
        var cache2 = new SaveSnapshotCache(o => o is SubtreeNode);
        var c3 = new SaveSnapshotCopy(schema, 5000, cache2, 32);
        var snap3 = (RootGraph)c3.Copy(root2);
        c3.CommitCache();
        check(cache2.CachedCount == 1 && cache2.Disqualified == 0 && ReferenceEquals(snap3.Subtrees[0].Values, snap3.Subtrees[0].Shared), "intra-scope alias stays eligible and preserves identity");
    }

    private static ForeignHook Hook(string owner, string asm, string target, string patch, string kind)
    {
        var spec = new HookSpec(target, patch, kind);
        return new ForeignHook(spec.TargetType, spec.TargetMethod, owner, asm, "1.0.0.0", spec.PatchType, spec.PatchMethod, kind);
    }

    private static ForeignHook[] Hooks(string owner, string asm, string guard, bool withRig)
    {
        var set = ForeignPatchCatalog.All.First(s => s.Guard == guard && s.Owner == owner && s.Assembly == asm);
        return set.Required.Concat(withRig ? set.RigHooks : new HookSpec[0])
            .Select(h => new ForeignHook(h.TargetType, h.TargetMethod, owner, asm, "1.0.0.0", h.PatchType, h.PatchMethod, h.Kind)).ToArray();
    }

    private static void CheckForeignPatchPolicy(Action<bool, string> check)
    {
        const string ft = "foodtrucks.mod", ftAsm = "FoodTrucks", pc = "persistentcity.save-handoff", pcAsm = "PersistentCity";
        const string rigOwner = "agent-rig.save-campaign", rigAsm = "AgentRigOps";
        string autosave = ForeignPatchCatalog.Autosave;
        ForeignDecision Run(string guard, bool rig, params ForeignHook[] hooks) => ForeignPatchPolicy.Evaluate(guard, hooks, rig, ForeignPatchCatalog.All);

        // Exact audited hook sets compose, with any assembly version (no hash).
        var ftSave = Hooks(ft, ftAsm, autosave, false);
        check(ftSave.Length == 3 && !Run(autosave, false, ftSave).Refused, "Food Trucks exact save hook set composes without the rig");
        check(!Run(autosave, true, ftSave).Refused, "Food Trucks exact save hook set composes with the rig loaded");
        var ftOtherVersion = ftSave.Select(h => new ForeignHook(h.TargetType, h.TargetMethod, h.Owner, h.Assembly, "0.11.0.0", h.PatchType, h.PatchMethod, h.Kind)).ToArray();
        check(!Run(autosave, false, ftOtherVersion).Refused, "Food Trucks update with the same hooks still composes");
        check(!Run(autosave, false, Hooks(pc, pcAsm, autosave, false)).Refused, "Persistent City exact save hook set composes");
        check(!Run(autosave, false, ftSave.Concat(Hooks(pc, pcAsm, autosave, false)).ToArray()).Refused, "Food Trucks and Persistent City compose together");

        // Extra, missing, renamed or re-kinded hooks refuse.
        check(Run(autosave, false, ftSave.Concat(new[] { Hook(ft, ftAsm, "SaveGameSerializationHelper.SerializeBinaryData", "FoodTrucks.NewHook.SerializePrefix", "prefix") }).ToArray()).Refused,
            "extra Food Trucks hook refuses");
        check(Run(autosave, false, ftSave.Take(2).ToArray()).Refused, "missing Food Trucks hook refuses");
        check(Run(autosave, false, ftSave.Select(h => h.PatchMethod == "SerializeFinalizer"
            ? new ForeignHook(h.TargetType, h.TargetMethod, h.Owner, h.Assembly, h.AssemblyVersion, h.PatchType, h.PatchMethod, "postfix") : h).ToArray()).Refused,
            "changed patch kind refuses");
        check(Run(autosave, false, ftSave.Select(h => h.PatchMethod == "SerializeFinalizer"
            ? new ForeignHook(h.TargetType, h.TargetMethod, h.Owner, h.Assembly, h.AssemblyVersion, h.PatchType, h.PatchMethod, "transpiler") : h).ToArray()).Refused,
            "transpiler in place of an audited hook refuses");
        check(Run(autosave, false, ftSave.Concat(new[] { ftSave[0] }).ToArray()).Refused, "duplicate audited hook refuses");
        check(Run(autosave, false, ftSave.Select(h => new ForeignHook("SaveGameManager", "Save", h.Owner, h.Assembly, h.AssemblyVersion, h.PatchType, h.PatchMethod, h.Kind)).ToArray()).Refused,
            "audited hooks on another target refuse");
        var pcSave = Hooks(pc, pcAsm, autosave, false);
        check(Run(autosave, false, pcSave.Skip(1).ToArray()).Refused, "partial Persistent City group refuses");

        // Unknown owner or assembly refuses, also with an audited hook shape.
        check(Run(autosave, false, ftSave.Select(h => new ForeignHook(h.TargetType, h.TargetMethod, "other.mod", h.Assembly, h.AssemblyVersion, h.PatchType, h.PatchMethod, h.Kind)).ToArray()).Refused,
            "unknown Harmony owner refuses");
        check(Run(autosave, false, ftSave.Select(h => new ForeignHook(h.TargetType, h.TargetMethod, h.Owner, "OtherMod", h.AssemblyVersion, h.PatchType, h.PatchMethod, h.Kind)).ToArray()).Refused,
            "audited owner from another assembly refuses");
        var mixed = Run(autosave, false, ftSave.Concat(new[] { Hook("third.party", "ThirdParty", "SaveGameManager.Save", "ThirdParty.Hooks.SavePrefix", "prefix") }).ToArray());
        check(mixed.Refused && mixed.AcceptedOwners.Count == 1 && mixed.RefusedOwners.Count == 1, "one refused owner refuses the guard and both owners are reported");
        check(mixed.Lines.Count == 4 && mixed.Lines.All(l => l.Contains("owner=") && l.Contains("asm=") && l.Contains("method=") && l.Contains("kind=")),
            "every foreign hook gets a log line with owner, assembly, method and kind");

        // Audits are per guard: a set accepted on one guard does not compose on another.
        check(Run(ForeignPatchCatalog.Alerts, false, ftSave).Refused, "audited save hooks refuse on an unrelated guard");

        // Rig-only owners and rig-only hooks need the agent rig runtime.
        var rigSave = Hooks(rigOwner, rigAsm, autosave, true);
        check(rigSave.Length == 14 && Run(autosave, false, rigSave).Refused, "rig save profiler refuses without the agent rig runtime");
        check(!Run(autosave, true, rigSave).Refused, "rig save profiler composes with the agent rig runtime");
        check(Run(autosave, true, rigSave.Skip(1).ToArray()).Refused, "rig save profiler with a changed hook set refuses");
        var ftBridge = Hooks(ft, ftAsm, autosave, true);
        check(ftBridge.Length == 5 && Run(autosave, false, ftBridge).Refused, "Food Trucks test bridge hooks refuse without the agent rig runtime");
        check(!Run(autosave, true, ftBridge).Refused, "Food Trucks test bridge hooks compose with the agent rig runtime");
        check(!Run(autosave, true, ftBridge.Concat(rigSave).Concat(Hooks(pc, pcAsm, autosave, false)).ToArray()).Refused, "full rig save stack composes");
        var rigPortrait = Hooks(rigOwner, rigAsm, ForeignPatchCatalog.Portrait, true);
        check(Run(ForeignPatchCatalog.Portrait, false, rigPortrait).Refused && !Run(ForeignPatchCatalog.Portrait, true, rigPortrait).Refused,
            "rig portrait timing hooks need the agent rig runtime");

        // Persistent City's runtime-built food-contract postfix composes with staffing beside its food-authority prefix.
        string staffing = ForeignPatchCatalog.Staffing;
        var resetHooks = Hooks("persistentcity.food-authority", pcAsm, staffing, false).Concat(Hooks("persistentcity.food-contract", pcAsm, staffing, false)).ToArray();
        check(resetHooks.Length == 2 && resetHooks[1].PatchType == "PersistentCity.Runtime.LoadedCatalogueLifecycleMembers+Postfixes" && !Run(staffing, false, resetHooks).Refused,
            "Persistent City food-authority and food-contract hooks on BuildingRegistration.Reset compose with staffing");
        check(Run(staffing, false, Hook("persistentcity.food-contract", pcAsm, "BuildingRegistration.Reset", "PersistentCity.Runtime.LoadedCatalogueLifecycleMembers+Postfixes.Hook20", "postfix")).Refused,
            "a different food-contract hook on Reset refuses staffing");

        // Odin: only the rig's serialize hold, only with the rig runtime, and only as the whole Odin patch set.
        string odin = ForeignPatchCatalog.AutosaveOdin;
        var hold = Hooks(rigOwner, rigAsm, odin, true);
        check(hold.Length == 1 && hold[0].TargetType == "BinaryDataWriter" && hold[0].Kind == "finalizer", "rig Odin serialize hold is one finalizer on BinaryDataWriter.FlushToStream");
        check(Run(odin, false, hold).Refused && !Run(odin, true, hold).Refused, "rig Odin serialize hold needs the agent rig runtime");
        check(Run(odin, true, hold.Concat(new[] { Hook(rigOwner, rigAsm, "BinaryDataWriter.FlushToStream", "AgentRigOps.SaveWorld.PhasePrefix", "prefix") }).ToArray()).Refused,
            "an extra rig Odin hook refuses");
        check(Run(odin, true, hold.Concat(new[] { Hook("other.mod", "OtherMod", "SerializationPolicies.get_Unity", "OtherMod.Hooks.Policy", "prefix") }).ToArray()).Refused,
            "another owner's Odin patch refuses beside the rig hold");
        check(Run(autosave, true, hold).Refused, "the Odin hold is not accepted on the save-method guard");

        // Alternative audited sets for one owner: either exact set composes, a union does not.
        string tick = ForeignPatchCatalog.SmoothSleep, clock = "hart.persistentcity.cityclock.v1";
        var both = new[] { Hook(clock, pcAsm, "GameManager.RunMainGameTick", "PersistentCity.Runtime.NativeCityClock.TickPrefix", "prefix"),
                           Hook(clock, pcAsm, "GameManager.RunMainGameTick", "PersistentCity.Runtime.NativeCityClock.AccountingPrefix", "prefix") };
        check(!Run(tick, false, both).Refused && !Run(tick, false, both[1]).Refused, "either audited city clock set composes");
        check(Run(tick, false, both[0]).Refused, "city clock tick prefix alone is not an audited set");
        var ftTick = Hooks(ft, ftAsm, tick, false);
        check(!Run(tick, false, ftTick).Refused && Run(tick, false, Hooks(ft, ftAsm, tick, true)).Refused && !Run(tick, true, Hooks(ft, ftAsm, tick, true)).Refused,
            "Food Trucks tick hooks compose; its bridge clamp needs the rig");
        check(Run("unknown.guard", true, ftSave).Refused, "a guard without audits refuses every foreign owner");
        check(!Run(autosave, false).Refused && Run(autosave, false).Lines.Count == 0, "no foreign hooks: nothing to refuse");
    }

    private static void CheckSaveHookCompat(Action<bool, string> check)
    {
        CheckForeignPatchPolicy(check);

        // Complete hook group validation
        check(SaveHookCompatCore.ValidateHookGroups(false, false, false, false, false, false, out _), "empty hook groups allowed");
        check(SaveHookCompatCore.ValidateHookGroups(true, true, true, true, true, true, out _), "complete FoodTrucks and PersistentCity groups allowed");
        check(!SaveHookCompatCore.ValidateHookGroups(true, false, true, false, false, false, out _), "partial VehicleTodos pair refused");
        check(!SaveHookCompatCore.ValidateHookGroups(true, true, false, false, false, false, out _), "mismatched VehicleTodos state type refused");
        check(!SaveHookCompatCore.ValidateHookGroups(false, false, false, true, true, false, out _), "partial PersistentCity group refused");
        // Ownerless DynamicMethod host assembly check (must be dynamic and distinct from mod/test assembly)
        check(SaveSnapshotSchema.DynamicMethodHostAssembly != null && SaveSnapshotSchema.DynamicMethodHostAssembly.IsDynamic &&
            !ReferenceEquals(SaveSnapshotSchema.DynamicMethodHostAssembly, typeof(SaveSnapshotSchema).Assembly),
            "DynamicMethodHostAssembly resolves to anonymous dynamic host, not owner assembly");
    }
}
