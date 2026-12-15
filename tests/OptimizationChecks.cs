using System;
using System.Collections.Generic;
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

    private static void CheckSaveHookCompat(Action<bool, string> check)
    {
        const string ftSha = SaveHookCompatCore.AuditedFoodTrucksSha256;
        const string pcSha = SaveHookCompatCore.AuditedPersistentCitySha256;
        const string badSha = "0000000000000000000000000000000000000000000000000000000000000000";

        // FoodTrucks audited hooks with exact SHA-256
        check(SaveHookCompatCore.IsAuditedHook("foodtrucks.mod", "FoodTrucks", ftSha, "SaveGameSerializationHelper", "SerializeBinaryData", "FoodTrucks.SaveGuard", "SerializePrefix", "prefix"), "audited FoodTrucks SaveGuard prefix allowed");
        check(SaveHookCompatCore.IsAuditedHook("foodtrucks.mod", "FoodTrucks", ftSha, "SaveGameSerializationHelper", "SerializeBinaryData", "FoodTrucks.VehicleTodos", "SerializePrefix", "prefix"), "audited FoodTrucks VehicleTodos prefix allowed");
        check(SaveHookCompatCore.IsAuditedHook("foodtrucks.mod", "FoodTrucks", ftSha, "SaveGameSerializationHelper", "SerializeBinaryData", "FoodTrucks.VehicleTodos", "SerializeFinalizer", "finalizer"), "audited FoodTrucks VehicleTodos finalizer allowed");
        check(SaveHookCompatCore.IsAuditedHook("foodtrucks.mod", "FoodTrucks", ftSha, "SaveGameSerializationHelper", "SerializeBinaryData", "FoodTrucks.TestBridgeCommands", "SerializeFinalizer", "finalizer"), "audited FoodTrucks TestBridge serialize finalizer allowed");
        check(SaveHookCompatCore.IsAuditedHook("foodtrucks.mod", "FoodTrucks", ftSha, "SaveGameSerializationHelper", "CompressBinaryData", "FoodTrucks.TestBridgeCommands", "CompressFinalizer", "finalizer"), "audited FoodTrucks TestBridge compress finalizer allowed");

        // PersistentCity audited hooks with exact SHA-256
        check(SaveHookCompatCore.IsAuditedHook("persistentcity.save-handoff", "PersistentCity", pcSha, "SaveGameManager", "Save", "PersistentCity.Runtime.NativeSaveHandOff", "SavePrefix", "prefix"), "audited PersistentCity SavePrefix allowed");
        check(SaveHookCompatCore.IsAuditedHook("persistentcity.save-handoff", "PersistentCity", pcSha, "SaveGameManager", "Save", "PersistentCity.Runtime.NativeSaveHandOff", "SavePostfix", "postfix"), "audited PersistentCity SavePostfix allowed");
        check(SaveHookCompatCore.IsAuditedHook("persistentcity.save-handoff", "PersistentCity", pcSha, "SaveGameSerializationHelper", "CompressBinaryData", "PersistentCity.Runtime.NativeSaveHandOff", "CompressPrefix", "prefix"), "audited PersistentCity CompressPrefix allowed");

        // Negative cases (must refuse)
        check(!SaveHookCompatCore.IsAuditedHook("foodtrucks.mod", "FoodTrucks", badSha, "SaveGameSerializationHelper", "SerializeBinaryData", "FoodTrucks.SaveGuard", "SerializePrefix", "prefix"), "unaudited FoodTrucks SHA-256 refused");
        check(!SaveHookCompatCore.IsAuditedHook("persistentcity.save-handoff", "PersistentCity", badSha, "SaveGameManager", "Save", "PersistentCity.Runtime.NativeSaveHandOff", "SavePrefix", "prefix"), "unaudited PersistentCity SHA-256 refused");
        check(!SaveHookCompatCore.IsAuditedHook("foodtrucks.mod", "FoodTrucks", null, "SaveGameSerializationHelper", "SerializeBinaryData", "FoodTrucks.SaveGuard", "SerializePrefix", "prefix"), "missing SHA-256 refused");
        check(!SaveHookCompatCore.IsAuditedHook("foodtrucks.mod", "FoodTrucks", ftSha, "SaveGameSerializationHelper", "SerializeBinaryData", "FoodTrucks.SaveGuard", "SerializePrefix", "transpiler"), "transpiler always refused");
        check(!SaveHookCompatCore.IsAuditedHook("foodtrucks.mod", "FoodTrucks", ftSha, "SaveGameSerializationHelper", "SerializeBinaryData", "FoodTrucks.SaveGuard", "SerializePrefix", "innerprefix"), "innerprefix always refused");
        check(!SaveHookCompatCore.IsAuditedHook("foodtrucks.mod", "FoodTrucks", ftSha, "SaveGameSerializationHelper", "SerializeBinaryData", "FoodTrucks.SaveGuard", "SerializePrefix", "postfix"), "mismatched patch kind refused for FoodTrucks");
        check(!SaveHookCompatCore.IsAuditedHook("persistentcity.save-handoff", "PersistentCity", pcSha, "SaveGameManager", "Save", "PersistentCity.Runtime.NativeSaveHandOff", "SavePrefix", "postfix"), "mismatched patch kind refused for PersistentCity");
        check(!SaveHookCompatCore.IsAuditedHook("other.mod", "FoodTrucks", ftSha, "SaveGameSerializationHelper", "SerializeBinaryData", "FoodTrucks.SaveGuard", "SerializePrefix", "prefix"), "unknown Harmony owner refused");
        check(!SaveHookCompatCore.IsAuditedHook("foodtrucks.mod", "OtherMod", ftSha, "SaveGameSerializationHelper", "SerializeBinaryData", "FoodTrucks.SaveGuard", "SerializePrefix", "prefix"), "unknown assembly refused");
        check(!SaveHookCompatCore.IsAuditedHook("foodtrucks.mod", "FoodTrucks", ftSha, "SaveGameManager", "Save", "FoodTrucks.SaveGuard", "SerializePrefix", "prefix"), "unexpected target method refused");
        check(!SaveHookCompatCore.IsAuditedHook("foodtrucks.mod", "FoodTrucks", ftSha, "SaveGameSerializationHelper", "SerializeBinaryData", "FoodTrucks.NewHook", "SerializePrefix", "prefix"), "unreviewed FoodTrucks method refused");
        check(!SaveHookCompatCore.IsAuditedHook("persistentcity.save-handoff", "PersistentCity", pcSha, "SaveGameSerializationHelper", "SerializeBinaryData", "PersistentCity.Runtime.NativeSaveHandOff", "SerializePrefix", "prefix"), "unreviewed PersistentCity hook refused");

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
