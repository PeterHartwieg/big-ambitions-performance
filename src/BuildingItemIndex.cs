using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using BigAmbitions.Items;
using BigAmbitions.Tags;
using Buildings.Retail.Simulation;
using HarmonyLib;
using Helpers;
using UI.Smartphone.Apps.MyEmployees;

namespace CityPerformance
{
    // The hourly business tick and restocking walk every item in a building (furniture, walls decor, lamps, boxes) to find
    // the few that matter: shelves, stock containers, workstations, a job board, security panels and signs. This feature
    // leaves those method bodies as they are and only changes what they walk: right after a method loads the building's item
    // dictionary, Source swaps in a dictionary holding just the items that method would not skip, in the same order. The
    // game's own conditions still run on every item left, so a filter only has to keep everything the method acts on.
    // Anything unusual hands back the building's own dictionary. See docs/reviews/2026-12-25-building-item-index.md.
    internal static class BuildingItemIndex
    {
        internal enum Filter
        {
            Assignable, JobBoards, SecuritySigns, Shelves, ShelvesAndPanels, StockContainers,
            Storage, StorageAndShelves, // CountTotalResourcesInStock without and with includeProducers
            Count
        }

        private sealed class Target
        {
            internal string Name;
            internal MethodInfo Method;
            internal Filter[] Filters; // one per anchor, in body order
            internal bool ByAddress;   // the dictionary comes from ItemHelper.GetItemsByAddress instead of the field
            internal bool Installed;
            internal volatile bool Active;
            internal string Guard => ForeignPatchCatalog.ItemIndex + Name;
        }

        private const ItemType ShelfTypes = ItemType.PointOfSale | ItemType.ShowcaseShelf;
        private const int MinimumItems = 16;

        internal static volatile bool Enabled = true, Faulted;
        private static bool installed;
        private static int mainThreadId, day = int.MinValue;
        private static Target[] targets = Array.Empty<Target>();
        private static ItemIndexCore<ItemInstance> index;
        private static readonly FieldInfo itemsField = AccessTools.Field(typeof(BuildingRegistration), "itemInstances");
        private static readonly MethodInfo itemsByAddress = AccessTools.DeclaredMethod(typeof(ItemHelper), "GetItemsByAddress", new[] { typeof(Address) });
        private static readonly MethodInfo getValues = AccessTools.PropertyGetter(typeof(Dictionary<string, ItemInstance>), "Values");

        internal static void Install()
        {
            installed = false; Faulted = false; targets = Array.Empty<Target>();
            mainThreadId = Thread.CurrentThread.ManagedThreadId;
            try
            {
                if (!PerformanceMod.Verified)
                {
                    PerformanceMod.Log("Not active: building item index (game version gate off).");
                    return;
                }
                if (itemsField?.FieldType != typeof(Dictionary<string, ItemInstance>) || itemsByAddress?.ReturnType != typeof(Dictionary<string, ItemInstance>))
                {
                    PerformanceMod.Log("Not active: building item index (building item storage changed).");
                    return;
                }
                // Without the dictionary's own change counter a stale list could not be recognised.
                var versionField = AccessTools.Field(typeof(Dictionary<string, ItemInstance>), "_version");
                if (versionField?.FieldType != typeof(int))
                {
                    PerformanceMod.Log("Not active: building item index (dictionary change counter not found).");
                    return;
                }
                var version = AccessTools.FieldRefAccess<Dictionary<string, ItemInstance>, int>(versionField);
                index = new ItemIndexCore<ItemInstance>((int)Filter.Count, MinimumItems, d => version(d), Match);
                targets = Targets();
                foreach (var target in targets) InstallTarget(target);
                installed = targets.Any(t => t.Installed);
                PerformanceMod.Log((installed ? "Active" : "Not active") + ": building item index on " + targets.Count(t => t.Active) + " of " + targets.Length +
                    " building scans; defaults on; hourly business, stock and security checks walk only the items they use.");
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Not active: building item index: " + e.Message);
            }
        }

