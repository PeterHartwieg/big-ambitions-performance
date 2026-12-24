using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;

// Runs the game's own scanning methods over fabricated buildings twice, first as shipped and then with BuildingItemIndex
// installed, and compares everything they returned, changed, drew from Random or logged. Unity is never started: item
// definitions are managed shells, and calls that need the engine or the UI are replaced identically in both passes.
internal static class ItemIndexChecks
{
    private static readonly StringBuilder transcript = new();
    private static readonly List<string> lines = new();
    private static readonly Dictionary<int, object> registrations = new();
    private static System.Random random;
    private static object businessType, buildingType, sizeData;
    private static bool quiet;

    private static bool CaptureLog(string text) { lines.Add(text); return false; }
    private static void Note(string text) { if (!quiet) transcript.Append(text).Append('\n'); }

    // Stand-ins for engine, catalogue and UI calls.
    private static bool LogError(object message) { Note("LogError " + message); return false; }
    private static bool ReadyStub(ref bool __result) { __result = true; return false; }
    private static bool CustomersStub(ref int __result) { __result = 20; return false; }
    private static bool BusinessTypeStub(ref object __result) { __result = businessType; return false; }
    private static bool BuildingTypeStub(ref object __result) { __result = buildingType; return false; }
    private static bool SizeStub(ref object __result) { __result = sizeData; return false; }
    private static bool TypeNameStub(ref string __result) { __result = "fixture"; return false; }
    private static bool RegistrationStub(object address, ref object __result)
    {
        __result = registrations[(int)AccessTools.Field(address.GetType(), "streetNumber").GetValue(address)];
        return false;
    }
    private static Func<int, object> makeAddress;
    private static bool AddressStub(object __instance, ref object __result)
    {
        __result = makeAddress((int)AccessTools.Field(__instance.GetType(), "StreetNumber").GetValue(__instance));
        return false;
    }
    private static bool FalseStub(ref bool __result) { __result = false; return false; }
    private static bool TodoStub(object itemInstance) { Note("todo " + Id(itemInstance)); return false; }
    private static bool NoDatabase(ref object __result) { __result = null; return false; }
    private static bool EventStub(string gameEvent) { Note("event " + gameEvent); return false; }

    private static void ForeignPrefix() { }
    private static IEnumerable<CodeInstruction> ForeignTranspiler(IEnumerable<CodeInstruction> source)
    {
        foreach (var i in source)
        {
            yield return i;
            if (i.opcode == OpCodes.Ldfld && i.operand is FieldInfo { Name: "itemInstances" }) yield return new CodeInstruction(OpCodes.Nop);
        }
    }