        private static Target[] Targets()
        {
            var registration = typeof(BuildingRegistration);
            Target Field(string name, Type type, string method, Type[] parameters, params Filter[] filters) =>
                new Target { Name = name, Method = AccessTools.DeclaredMethod(type, method, parameters), Filters = filters };
            Target Address(string name, Type type, string method, Type[] parameters, Filter filter) =>
                new Target { Name = name, Method = AccessTools.DeclaredMethod(type, method, parameters), Filters = new[] { filter }, ByAddress = true };
            return new[]
            {
                Field("assignable", registration, "GetAssignableItems", new[] { typeof(List<ItemInstance>) }, Filter.Assignable),
                Field("job-board", typeof(JobBoardCandidateGenerator), "IsThereAJobBoard", new[] { registration }, Filter.JobBoards),
                Field("theft", typeof(BusinessSecurityHelper), "SimulateTheft", new[] { registration }, Filter.Shelves, Filter.SecuritySigns),
                Address("security", typeof(BusinessSecurityHelper), "GetSecurityCamerasAndPanelsProtection",
                    new[] { registration, typeof(float).MakeByRefType(), typeof(float).MakeByRefType() }, Filter.ShelvesAndPanels),
                Field("fill", typeof(ItemHelper), "FillUpShowcaseShelfOrPointOfSale", new[] { typeof(ItemInstance) }, Filter.StockContainers),
                Address("stock-count", typeof(BuildingHelper), "CountTotalResourcesInStock",
                    new[] { typeof(Address), typeof(string), typeof(bool), typeof(bool), typeof(bool) }, Filter.Storage),
                Field("restock-count", typeof(ReStockingHelper), "CountAvailableStock", new[] { registration, typeof(string) }, Filter.StockContainers),
                Field("restock-move", typeof(ReStockingHelper), "MoveStockFromBuildingStorage",
                    new[] { registration, typeof(ItemInstance), typeof(string), typeof(int) }, Filter.StockContainers),
                Field("stock-tasks", typeof(RetailBusinessSimulator), "UpdateStockTasksFromFurniture", new[] { registration }, Filter.Shelves),
            };
        }

        // Each method stands alone: a changed body or another mod's patch keeps only that one on the game's own walk.
        private static void InstallTarget(Target target)
        {
            try
            {
                if (target.Method == null) { PerformanceMod.Log("Building item index: " + target.Name + " stays native (method signature changed)."); return; }
                if (Conflict(target)) { PerformanceMod.Log("Building item index: " + target.Name + " stays native (conflicting patch)."); return; }
                // Refuse before patching when the body is not the reviewed one.
                Rewrite(DetailedTrace.Instructions(target.Method), target.Method);
                PerformanceMod.Harmony.Patch(target.Method, transpiler: new HarmonyMethod(typeof(BuildingItemIndex), nameof(Transpile)));
                target.Installed = target.Active = true;
            }
            catch (Exception e)
            {
                target.Active = false;
                try { if (target.Method != null) PerformanceMod.Harmony.Unpatch(target.Method, AccessTools.Method(typeof(BuildingItemIndex), nameof(Transpile))); } catch { /* Already logged below. */ }
                PerformanceMod.Log("Building item index: " + target.Name + " stays native: " + e.Message);
            }
        }

        // Harmony runs this again whenever any mod patches the method later. If an earlier transpiler changed the anchors by
        // then, hand its code through unchanged; throwing here would fail that mod's patch.
        internal static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var code = instructions.ToList();
            try { return Rewrite(code, original); }
            catch (Exception e)
            {
                PerformanceMod.Log("Building item index: " + original?.Name + " stays native: " + e.Message);
                return code;
            }
        }

        // Exactly one "load the item dictionary, take .Values" per filter, and no other use of the dictionary in the body.
        // The swap goes between the two; every existing instruction stays, with its labels.
        internal static List<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            int number = Array.FindIndex(targets, t => t.Method != null && t.Method == original);
            if (number < 0) throw new InvalidOperationException("not a building item index method.");
            var target = targets[number];
            var code = instructions.Select(i => new CodeInstruction(i)).ToList();
            var anchors = Enumerable.Range(0, code.Count).Where(i => target.ByAddress
                ? code[i].opcode == OpCodes.Call && Equals(code[i].operand, itemsByAddress)
                : code[i].opcode == OpCodes.Ldfld && Equals(code[i].operand, itemsField)).ToList();
            if (anchors.Count != target.Filters.Length || anchors.Any(i => i + 1 >= code.Count || !code[i + 1].Calls(getValues)))
                throw new InvalidOperationException(original.Name + " no longer walks the building's items the reviewed way.");
            for (int n = anchors.Count - 1; n >= 0; n--)
            {
                var insert = new List<CodeInstruction>();
                if (target.Filters[n] == Filter.Storage)
                {
                    insert.Add(new CodeInstruction(OpCodes.Ldarg_2)); // includeProducers
                    insert.Add(new CodeInstruction(OpCodes.Ldc_I4, number));
                    insert.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(BuildingItemIndex), nameof(StockSource))));
                }
                else
                {
                    insert.Add(new CodeInstruction(OpCodes.Ldc_I4, (int)target.Filters[n]));
                    insert.Add(new CodeInstruction(OpCodes.Ldc_I4, number));
                    insert.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(BuildingItemIndex), nameof(Source))));
                }
                code.InsertRange(anchors[n] + 1, insert);
            }
            return code;
        }

        internal static Dictionary<string, ItemInstance> StockSource(Dictionary<string, ItemInstance> items, bool includeProducers, int target) =>
            Source(items, (int)(includeProducers ? Filter.StorageAndShelves : Filter.Storage), target);

        // Takes the dictionary a game method just loaded and returns the one it walks.
        internal static Dictionary<string, ItemInstance> Source(Dictionary<string, ItemInstance> items, int filter, int target)
        {
            // The thread comes first: a worker thread must not touch Unity-backed CityEntry.Ready or the index.
            if (items == null || Thread.CurrentThread.ManagedThreadId != mainThreadId || !installed || !Enabled || Faulted || !targets[target].Active) return items;
            try
            {
                if (!CityEntry.Ready || MidnightCleanup.MultiplayerActive || SaveGameManager.Current == null) return items;
                int today = SaveGameManager.Current.Day;
                if (today != day)
                {
                    // A daily fresh start bounds how long a removed building or an item type edited by a mod can linger.
                    day = today;
                    index.Clear();
                    CheckConflicts();
                    if (!targets[target].Active) return items;
                }
                return index.Get(items, filter);
            }
            catch (Exception e)
            {
                Faulted = true;
                try { index?.Clear(); } catch { /* Already reported below. */ }
                PerformanceMod.Log("Building item index disabled after error; the game walks every item again: " + e.Message);
                return items;
            }
        }

        // What the scanning methods test, minus the parts that can change without the building's item list changing (cargo,
        // stock amounts, isSecured): those stay with the game's own condition.
        private static ItemMatch Match(int filter, ItemInstance instance)
        {
            if (instance == null) return ItemMatch.Unknown;
            // suppressError: the game logs an unknown name itself when, and only when, its own walk reaches it.
            var named = ItemsGetter.GetByName(instance.itemName, true);
            if (named == null) return ItemMatch.Unknown;
            // The job board check looks the name up each time; every other one uses the instance's remembered item.
            var item = filter == (int)Filter.JobBoards ? named : instance.ItemCached;
            bool keep;
            switch ((Filter)filter)
            {
                case Filter.Assignable: keep = item.assignable; break;
                case Filter.JobBoards: keep = item.HasTag(TagRef.Itemtag.isattractingcandidates); break;
                case Filter.SecuritySigns: keep = item.HasTag(TagRef.Itemtag.issecuritysign); break;
                case Filter.Shelves: keep = (item.type & ShelfTypes) != 0; break;
                case Filter.ShelvesAndPanels: keep = (item.type & ItemType.ShowcaseShelf) != 0 || item.HasTag(TagRef.Itemtag.issecuritypanel); break;
                case Filter.StockContainers: keep = item.HasTag(TagRef.Itemtag.isstockcontainer); break;
                case Filter.Storage: keep = Stores(item); break;
                case Filter.StorageAndShelves: keep = (item.type & ShelfTypes) != 0 || Stores(item); break;
                default: return ItemMatch.Unknown;
            }
            return keep ? ItemMatch.Keep : ItemMatch.Drop;
        }

        private static bool Stores(Item item) => item.HasTag(TagRef.Itemtag.isstockcontainer) || item.HasTag(TagRef.Itemtag.iswarehousestorage);

        private static bool Conflict(Target target) => ForeignPatches.Conflict(target.Guard, "building item index: " + target.Name, target.Method);

        // At city start and once per in-game day; other mods may patch after CP loads.
        private static void CheckConflicts()
        {
            foreach (var target in targets)
                if (target.Installed) target.Active = !Conflict(target);
        }

        internal static void StartCity()
        {
            if (!installed) return;
            Reset();
            CheckConflicts();
        }

        internal static void EndCity() => Reset();

        private static void Reset() { day = int.MinValue; index?.Clear(); }

        internal static void SetEnabled(bool value)
        {
            Enabled = value;
            if (!value) Reset();
            PerformanceMod.Log("Building item index requested=" + value + "; installed=" + installed + "; faulted=" + Faulted);
        }

        internal static void Describe(List<string> output)
        {
            output.Add("building_item_index_requested=" + Enabled + "; installed=" + installed + "; faulted=" + Faulted +
                "; scans=" + targets.Count(t => t.Active) + "/" + targets.Length + "; hits=" + (index?.Hits ?? 0) + "; builds=" + (index?.Builds ?? 0) +
                "; native_passes=" + (index?.Passes ?? 0) + "; unknown_item_fallbacks=" + (index?.Unknowns ?? 0) +
                "; item_visits_avoided=" + (index?.ItemsSkipped ?? 0));
        }
    }
}