    // A filter that loses some of the items it should keep; the comparison has to notice.
    private static IEnumerable<CodeInstruction> LossyMatch(IEnumerable<CodeInstruction> source)
    {
        foreach (var i in source)
        {
            if (i.opcode == OpCodes.Ret)
            {
                yield return new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(i);
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ItemIndexChecks), nameof(Lose)));
            }
            yield return i;
        }
    }
    private static int Lose(int answer, object instance) => answer == 1 && Id(instance).EndsWith("7", StringComparison.Ordinal) ? 0 : answer;

    private static int RangeInt(int a, int b) { int v = random.Next(a, b); Note("range " + v); return v; }
    private static float RangeFloat(float a, float b) { float v = a + (float)random.NextDouble() * (b - a); Note("rangef " + v); return v; }
    private static IEnumerable<CodeInstruction> ManagedRandom(IEnumerable<CodeInstruction> source)
    {
        foreach (var i in source)
        {
            var copy = new CodeInstruction(i);
            if (copy.operand is MethodInfo m && m.DeclaringType?.FullName == "UnityEngine.Random" && m.Name == "Range")
                copy.operand = AccessTools.Method(typeof(ItemIndexChecks), m.ReturnType == typeof(int) ? nameof(RangeInt) : nameof(RangeFloat));
            yield return copy;
        }
    }

    private static string Id(object item) => item == null ? "null" : (string)AccessTools.Field(item.GetType(), "id").GetValue(item);

    internal static void Run(Assembly mod, Assembly game)
    {
        int checks = 0;
        void Check(bool ok, string label) { if (!ok) throw new Exception("FAIL " + label); checks++; Console.WriteLine("PASS " + label); }
        Type Game(string name) => game.GetType(name, true);
        Type Feature(string name) => mod.GetType("CityPerformance." + name, true);
        var items = Assembly.Load("BigAmbitions.Items");
        var plugins = Assembly.Load("HGPlugins");
        var engine = Assembly.Load("UnityEngine.CoreModule");
        var instanceType = items.GetType("BigAmbitions.Items.ItemInstance", true);
        var itemType = items.GetType("BigAmbitions.Items.Item", true);
        var cargoType = items.GetType("BigAmbitions.Items.CargoInstance", true);
        var addressType = items.GetTypes().Single(t => t.Name == "Address");
        var registrationType = Game("BuildingRegistration");
        var helper = Game("ItemHelper");
        var restock = Game("ReStockingHelper");
        var security = Game("Helpers.BusinessSecurityHelper");
        var building = Game("Helpers.BuildingHelper");
        var businessTypes = Game("Helpers.BusinessTypeHelper");
        var buildingTypes = game.GetTypes().Single(t => t.Name == "BuildingTypeHelper");
        var simulator = Game("Buildings.Retail.Simulation.RetailBusinessSimulator");
        var feature = Feature("BuildingItemIndex");
        var perf = Feature("PerformanceMod");

        // Same order as BuildingItemIndex.Targets.
        var scans = new Dictionary<string, MethodInfo>
        {
            ["assignable"] = AccessTools.DeclaredMethod(registrationType, "GetAssignableItems"),
            ["job-board"] = AccessTools.DeclaredMethod(Game("UI.Smartphone.Apps.MyEmployees.JobBoardCandidateGenerator"), "IsThereAJobBoard"),
            ["theft"] = AccessTools.DeclaredMethod(security, "SimulateTheft"),
            ["security"] = AccessTools.DeclaredMethod(security, "GetSecurityCamerasAndPanelsProtection"),
            ["fill"] = AccessTools.DeclaredMethod(helper, "FillUpShowcaseShelfOrPointOfSale"),
            ["stock-count"] = AccessTools.GetDeclaredMethods(building).Single(m => m.Name == "CountTotalResourcesInStock" &&
                m.GetParameters().Length == 5 && m.GetParameters()[0].ParameterType == addressType),
            ["restock-count"] = AccessTools.DeclaredMethod(restock, "CountAvailableStock"),
            ["restock-move"] = AccessTools.DeclaredMethod(restock, "MoveStockFromBuildingStorage"),
            ["stock-tasks"] = AccessTools.DeclaredMethod(simulator, "UpdateStockTasksFromFurniture"),
        };
        var names = scans.Keys.ToArray();
        var refill = AccessTools.DeclaredMethod(restock, "RefillSingleItemWithLimit");
        // The game's bodies, read before anything patches them.
        var originals = scans.ToDictionary(s => s.Key, s => PatchProcessor.GetOriginalInstructions(s.Value));

        // The stand-ins carry City Performance's own id, so its foreign-patch guards see an otherwise unpatched game.
        var fixture = new Harmony(((Harmony)AccessTools.Field(perf, "Harmony").GetValue(null)).Id);
        var foreign = new Harmony("itemindex.check.foreign");
        HarmonyMethod Stub(string name) => new(typeof(ItemIndexChecks), name);
        void Replace(MethodBase method, string stub) => fixture.Patch(method ?? throw new Exception("missing method for " + stub), prefix: Stub(stub));
        try
        {
            Replace(AccessTools.Method(perf, "Log"), nameof(CaptureLog));
            Replace(AccessTools.PropertyGetter(Feature("CityEntry"), "Ready"), nameof(ReadyStub));
            Replace(AccessTools.Method(engine.GetType("UnityEngine.Debug", true), "LogError", new[] { typeof(object) }), nameof(LogError));
            Replace(AccessTools.DeclaredMethod(security, "GetAmountOfCustomersThisHour"), nameof(CustomersStub));
            var businessData = AccessTools.DeclaredMethod(businessTypes, "GetData", new[] { typeof(string) });
            var buildingData = AccessTools.DeclaredMethod(buildingTypes, "GetData", new[] { typeof(string) });
            var sizeGetter = AccessTools.DeclaredMethod(game.GetTypes().Single(t => t.Name == "BuildingSizeHelper"), "GetData", new[] { registrationType });
            Replace(AccessTools.DeclaredMethod(plugins.GetType("BigAmbitions.Tags.TagRef", true), "GetDb"), nameof(NoDatabase)); // else Addressables
            Replace(businessData, nameof(BusinessTypeStub));
            Replace(buildingData, nameof(BuildingTypeStub));
            Replace(sizeGetter, nameof(SizeStub));
            makeAddress = number => Activator.CreateInstance(addressType, "fixture", number);
            Replace(AccessTools.PropertyGetter(registrationType, "Address"), nameof(AddressStub));
            Replace(AccessTools.DeclaredMethod(registrationType, "GetBuildingType"), nameof(TypeNameStub));
            Replace(AccessTools.DeclaredMethod(building, "GetBuildingRegistration", new[] { addressType }), nameof(RegistrationStub));
            Replace(AccessTools.DeclaredMethod(helper, "HasAnyMissingRequirements"), nameof(FalseStub));
            Replace(AccessTools.DeclaredMethod(helper, "UpdateStockTodoTasks"), nameof(TodoStub));
            Replace(AccessTools.DeclaredMethod(Game("GameEvent"), "Invoke", new[] { typeof(string) }), nameof(EventStub));
            fixture.Patch(scans["theft"], transpiler: Stub(nameof(ManagedRandom)));

            // Item definitions. Tag indexes are assigned here; the game reads them from its tag database.
            void Set(object target, string field, object value)
            {
                var f = AccessTools.Field(target.GetType(), field) ?? throw new MissingFieldException(target.GetType().FullName, field);
                f.SetValue(target, f.FieldType.IsEnum ? Enum.ToObject(f.FieldType, value) : value);
            }
            object Asset(Type type)
            {
                var asset = RuntimeHelpers.GetUninitializedObject(type);
                if (AccessTools.Field(type, "m_CachedPtr") != null) Set(asset, "m_CachedPtr", (IntPtr)1);
                return asset;
            }
            var tags = new Dictionary<string, int>();
            foreach (var f in plugins.GetType("BigAmbitions.Tags.TagRef+Itemtag", true).GetFields(BindingFlags.Static | BindingFlags.NonPublic)
                .Where(f => f.FieldType == typeof(int) && f.Name.EndsWith("index", StringComparison.Ordinal)))
            {
                f.SetValue(null, tags.Count);
                tags.Add(f.Name[1..^5], tags.Count);
            }
            var bitset = plugins.GetType("BigAmbitions.Tags.TagBitset", true);
            int generation = (int)AccessTools.PropertyGetter(plugins.GetType("BigAmbitions.Tags.TagDatabaseHelper", true), "Generation").Invoke(null, null);
            var definitions = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string), itemType));
            AccessTools.Field(items.GetType("BigAmbitions.Items.ItemsGetter", true), "ItemsDictionary").SetValue(null, definitions);
            void Define(string name, int type, bool assignable, params string[] with)
            {
                var item = Asset(itemType);
                Set(item, "itemName", name); Set(item, "type", type); Set(item, "assignable", assignable);
                Set(item, "suitableSkills", new[] { name.EndsWith("2", StringComparison.Ordinal) ? "other" : "cashier" });
                Set(item, "boxSize", 20); Set(item, "cargoCapacityMultiplier", 1f);
                var bits = Activator.CreateInstance(bitset);
                AccessTools.Method(bitset, "EnsureCapacityForTagCount").Invoke(bits, new object[] { tags.Count });
                foreach (var tag in with) AccessTools.Method(bitset, "Set").Invoke(bits, new object[] { tags[tag] });
                Set(item, "_bitset", bits); Set(item, "_dbGenerationSnapshot", generation);
                definitions.Add(name, item);
            }
            var products = Enumerable.Range(0, 12).Select(i => "product" + i).ToArray();
            foreach (var product in products) Define(product, 2, false);
            const int pointOfSale = 8, workstation = 0x10, storage = 0x20, showcase = 0x40, guard = 0x200;
            Define("till", pointOfSale, true); Define("till2", pointOfSale, true); Define("shelf", showcase, false);
            Define("desk", workstation, true); Define("desk2", workstation, true);
            Define("box", 1, false, "isstockcontainer", "discardcontainerwhenempty", "isbox"); Define("crate", 1, false, "isstockcontainer");
            Define("pallet", storage, false, "iswarehousestorage"); Define("board", 1, false, "isattractingcandidates");
            Define("panel", guard, false, "issecuritypanel"); Define("sign", guard, false, "issecuritysign"); Define("camera", guard, false, "issecuritycamera");
            for (int i = 0; i < 8; i++) Define("decor" + i, 1, false);

            businessType = Asset(businessData.ReturnType); Set(businessType, "employeePrimarySkills", new[] { "cashier" });
            buildingType = Asset(buildingData.ReturnType); Set(buildingType, "requiredBuildingSkills", new[] { "cleaner" });
            sizeData = Asset(sizeGetter.ReturnType); Set(sizeData, "numberOfEntrances", 2);
            var save = RuntimeHelpers.GetUninitializedObject(Game("GameInstance"));
            Set(save, "VehicleInstances", Activator.CreateInstance(AccessTools.Field(save.GetType(), "VehicleInstances").FieldType));
            AccessTools.Field(Game("SaveGameManager"), "_current").SetValue(null, save);
            var dayField = AccessTools.Field(save.GetType(), "Day");
            var theSimulator = RuntimeHelpers.GetUninitializedObject(simulator);

            var itemsField = AccessTools.Field(registrationType, "itemInstances");
            var nameField = AccessTools.Field(instanceType, "itemName");
            var cargoField = AccessTools.Field(instanceType, "cargoInstances");
            var amountField = AccessTools.Field(cargoType, "amount");
            var cargoName = AccessTools.Field(cargoType, "itemName");
            var place = AccessTools.DeclaredMethod(registrationType, "AddItemInstanceToBuilding");
            var remove = AccessTools.DeclaredMethod(registrationType, "RemoveItemInstanceFromBuilding");
            var addressOf = AccessTools.PropertyGetter(registrationType, "Address");
            int serial = 0;
            IDictionary Contents(object registration) => (IDictionary)itemsField.GetValue(registration);
            IList Cargo(object item) => (IList)cargoField.GetValue(item);
            object NewItem(System.Random r, string name)
            {
                var item = Activator.CreateInstance(instanceType, name);
                Set(item, "id", "i" + serial++);
                Set(item, "isSecured", r.Next(3) == 0);
                int amounts = name switch { "till" or "till2" or "shelf" or "box" => 1, "crate" or "pallet" => 3, _ => 0 };
                for (int i = 0; i < amounts; i++)
                {
                    var cargo = Activator.CreateInstance(cargoType);
                    cargoName.SetValue(cargo, products[r.Next(products.Length)]); amountField.SetValue(cargo, r.Next(0, 21)); Set(cargo, "pricePerUnit", 2f);
                    Cargo(item).Add(cargo);
                }
                return item;
            }
            // About the mix of a furnished shop: most items matter to none of the scans.
            string Pick(System.Random r) => r.Next(100) switch
            {
                < 60 => "decor" + r.Next(8), < 72 => "shelf", < 75 => "till", < 76 => "till2", < 78 => "desk", < 79 => "desk2",
                < 90 => "box", < 94 => "crate", < 97 => "pallet", 97 => "panel", 98 => "camera", _ => r.Next(3) == 0 ? "sign" : r.Next(3) == 0 ? "board" : "decor0"
            };
            void Place(object registration, object item) => place.Invoke(registration, new[] { item });
            object NewBuilding(System.Random r, int number, int size)
            {
                var registration = RuntimeHelpers.GetUninitializedObject(registrationType);
                Set(registration, "StreetName", "fixture"); Set(registration, "StreetNumber", number); Set(registration, "businessTypeName", "fixture");
                Set(registration, "securityLevelPercentage", 30f);
                itemsField.SetValue(registration, Activator.CreateInstance(itemsField.FieldType));
                registrations[number] = registration;
                for (int i = 0; i < size; i++) Place(registration, NewItem(r, Pick(r)));
                return registration;
            }
            object[] PickAll(object registration, params string[] wanted) => Contents(registration).Values.Cast<object>()
                .Where(i => i != null && wanted.Contains((string)nameField.GetValue(i))).ToArray();
            object Invoke(MethodInfo method, object self, params object[] arguments)
            {
                try { return method.Invoke(self, arguments); }
                catch (TargetInvocationException e) { Note("threw " + e.InnerException.GetType().Name); return null; }
            }
            void Snapshot(object registration)
            {
                foreach (DictionaryEntry pair in Contents(registration))
                {
                    transcript.Append(pair.Key).Append(':');
                    if (pair.Value != null) foreach (var c in Cargo(pair.Value)) transcript.Append(cargoName.GetValue(c)).Append('=').Append(amountField.GetValue(c)).Append(',');
                }
                Note("stolen " + AccessTools.Field(registrationType, "stolenItemsCost").GetValue(registration));
            }
            void Scan(string name, object registration, System.Random r)
            {
                switch (name)
                {
                    case "assignable":
                        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(instanceType));
                        Invoke(scans[name], registration, list);
                        if (!quiet) Note(name + " " + string.Join(",", list.Cast<object>().Select(Id)));
                        break;
                    case "job-board": Note(name + " " + Invoke(scans[name], null, registration)); break;
                    case "theft": Invoke(scans[name], null, registration); break;
                    case "security":
                        var arguments = new object[] { registration, 0f, 0f };
                        Invoke(scans[name], null, arguments);
                        Note(name + " " + arguments[1] + " " + arguments[2]);
                        break;
                    case "stock-count":
                        Note(name + " " + Invoke(scans[name], null, addressOf.Invoke(registration, null), products[r.Next(products.Length)], r.Next(2) == 0, r.Next(2) == 0, r.Next(2) == 0));
                        break;
                    case "restock-count": Note(name + " " + Invoke(scans[name], null, registration, products[r.Next(products.Length)])); break;
                    case "stock-tasks": Invoke(scans[name], theSimulator, registration); break;
                    case "fill":
                    case "restock-move":
                        var shelves = PickAll(registration, "shelf", "till");
                        if (shelves.Length > 0) Invoke(name == "fill" ? scans[name] : refill, null, shelves[r.Next(shelves.Length)]);
                        break;
                }
            }
            // One seeded playthrough: scans mixed with everything that changes a building's items, a day or its catalogue.
            string Play(int seed, int steps)
            {
                transcript.Clear(); registrations.Clear(); serial = 0; random = new System.Random(seed + 1);
                var r = new System.Random(seed);
                var sizes = new[] { 5, 15, 40, 200, 600 };
                var all = sizes.Select((size, n) => NewBuilding(r, n, size)).ToArray();
                dayField.SetValue(save, 1);
                void Several(object registration) { for (int i = 0; i < 6; i++) Scan(names[r.Next(names.Length)], registration, r); }
                for (int step = 0; step < steps; step++)
                {
                    var registration = all[r.Next(all.Length)];
                    var contents = Contents(registration);
                    object Any() => contents.Values.Cast<object>().ElementAt(r.Next(contents.Count));
                    int what = r.Next(100);
                    if (what < 80) Several(registration);
                    else if (what < 87) Place(registration, NewItem(r, Pick(r)));
                    else if (what < 93) { if (contents.Count > 0) remove.Invoke(registration, new[] { Any(), true }); }
                    else if (what < 96)
                    {
                        // Removed and added in one go: the count ends where it was.
                        if (contents.Count > 0) contents.Remove(Id(Any()));
                        Place(registration, NewItem(r, Pick(r)));
                    }
                    else if (what == 96) dayField.SetValue(save, (int)dayField.GetValue(save) + 1);
                    else if (what == 97)
                    {
                        // An item the game does not know (a removed mod): the game logs and throws where its walk reaches it.
                        var stranger = NewItem(r, "unknown-mod-item");
                        Place(registration, stranger); Several(registration); contents.Remove(Id(stranger));
                    }
                    else if (what == 98) { contents.Add("null" + step, null); Several(registration); contents.Remove("null" + step); }
                    else Snapshot(registration);
                }
                foreach (var registration in all) Snapshot(registration);
                return transcript.ToString();
            }

            object Index() => AccessTools.Field(feature, "index").GetValue(null);
            long Counter(string field) => (long)AccessTools.Field(Index().GetType(), field).GetValue(Index());
            bool Faulted() => (bool)AccessTools.Field(feature, "Faulted").GetValue(null);
            var startCity = AccessTools.Method(feature, "StartCity");
            void StartCity() => startCity.Invoke(null, null);

            int[] seeds = { 11, 12, 13, 14 };
            const int steps = 4000;
            var native = seeds.Select(s => Play(s, steps)).ToArray();
            Check(seeds.Select(s => Play(s, steps)).SequenceEqual(native), "the game's own pass repeats exactly from its seed (" + native.Sum(t => t.Length) + " characters of results)");
            foreach (var expected in new[] { "assignable i", "job-board True", "job-board False", "security ", "stock-count ", "restock-count ", "todo i", "range ", "rangef ", "event ", "LogError ", "threw " })
                Check(native.All(t => t.Contains(expected)), "the game's own pass reaches: " + expected.Trim());
            // Results that depend on the building's items, not the empty-building answer.
            foreach (var result in new[] { "security [1-9]", "security [0-9,.]+ [1-9]", "stock-count [1-9]", "restock-count [1-9]" })
                Check(native.All(t => System.Text.RegularExpressions.Regex.IsMatch(t, "\\n" + result)), "the game's own pass gives a non-empty answer: " + result);

            // A synthetic city sized like the large test save: 66 rented buildings, about 23,000 items.
            registrations.Clear();
            var cityRandom = new System.Random(5);
            var city = Enumerable.Range(0, 66).Select(n => NewBuilding(cityRandom, n, 348)).ToArray();
            double Hour(int hours)
            {
                quiet = true;
                for (int n = 0; n < city.Length; n++) registrations[n] = city[n];
                var clock = Stopwatch.StartNew();
                for (int h = 0; h < hours; h++)
                    foreach (var registration in city)
                    {
                        foreach (var name in new[] { "assignable", "job-board", "security", "stock-tasks" }) Scan(name, registration, null);
                        var address = addressOf.Invoke(registration, null);
                        foreach (var product in products) scans["stock-count"].Invoke(null, new[] { address, product, false, false, true });
                    }
                quiet = false;
                return clock.Elapsed.TotalMilliseconds / hours;
            }
            Hour(30);
            double before = Hour(30);

            AccessTools.Field(perf, "Verified").SetValue(null, true);
            AccessTools.Field(perf, "Loaded").SetValue(null, true);
            AccessTools.Method(feature, "Install").Invoke(null, null);
            Check(lines.Any(l => l.StartsWith("Active: building item index on 9 of 9 building scans", StringComparison.Ordinal)), "installs on all 9 building scans");

            var rewrite = AccessTools.Method(feature, "Rewrite");
            List<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> code, MethodBase method) =>
                ((IEnumerable<CodeInstruction>)rewrite.Invoke(null, new object[] { code, method })).ToList();
            bool IsValues(CodeInstruction i) => i.operand is MethodInfo { Name: "get_Values" };
            foreach (var scan in scans)
            {
                var source = originals[scan.Key];
                var changed = Rewrite(source, scan.Value);
                var added = Enumerable.Range(0, changed.Count).Where(i => changed[i].operand is MethodInfo m && m.DeclaringType == feature).ToArray();
                Check(added.Length == (scan.Key == "theft" ? 2 : 1) && added.All(i => IsValues(changed[i + 1])), scan.Key + ": the dictionary swap sits straight before .Values");
                var kept = new List<CodeInstruction>(changed);
                foreach (int at in added.Reverse()) kept.RemoveRange(at - 2, 3);
                Check(kept.Count == source.Count && Enumerable.Range(0, source.Count).All(i => kept[i].opcode == source[i].opcode && Equals(kept[i].operand, source[i].operand) &&
                    kept[i].labels.SequenceEqual(source[i].labels) && kept[i].blocks.SequenceEqual(source[i].blocks)), scan.Key + ": every game instruction, label and exception block stays");
                bool refused = false;
                try { Rewrite(source.Where(i => !IsValues(i)), scan.Value); }
                catch (TargetInvocationException e) { refused = e.InnerException is InvalidOperationException; }
                Check(refused, scan.Key + ": a body that walks the items another way refuses");
            }

            var indexed = seeds.Select(s => { StartCity(); return Play(s, steps); }).ToArray();
            Check(Counter("Hits") > 1000 && Counter("Builds") > 100 && Counter("Unknowns") > 0 && !Faulted(),
                $"the indexed pass is served from the index (hits={Counter("Hits")}, builds={Counter("Builds")}, native passes={Counter("Passes")}, unknown-item fallbacks={Counter("Unknowns")})");
            for (int i = 0; i < seeds.Length; i++)
                Check(indexed[i] == native[i], "seed " + seeds[i] + ": results, stock changes, Random draws, logs and exceptions match the game over " + steps + " steps");

            // Each scan must be served by the index on its own, or a dead hook would pass the comparison.
            foreach (var scan in names)
            {
                registrations.Clear(); StartCity();
                var registration = NewBuilding(new System.Random(3), 0, 400);
                // Plenty in every container, so repeated restocking leaves the item list unchanged.
                foreach (var container in PickAll(registration, "box", "crate")) foreach (var c in Cargo(container)) amountField.SetValue(c, 1000000);
                random = new System.Random(1);
                long hits = Counter("Hits");
                for (int i = 0; i < 5; i++)
                {
                    var shelves = PickAll(registration, "shelf", "till");
                    foreach (var shelf in shelves) foreach (var c in Cargo(shelf)) amountField.SetValue(c, 5);
                    if (scan == "restock-move")
                    {
                        // Private, and reached in the game only after a count; call it alone to see its own hook.
                        var shelf = shelves[0];
                        scans[scan].Invoke(null, new object[] { registration, shelf, cargoName.GetValue(Cargo(shelf)[0]), 1 });
                    }
                    else Scan(scan, registration, new System.Random(1));
                }
                Check(Counter("Hits") > hits, scan + ": repeated scans of an unchanged building are served from the index");
            }

            var match = AccessTools.Method(feature, "Match");
            var lossy = AccessTools.Method(typeof(ItemIndexChecks), nameof(LossyMatch));
            fixture.Patch(match, transpiler: new HarmonyMethod(lossy));
            StartCity();
            Check(Play(seeds[0], steps) != native[0], "control: a filter that loses items is caught by the comparison");
            fixture.Unpatch(match, lossy);

            // Paths that must hand back the building's own dictionary.
            registrations.Clear();
            var own = Contents(NewBuilding(new System.Random(9), 0, 300));
            var sourceMethod = AccessTools.Method(feature, "Source");
            object Source() { object result = null; for (int i = 0; i < 3; i++) result = sourceMethod.Invoke(null, new object[] { own, 3, 0 }); return result; }
            StartCity();
            Check(!ReferenceEquals(Source(), own), "control: a repeated request returns the filtered list");
            object worker = null;
            var thread = new Thread(() => worker = Source()); thread.Start(); thread.Join();
            Check(ReferenceEquals(worker, own), "a worker thread gets the building's own items");
            var setEnabled = AccessTools.Method(feature, "SetEnabled");
            setEnabled.Invoke(null, new object[] { false });
            Check(ReferenceEquals(Source(), own), "option off: the building's own items");
            setEnabled.Invoke(null, new object[] { true });
            Check(!ReferenceEquals(Source(), own), "option back on: filtered again without a restart");
            var multiplayer = AccessTools.Field(Feature("MidnightCleanup"), "multiplayer");
            multiplayer.SetValue(null, true);
            Check(ReferenceEquals(Source(), own), "multiplayer: the building's own items");
            multiplayer.SetValue(null, false);

            StartCity();
            Hour(30);
            double after = Hour(30);
            Console.WriteLine($"INFO synthetic city, 66 buildings and {city.Sum(c => Contents(c).Count)} items, one hour of these scans on .NET (not Unity Mono, not an in-game measurement): native {before:F2} ms, indexed {after:F2} ms");

            // Another mod's patch turns off only the scan it touches, and City Performance never breaks that mod's patch.
            var targets = (Array)AccessTools.Field(feature, "targets").GetValue(null);
            bool Active(string name) { var t = targets.GetValue(Array.IndexOf(names, name)); return (bool)AccessTools.Field(t.GetType(), "Active").GetValue(t); }
            foreign.Patch(scans["restock-count"], prefix: Stub(nameof(ForeignPrefix)));
            StartCity();
            Check(!Active("restock-count") && names.Where(n => n != "restock-count").All(Active), "a foreign prefix turns off only the scan it is on");
            foreign.UnpatchAll(foreign.Id);
            StartCity();
            Check(names.All(Active), "that scan comes back at the next city start once the patch is gone");
            lines.Clear();
            foreign.Patch(scans["job-board"], transpiler: new HarmonyMethod(typeof(ItemIndexChecks), nameof(ForeignTranspiler)) { priority = Priority.First });
            Check(lines.Any(l => l.Contains("IsThereAJobBoard stays native")), "a foreign transpiler that moves the anchor still applies and leaves the scan native");
            StartCity();
            Check(Play(seeds[1], steps) == native[1], "results still match the game beside that foreign transpiler");
            Check(!Faulted(), "no check faulted the feature");
            Console.WriteLine($"ALL {checks} ITEM INDEX CHECKS PASSED (offline, .NET; Unity Mono behavior and any in-game gain need a rig run)");
        }
        finally
        {
            foreign.UnpatchAll(foreign.Id); fixture.UnpatchAll(fixture.Id);
            AccessTools.Field(perf, "Verified").SetValue(null, false);
        }
    }
}
