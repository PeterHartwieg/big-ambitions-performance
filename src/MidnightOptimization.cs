using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using BigAmbitions.DayNightCycle;
using BigAmbitions.Items;
using BigAmbitions.Tags;
using Buildings.BuildingTypes.Shared.Dirtiness;
using Buildings.Office.Headquarters;
using Controllers;
using Entities;
using Extensions;
using HarmonyLib;
using Helpers;
using Player.FoodDeliveryJob;
using UI;
using UI.Topbar;
using UnityEngine;

namespace CityPerformance
{
    // Eliminates O(B*T) midnight financial summaries, repeated Topbar money-UI animations during wages,
    // repeated Addressable logo checks in AdManager.RunDaily, O(Items*Buildings) factory export scans,
    // LINQ/ValueTuple churn in BusinessHelper.CreateDailyOrderHistory, O(N log N) demand lookups in
    // CompetitionHelper.GetItemsOrderedByDemand, per-plan full-city rival scans in PricingManagerHelper,
    // no-op hourly FoodDeliveryJob presentation refreshes, and redundant BuildingCleanliness/indoor dirt scans.
    internal static class MidnightOptimization
    {
        internal static volatile bool Enabled = true, Faulted;
        private static bool installed;
        private static bool financialEnabled, moneyUiEnabled, adLogoEnabled, marketEnabled;
        private static bool orderHistoryEnabled, competitionEnabled, pricingEnabled, foodDeliveryEnabled, cleanlinessEnabled;
        private static MethodInfo mCreateSummary, mCreateBizStatement, mPayWages, mBizRunDaily;
        private static MethodInfo mTopbarAddTx, mReduceTxQueue;
        private static MethodInfo mAdHasLogoKey;
        private static MethodInfo mUpdateMarketDemands, mGetMarketEntry, mCalcDemand, mGetWeeklyExport;
        private static MethodInfo mGetBizSales, mGetBizPurchases;
        private static MethodInfo mCreateDailyOrderHistory;
        private static MethodInfo mGetItemsOrderedByDemand;
        private static FieldInfo fSortedMarketEntries, fSortedDemandedItems;
        private static MethodInfo mPricingRunHourly, mBuildLowestRivalPrices;
        private static MethodInfo mFoodDeliveryRunHourly, mRefreshOfferPresentation;
        private static MethodInfo mGetCleanliness, mSimulateCleaning, mApplyDirt, mSetDirtiness, mSetRandomDirtiness;
        private static MethodInfo mCleanlinessRunHourly, mUpdateIndoorDirtiness;
        private static FieldInfo fCleanlinessRegistration;

        private static readonly MoneyBatchScope moneyBatch = new MoneyBatchScope();
        private static readonly BusinessExpenseIndex<Address> expenseIndex = new BusinessExpenseIndex<Address>();
        private static bool expenseIndexActive;
        private static int expenseIndexDay = -1;

        private static readonly Dictionary<string, bool> adLogoCache = new Dictionary<string, bool>(StringComparer.Ordinal);
        private static readonly MarketDemandIndex marketIndex = new MarketDemandIndex();
        private static readonly Dictionary<string, ProductMarketEntry> marketEntryMap = new Dictionary<string, ProductMarketEntry>(StringComparer.Ordinal);
        private static bool marketIndexActive;
        private static GameInstance marketIndexGame;
        private static bool flushingMoneyBatch;

        private static readonly OrderHistoryAccumulator orderHistoryAcc = new OrderHistoryAccumulator();
        private static readonly DemandRanker<ProductMarketEntry> demandRanker = new DemandRanker<ProductMarketEntry>();
        private static readonly Dictionary<string, Dictionary<string, float>> rivalPricesByNeighborhood = new Dictionary<string, Dictionary<string, float>>(StringComparer.Ordinal);
        private static bool pricingBatchActive;
        private static bool inFoodDeliveryHourly;
        private static readonly List<FoodDeliveryOffer> foodOfferSnapshot = new List<FoodDeliveryOffer>(16);
        private static readonly ConditionalWeakTable<BuildingRegistration, CleanlinessCacheEntry> cleanlinessCache = new ConditionalWeakTable<BuildingRegistration, CleanlinessCacheEntry>();
        private static bool inCleanlinessHourly;

        private static long adCacheHits, financialIndexed, marketBatches, topbarBatchesCoalesced;
        private static long orderHistoriesFast, competitionSortsFast, pricingScansShared, foodRefreshesSkipped, cleanlinessCacheHits, indoorDirtSkips;

        internal static void Install()
        {
            installed = false;
            Faulted = false;
            financialEnabled = moneyUiEnabled = adLogoEnabled = marketEnabled = false;
            orderHistoryEnabled = competitionEnabled = pricingEnabled = foodDeliveryEnabled = cleanlinessEnabled = false;
            try
            {
                if (!PerformanceMod.Verified)
                {
                    PerformanceMod.Log("Not active: midnight optimization (game version gate off).");
                    return;
                }
                mCreateSummary = AccessTools.DeclaredMethod(typeof(FinancialSummaryHelper), "CreateFinancialSummary", new[] { typeof(int) });
                mCreateBizStatement = AccessTools.DeclaredMethod(typeof(FinancialSummaryHelper), "CreateBusinessIncomeStatement", new[] { typeof(BuildingRegistration), typeof(int) });
                mGetBizSales = AccessTools.DeclaredMethod(typeof(FinancialSummaryHelper), "GetBusinessSales", new[] { typeof(OrderHistoryEntry) });
                mGetBizPurchases = AccessTools.DeclaredMethod(typeof(FinancialSummaryHelper), "GetBusinessResourcePurchases", new[] { typeof(OrderHistoryEntry) });
                mPayWages = AccessTools.DeclaredMethod(typeof(EmployeeHelper), "PayDailyWages", Type.EmptyTypes);
                mBizRunDaily = AccessTools.DeclaredMethod(typeof(BusinessHelper), "RunDaily", Type.EmptyTypes);
                mTopbarAddTx = AccessTools.DeclaredMethod(typeof(Topbar), "AddMoneyTransaction", new[] { typeof(float) });
                mReduceTxQueue = AccessTools.DeclaredMethod(typeof(GameManager), "ReduceTransactionQueue", Type.EmptyTypes);
                mAdHasLogoKey = AccessTools.DeclaredMethod(typeof(AdManager), "HasLogoKey", new[] { typeof(string) });
                mUpdateMarketDemands = AccessTools.DeclaredMethod(typeof(ProductMarketHelper), "UpdateMarketDemands", new[] { typeof(GameInstance) });
                mGetMarketEntry = AccessTools.DeclaredMethod(typeof(ProductMarketHelper), "GetProductMarketEntry", new[] { typeof(string), typeof(GameInstance) });
                mCalcDemand = AccessTools.DeclaredMethod(typeof(ProductMarketHelper), "CalculateDemand", new[] { typeof(GameInstance), typeof(Item), typeof(string), typeof(int) });
                mGetWeeklyExport = AccessTools.DeclaredMethod(typeof(ProductMarketHelper), "GetAmountExportedThisWeek", new[] { typeof(string) });

                mCreateDailyOrderHistory = AccessTools.DeclaredMethod(typeof(BusinessHelper), "CreateDailyOrderHistory", new[] { typeof(BuildingRegistration) });
                mGetItemsOrderedByDemand = AccessTools.DeclaredMethod(typeof(CompetitionHelper), "GetItemsOrderedByDemand", new[] { typeof(string) });
                fSortedMarketEntries = AccessTools.Field(typeof(CompetitionHelper), "SortedMarketEntries");
                fSortedDemandedItems = AccessTools.Field(typeof(CompetitionHelper), "SortedDemandedItems");
                mPricingRunHourly = AccessTools.DeclaredMethod(typeof(PricingManagerHelper), "RunHourly", Type.EmptyTypes);
                mBuildLowestRivalPrices = AccessTools.DeclaredMethod(typeof(PricingManagerPlan), "BuildLowestRivalPrices", Type.EmptyTypes);
                mFoodDeliveryRunHourly = AccessTools.DeclaredMethod(typeof(FoodDeliveryJobHelper), "RunHourly", Type.EmptyTypes);
                mRefreshOfferPresentation = AccessTools.DeclaredMethod(typeof(FoodDeliveryJobHelper), "RefreshOfferPresentation", Type.EmptyTypes);
                mGetCleanliness = AccessTools.DeclaredMethod(typeof(BuildingCleanliness), "GetCleanliness", Type.EmptyTypes);
                mSimulateCleaning = AccessTools.DeclaredMethod(typeof(BuildingCleanliness), "SimulateCleaning", Type.EmptyTypes);
                mApplyDirt = AccessTools.DeclaredMethod(typeof(BuildingCleanliness), "ApplyDirt", new[] { typeof(ItemInstance), typeof(int) });
                mSetDirtiness = AccessTools.DeclaredMethod(typeof(BuildingCleanliness), "SetDirtiness", new[] { typeof(int), typeof(float) });
                mSetRandomDirtiness = AccessTools.DeclaredMethod(typeof(BuildingCleanliness), "SetRandomDirtiness", new[] { typeof(int), typeof(float) });
                mCleanlinessRunHourly = AccessTools.DeclaredMethod(typeof(BuildingCleanlinessHelper), "RunHourly", Type.EmptyTypes);
                mUpdateIndoorDirtiness = AccessTools.DeclaredMethod(typeof(BuildingManager), "UpdateDirtinessInCurrentBuilding", Type.EmptyTypes);
                fCleanlinessRegistration = AccessTools.Field(typeof(BuildingCleanliness), "_registration");

                var allMethods = new[] { mCreateSummary, mCreateBizStatement, mGetBizSales, mGetBizPurchases, mPayWages, mBizRunDaily,
                    mTopbarAddTx, mReduceTxQueue, mAdHasLogoKey,
                    mUpdateMarketDemands, mGetMarketEntry, mCalcDemand, mGetWeeklyExport };
                if (allMethods.Any(m => m == null))
                {
                    PerformanceMod.Log("Not active: midnight optimization (game method signatures changed).");
                    return;
                }
                // Each group is judged on its own methods; an accepted owner (ForeignPatchCatalog) does not block it.
                RevalidateConflicts(false);
                if (!financialEnabled && !moneyUiEnabled && !adLogoEnabled && !marketEnabled &&
                    !orderHistoryEnabled && !competitionEnabled && !pricingEnabled && !foodDeliveryEnabled && !cleanlinessEnabled)
                {
                    PerformanceMod.Log("Not active: midnight optimization (conflicting patch on every group).");
                    return;
                }

                // Financial summary O(B + T)
                PerformanceMod.Harmony.Patch(mCreateSummary,
                    prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(CreateSummaryPrefix)),
                    finalizer: new HarmonyMethod(typeof(MidnightOptimization), nameof(CreateSummaryFinalizer)));
                PerformanceMod.Harmony.Patch(mCreateBizStatement,
                    prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(CreateBizStatementPrefix)));

                // Coalesced midnight Topbar UI delta animations (gameplay money events and audio remain native)
                PerformanceMod.Harmony.Patch(mPayWages,
                    prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(EnterMoneyBatch)),
                    finalizer: new HarmonyMethod(typeof(MidnightOptimization), nameof(ExitMoneyBatch)));
                PerformanceMod.Harmony.Patch(mBizRunDaily,
                    prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(EnterMoneyBatch)),
                    finalizer: new HarmonyMethod(typeof(MidnightOptimization), nameof(ExitMoneyBatch)));
                PerformanceMod.Harmony.Patch(mTopbarAddTx,
                    prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(TopbarAddTxPrefix)));
                PerformanceMod.Harmony.Patch(mReduceTxQueue,
                    prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(ReduceTxQueuePrefix)));

                // AdManager logo key cache
                PerformanceMod.Harmony.Patch(mAdHasLogoKey,
                    prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(AdHasLogoKeyPrefix)));

                // ProductMarketHelper single-pass demand/export index
                PerformanceMod.Harmony.Patch(mUpdateMarketDemands,
                    prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(UpdateMarketDemandsPrefix)),
                    finalizer: new HarmonyMethod(typeof(MidnightOptimization), nameof(UpdateMarketDemandsFinalizer)));
                PerformanceMod.Harmony.Patch(mGetMarketEntry,
                    prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(GetMarketEntryPrefix)));
                PerformanceMod.Harmony.Patch(mCalcDemand,
                    prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(CalcDemandPrefix)));
                PerformanceMod.Harmony.Patch(mGetWeeklyExport,
                    prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(GetWeeklyExportPrefix)));

                // Allocation-free O(N) BusinessHelper.CreateDailyOrderHistory
                if (mCreateDailyOrderHistory != null)
                {
                    PerformanceMod.Harmony.Patch(mCreateDailyOrderHistory,
                        prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(CreateDailyOrderHistoryPrefix)));
                }

                // Precomputed demand sort in CompetitionHelper.GetItemsOrderedByDemand
                if (mGetItemsOrderedByDemand != null && fSortedMarketEntries != null && fSortedDemandedItems != null)
                {
                    PerformanceMod.Harmony.Patch(mGetItemsOrderedByDemand,
                        prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(GetItemsOrderedByDemandPrefix)));
                }

                // Shared per-hour rival price scan across PricingManagerPlans
                if (mPricingRunHourly != null && mBuildLowestRivalPrices != null)
                {
                    PerformanceMod.Harmony.Patch(mPricingRunHourly,
                        prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(PricingRunHourlyPrefix)),
                        finalizer: new HarmonyMethod(typeof(MidnightOptimization), nameof(PricingRunHourlyFinalizer)));
                    PerformanceMod.Harmony.Patch(mBuildLowestRivalPrices,
                        prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(BuildLowestRivalPricesPrefix)));
                }

                // Skip no-op hourly FoodDeliveryJobHelper presentation refresh when offers did not change
                if (mFoodDeliveryRunHourly != null && mRefreshOfferPresentation != null)
                {
                    PerformanceMod.Harmony.Patch(mFoodDeliveryRunHourly,
                        prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(FoodDeliveryRunHourlyPrefix)),
                        finalizer: new HarmonyMethod(typeof(MidnightOptimization), nameof(FoodDeliveryRunHourlyFinalizer)));
                    PerformanceMod.Harmony.Patch(mRefreshOfferPresentation,
                        prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(RefreshOfferPresentationPrefix)));
                }

                // Cleanliness cache + clean-building simulation skip + unchanged indoor visual skip
                if (mGetCleanliness != null && mSimulateCleaning != null && mApplyDirt != null &&
                    mSetDirtiness != null && mSetRandomDirtiness != null && mCleanlinessRunHourly != null &&
                    mUpdateIndoorDirtiness != null && fCleanlinessRegistration != null)
                {
                    PerformanceMod.Harmony.Patch(mGetCleanliness,
                        prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(GetCleanlinessPrefix)));
                    PerformanceMod.Harmony.Patch(mSimulateCleaning,
                        prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(SimulateCleaningPrefix)),
                        finalizer: new HarmonyMethod(typeof(MidnightOptimization), nameof(CleanlinessMutatedFinalizer)));
                    var mutFin = new HarmonyMethod(typeof(MidnightOptimization), nameof(CleanlinessMutatedFinalizer));
                    PerformanceMod.Harmony.Patch(mApplyDirt, finalizer: mutFin);
                    PerformanceMod.Harmony.Patch(mSetDirtiness, finalizer: mutFin);
                    PerformanceMod.Harmony.Patch(mSetRandomDirtiness, finalizer: mutFin);
                    PerformanceMod.Harmony.Patch(mCleanlinessRunHourly,
                        prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(CleanlinessRunHourlyPrefix)),
                        finalizer: new HarmonyMethod(typeof(MidnightOptimization), nameof(CleanlinessRunHourlyFinalizer)));
                    PerformanceMod.Harmony.Patch(mUpdateIndoorDirtiness,
                        prefix: new HarmonyMethod(typeof(MidnightOptimization), nameof(UpdateIndoorDirtinessPrefix)));
                }

                installed = true;
                PerformanceMod.Log("Active: midnight & hourly tick optimizations (O(B+T) financial, batched Topbar, AdManager logo cache, indexed market demand, O(N) order history, precomputed competition sort, shared rival pricing, food-delivery skip, cleanliness cache); defaults on" +
                    "; groups financial=" + financialEnabled + " moneyUi=" + moneyUiEnabled + " adLogo=" + adLogoEnabled + " market=" + marketEnabled +
                    " orderHistory=" + orderHistoryEnabled + " competition=" + competitionEnabled + " pricing=" + pricingEnabled +
                    " foodDelivery=" + foodDeliveryEnabled + " cleanliness=" + cleanlinessEnabled + ".");
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Not active: midnight optimization: " + e.Message);
            }
        }

        private static bool Group(string guard, params MethodInfo[] methods) =>
            methods.All(m => m != null) && !ForeignPatches.Conflict(guard, guard.Replace('.', ' '), methods);

        private static void RevalidateConflicts(bool requireInstalled = true)
        {
            if (requireInstalled && !installed) return;
            financialEnabled = Group(ForeignPatchCatalog.MidnightFinancial, mCreateSummary, mCreateBizStatement);
            moneyUiEnabled = Group(ForeignPatchCatalog.MidnightMoneyUi, mPayWages, mBizRunDaily, mTopbarAddTx, mReduceTxQueue);
            adLogoEnabled = Group(ForeignPatchCatalog.MidnightAdLogo, mAdHasLogoKey);
            marketEnabled = Group(ForeignPatchCatalog.MidnightMarket, mUpdateMarketDemands, mGetMarketEntry, mCalcDemand, mGetWeeklyExport);
            orderHistoryEnabled = Group(ForeignPatchCatalog.MidnightOrderHistory, mCreateDailyOrderHistory);
            competitionEnabled = fSortedMarketEntries != null && fSortedDemandedItems != null && Group(ForeignPatchCatalog.MidnightCompetition, mGetItemsOrderedByDemand);
            pricingEnabled = Group(ForeignPatchCatalog.HourlyPricing, mPricingRunHourly, mBuildLowestRivalPrices);
            foodDeliveryEnabled = Group(ForeignPatchCatalog.HourlyFoodDelivery, mFoodDeliveryRunHourly, mRefreshOfferPresentation);
            cleanlinessEnabled = fCleanlinessRegistration != null && Group(ForeignPatchCatalog.HourlyCleanliness,
                mGetCleanliness, mSimulateCleaning, mApplyDirt, mSetDirtiness, mSetRandomDirtiness, mCleanlinessRunHourly, mUpdateIndoorDirtiness);
            if (requireInstalled && (!financialEnabled || !moneyUiEnabled || !adLogoEnabled || !marketEnabled ||
                !orderHistoryEnabled || !competitionEnabled || !pricingEnabled || !foodDeliveryEnabled || !cleanlinessEnabled))
                PerformanceMod.Log("Midnight/hourly optimization late-mod guard: financial=" + financialEnabled +
                    " moneyUi=" + moneyUiEnabled + " adLogo=" + adLogoEnabled + " market=" + marketEnabled +
                    " orderHistory=" + orderHistoryEnabled + " competition=" + competitionEnabled + " pricing=" + pricingEnabled +
                    " foodDelivery=" + foodDeliveryEnabled + " cleanliness=" + cleanlinessEnabled + " (the Foreign patch lines above name the owners).");
        }

        private static bool Active => installed && Enabled && !Faulted && PerformanceMod.Loaded && CityEntry.Ready;

        // --- 1. FinancialSummaryHelper O(B + T) ---
        private static void CreateSummaryPrefix(int dayNumber)
        {
            expenseIndexActive = false;
            if (!Active || !financialEnabled) return;
            try
            {
                var game = SaveGameManager.Current;
                if (game?.Transactions == null) return;
                expenseIndex.Clear();
                foreach (var tx in game.Transactions)
                {
                    if (tx == null || tx.timestamp == null || tx.timestamp.Day != dayNumber || tx.address == null) continue;
                    var cats = tx.transactionCategories;
                    if (cats == null || cats.Count == 0) continue;
                    bool sal = false, rent = false, mkt = false, lic = false;
                    for (int i = 0; i < cats.Count; i++)
                    {
                        string c = cats[i];
                        if (c == "ba:transactioncategory_salaryexpenses") sal = true;
                        else if (c == "ba:transactioncategory_rent") rent = true;
                        else if (c == "ba:transactioncategory_marketing") mkt = true;
                        else if (c == "ba:transactioncategory_licensingfees") lic = true;
                    }
                    expenseIndex.Add(tx.address, tx.amount, sal, rent, mkt, lic);
                }
                expenseIndexDay = dayNumber;
                expenseIndexActive = true;
            }
            catch (Exception e)
            {
                Faulted = true;
                expenseIndexActive = false;
                PerformanceMod.Log("Financial summary index disabled: " + e.Message);
            }
        }

        private static Exception CreateSummaryFinalizer(Exception __exception)
        {
            expenseIndexActive = false;
            expenseIndex.Clear();
            return __exception;
        }

        private static bool CreateBizStatementPrefix(BuildingRegistration registration, int dayNumber, ref FinancialSummary.BusinessIncomeStatement __result)
        {
            if (!Active || !expenseIndexActive || dayNumber != expenseIndexDay || registration == null) return true;
            try
            {
                OrderHistoryEntry orderHistoryEntry = null;
                var history = registration.orderHistory;
                for (int i = 0; i < history.Count; i++)
                {
                    if (history[i].dayNumber == dayNumber) { orderHistoryEntry = history[i]; break; }
                }
                Address address = registration.Address;
                var totals = expenseIndex.Get(address);
                var statement = new FinancialSummary.BusinessIncomeStatement
                {
                    Address = address,
                    Resources = new List<FinancialSummary.BusinessIncomeStatement.TransactionGroupEntry>(),
                    Sales = new List<FinancialSummary.BusinessIncomeStatement.TransactionGroupEntry>(),
                    SalaryExpenses = Mathf.Abs(totals.Salary),
                    RentExpenses = Mathf.Abs(totals.Rent),
                    MarketingExpenses = Mathf.Abs(totals.Marketing),
                    LicensingFees = Mathf.Abs(totals.Licensing),
                    Theft = registration.stolenItemsCost
                };
                float totalResources = 0f, totalSales = 0f;
                if (orderHistoryEntry != null)
                {
                    var purchases = (IEnumerable<FinancialSummary.BusinessIncomeStatement.TransactionGroupEntry>)mGetBizPurchases.Invoke(null, new object[] { orderHistoryEntry });
                    foreach (var p in purchases) { statement.Resources.Add(p); totalResources += p.Amount; }
                    var sales = (IEnumerable<FinancialSummary.BusinessIncomeStatement.TransactionGroupEntry>)mGetBizSales.Invoke(null, new object[] { orderHistoryEntry });
                    foreach (var s in sales) { statement.Sales.Add(s); totalSales += s.Amount; }
                }
                registration.stolenItemsCost = 0f;
                statement.TotalOngoing = statement.SalaryExpenses + statement.RentExpenses + statement.MarketingExpenses + statement.LicensingFees + statement.Theft;
                statement.TotalResources = totalResources;
                statement.TotalSales = totalSales;
                statement.TotalProfit = statement.TotalSales - statement.TotalResources - statement.TotalOngoing;
                financialIndexed++;
                __result = statement;
                return false;
            }
            catch (Exception e)
            {
                Faulted = true;
                expenseIndexActive = false;
                PerformanceMod.Log("Business income statement index disabled: " + e.Message);
                return true;
            }
        }

        // --- 2. Batched Midnight Topbar UI Animations ---
        private static void EnterMoneyBatch()
        {
            if (Active && moneyUiEnabled) moneyBatch.Enter();
        }

        private static Exception ExitMoneyBatch(Exception __exception)
        {
            if (moneyBatch.Exit(out float pos, out float neg, out _))
            {
                flushingMoneyBatch = true;
                try
                {
                    var topbar = InstanceBehavior<UIs>.Instance?.topBar;
                    if (topbar != null)
                    {
                        if (pos != 0f) topbar.AddMoneyTransaction(pos);
                        if (neg != 0f) topbar.AddMoneyTransaction(neg);
                    }
                }
                finally { flushingMoneyBatch = false; }
            }
            return __exception;
        }

        private static bool TopbarAddTxPrefix(float amount)
        {
            if (flushingMoneyBatch || !moneyBatch.Active) return true;
            if (moneyBatch.RecordTopbarDelta(amount))
            {
                topbarBatchesCoalesced++;
                return false;
            }
            return true;
        }

        private static bool ReduceTxQueuePrefix()
        {
            if (!Active || !moneyUiEnabled) return true;
            var tx = SaveGameManager.Current?.Transactions;
            if (tx == null) return true;
            int cutoff = SaveGameManager.Current.Day - 6;
            while (tx.Count > 1000 && tx.Peek().timestamp.Day < cutoff) tx.Dequeue();
            return false;
        }

        // --- 3. AdManager.HasLogoKey Memoization ---
        private static bool AdHasLogoKeyPrefix(string logoPath, ref bool __result)
        {
            if (!Active || !adLogoEnabled || string.IsNullOrEmpty(logoPath)) return true;
            if (adLogoCache.TryGetValue(logoPath, out bool cached))
            {
                adCacheHits++;
                __result = cached;
                return false;
            }
            bool exists = AddressableChecksHelper.IsValidAddressableKey(logoPath + ".jpg") ||
                          AddressableChecksHelper.IsValidAddressableKey(logoPath + ".png");
            adLogoCache[logoPath] = exists;
            __result = exists;
            return false;
        }

        // --- 4. ProductMarketHelper.UpdateMarketDemands Indexing ---
        private static void UpdateMarketDemandsPrefix(GameInstance gameInstance)
        {
            marketIndexActive = false;
            if (!Active || !marketEnabled) return;
            try
            {
                var game = gameInstance ?? SaveGameManager.Current;
                if (game == null) return;
                marketIndex.Clear();
                marketEntryMap.Clear();

                if (game.productMarketEntries != null)
                {
                    for (int i = 0; i < game.productMarketEntries.Count; i++)
                    {
                        var e = game.productMarketEntries[i];
                        if (e != null && e.itemName != null && !marketEntryMap.ContainsKey(e.itemName))
                            marketEntryMap.Add(e.itemName, e);
                    }
                }
                if (game.marketEvents != null)
                {
                    for (int i = 0; i < game.marketEvents.Count; i++)
                    {
                        var ev = game.marketEvents[i];
                        if (ev != null && ev.IsActive)
                            marketIndex.AddActiveMarketEvent(ev.itemName, ev.neighbourhood, ev.demandImpact);
                    }
                }
                int dayOffset = (int)(TimeHelper.GetDayOfWeek(TimeHelper.CurrentDay) - 1 + 7) % 7;
                int weekStart = TimeHelper.CurrentDay - dayOffset;
                if (game.BuildingRegistrations != null)
                {
                    for (int i = 0; i < game.BuildingRegistrations.Count; i++)
                    {
                        var reg = game.BuildingRegistrations[i];
                        if (reg == null || reg.businessTypeName != "ba:businesstype_factory") continue;
                        if (reg.factoryExports != null)
                            for (int j = 0; j < reg.factoryExports.Count; j++)
                                marketIndex.AddWeeklyExport(reg.factoryExports[j].itemName, reg.factoryExports[j].amount);
                        if (reg.orderHistory != null)
                            for (int j = 0; j < reg.orderHistory.Count; j++)
                            {
                                var h = reg.orderHistory[j];
                                if (h.dayNumber < weekStart || h.itemSales == null) continue;
                                for (int k = 0; k < h.itemSales.Count; k++)
                                    marketIndex.AddWeeklyExport(h.itemSales[k].itemName, h.itemSales[k].amountSold);
                            }
                    }
                }
                marketIndexGame = game;
                marketIndexActive = true;
                marketBatches++;
            }
            catch (Exception e)
            {
                Faulted = true;
                marketIndexActive = false;
                PerformanceMod.Log("ProductMarketHelper index disabled: " + e.Message);
            }
        }

        private static Exception UpdateMarketDemandsFinalizer(Exception __exception)
        {
            marketIndexActive = false;
            marketIndexGame = null;
            marketIndex.Clear();
            marketEntryMap.Clear();
            return __exception;
        }

        private static bool GetMarketEntryPrefix(string itemName, GameInstance gameInstance, ref ProductMarketEntry __result)
        {
            if (!marketIndexActive || !ReferenceEquals(gameInstance, marketIndexGame)) return true;
            if (marketEntryMap.TryGetValue(itemName, out var found))
            {
                __result = found;
                return false;
            }
            var created = new ProductMarketEntry { itemName = itemName };
            gameInstance.productMarketEntries.Add(created);
            marketEntryMap[itemName] = created;
            __result = created;
            return false;
        }

        private static bool CalcDemandPrefix(GameInstance gameInstance, Item item, string neighborhood, int providers, ref int __result)
        {
            if (!marketIndexActive || !ReferenceEquals(gameInstance, marketIndexGame) || item == null) return true;
            int optimalProviders = item.GetOptimalProviders();
            int demand = 100 - providers * 100 / optimalProviders;
            demand = demand < 30 ? UnityEngine.Random.Range(29, 35) : Mathf.Min(UnityEngine.Random.Range(demand - 1, demand + 1), 100);
            demand += marketIndex.GetMarketEventImpact(item.itemName, neighborhood);
            __result = Mathf.Min(100, demand);
            return false;
        }

        private static bool GetWeeklyExportPrefix(string itemName, ref int __result)
        {
            if (!marketIndexActive) return true;
            __result = marketIndex.GetWeeklyExport(itemName);
            return false;
        }

        // --- 5. Allocation-free O(N) BusinessHelper.CreateDailyOrderHistory ---
        private static bool CreateDailyOrderHistoryPrefix(BuildingRegistration registration, ref OrderHistoryEntry __result)
        {
            if (!Active || !orderHistoryEnabled || registration == null) return true;
            try
            {
                var orders = registration.unprocessedCompletedOrders;
                orderHistoryAcc.Reset();
                if (orders != null)
                {
                    for (int i = 0; i < orders.Count; i++)
                    {
                        var order = orders[i];
                        if (order == null || !order.completed || order.entries == null) continue;
                        var entries = order.entries;
                        bool anyPaid = false;
                        for (int j = 0; j < entries.Count; j++)
                        {
                            if (entries[j].paid) { anyPaid = true; break; }
                        }
                        if (!anyPaid) continue;
                        bool hasHour = order.timestamp != null;
                        orderHistoryAcc.RecordCustomer(hasHour ? order.timestamp.Hour : 0, hasHour);
                        for (int j = 0; j < entries.Count; j++)
                        {
                            var e = entries[j];
                            if (e.available && e.priceAccceptable && e.paid)
                                orderHistoryAcc.RecordSale(e.itemName, e.price, e.wholesalePrice);
                        }
                    }
                }
                var hourList = new List<OrderHistoryEntry.HourReport>(orderHistoryAcc.Hours.Count);
                for (int i = 0; i < orderHistoryAcc.Hours.Count; i++)
                {
                    var h = orderHistoryAcc.Hours[i];
                    hourList.Add(new OrderHistoryEntry.HourReport(h.Hour, h.Customers));
                }
                var itemList = new List<OrderHistoryEntry.ItemReport>(orderHistoryAcc.Items.Count);
                double totalRev = 0;
                for (int i = 0; i < orderHistoryAcc.Items.Count; i++)
                {
                    var b = orderHistoryAcc.Items[i];
                    ItemSoldPerPriceEntry[] breakdown;
                    if (b.MultiPrices != null && b.MultiPrices.Count > 0)
                    {
                        breakdown = new ItemSoldPerPriceEntry[b.MultiPrices.Count];
                        for (int k = 0; k < b.MultiPrices.Count; k++)
                            breakdown[k] = new ItemSoldPerPriceEntry { price = b.MultiPrices[k].Price, amount = b.MultiPrices[k].Amount };
                    }
                    else if (b.HasSinglePrice)
                    {
                        breakdown = new[] { new ItemSoldPerPriceEntry { price = b.SinglePrice, amount = b.SinglePriceAmount } };
                    }
                    else
                    {
                        breakdown = Array.Empty<ItemSoldPerPriceEntry>();
                    }
                    float totalPrice = (float)b.TotalPrice;
                    totalRev += totalPrice;
                    itemList.Add(new OrderHistoryEntry.ItemReport(b.ItemName, b.Amount, totalPrice, (float)b.TotalWholesalePrice, breakdown));
                }
                __result = new OrderHistoryEntry
                {
                    dayNumber = SaveGameManager.Current.Day - 1,
                    totalCustomers = orderHistoryAcc.TotalCustomers,
                    hourReports = hourList,
                    itemSales = itemList,
                    totalRevenue = (float)totalRev
                };
                orderHistoriesFast++;
                return false;
            }
            catch (Exception e)
            {
                orderHistoryEnabled = false;
                PerformanceMod.Log("Order history optimization disabled: " + e.Message);
                return true;
            }
        }

        // --- 6. Precomputed Demand Sort in CompetitionHelper.GetItemsOrderedByDemand ---
        private static bool GetItemsOrderedByDemandPrefix(string neighborhood, ref List<string> __result)
        {
            if (!Active || !competitionEnabled) return true;
            try
            {
                var entries = SaveGameManager.Current?.productMarketEntries;
                var sortedEntries = fSortedMarketEntries?.GetValue(null) as List<ProductMarketEntry>;
                var sortedItems = fSortedDemandedItems?.GetValue(null) as List<string>;
                if (entries == null || sortedEntries == null || sortedItems == null) return true;

                demandRanker.Clear();
                for (int i = 0; i < entries.Count; i++)
                {
                    var entry = entries[i];
                    float demand = -1f;
                    var vals = entry.demandValues;
                    if (vals != null)
                    {
                        for (int j = 0; j < vals.Count; j++)
                        {
                            if (vals[j].neighborhood == neighborhood) { demand = vals[j].demand; break; }
                        }
                    }
                    demandRanker.Add(entry, demand);
                }
                demandRanker.SortDescending();
                sortedEntries.Clear();
                sortedItems.Clear();
                for (int i = 0; i < demandRanker.Count; i++)
                {
                    var e = demandRanker.EntryAt(i);
                    sortedEntries.Add(e);
                    sortedItems.Add(e.itemName);
                }
                competitionSortsFast++;
                __result = sortedItems;
                return false;
            }
            catch (Exception e)
            {
                competitionEnabled = false;
                PerformanceMod.Log("Competition demand sort optimization disabled: " + e.Message);
                return true;
            }
        }

        // --- 7. Shared Per-Hour Rival Price Scan Across PricingManagerPlans ---
        private static void PricingRunHourlyPrefix()
        {
            pricingBatchActive = false;
            if (!Active || !pricingEnabled) return;
            try
            {
                var game = SaveGameManager.Current;
                var plans = game?.pricingManagerPlans;
                var regs = game?.BuildingRegistrations;
                if (plans == null || regs == null || plans.Count == 0) return;

                HashSet<string> dueNeighborhoods = null;
                for (int i = 0; i < plans.Count; i++)
                {
                    var plan = plans[i];
                    if (plan != null && !string.IsNullOrEmpty(plan.assignedEmployeeId) && plan.IsUpdateDue())
                    {
                        if (dueNeighborhoods == null) dueNeighborhoods = new HashSet<string>(StringComparer.Ordinal);
                        if (!string.IsNullOrEmpty(plan.supervisedNeighborhood)) dueNeighborhoods.Add(plan.supervisedNeighborhood);
                    }
                }
                if (dueNeighborhoods == null || dueNeighborhoods.Count == 0) return;

                rivalPricesByNeighborhood.Clear();
                foreach (var n in dueNeighborhoods) rivalPricesByNeighborhood[n] = new Dictionary<string, float>(StringComparer.Ordinal);

                for (int i = 0; i < regs.Count; i++)
                {
                    var reg = regs[i];
                    if (reg == null || reg.RentedByPlayer || reg.retailPrices == null) continue;
                    if (string.IsNullOrEmpty(reg.Neighborhood) || !rivalPricesByNeighborhood.TryGetValue(reg.Neighborhood, out var dict)) continue;
                    var bizData = BusinessTypeHelper.GetData(reg);
                    if (bizData == null || bizData.HasTag(TagRef.Businesstag.hidepriceindex)) continue;
                    var items = reg.GetListOfItemsForSale();
                    if (items == null) continue;
                    for (int j = 0; j < items.Count; j++)
                    {
                        string item = items[j];
                        if (PlayerItemPurchaser.GetShelfFillState(item, reg) <= 0f) continue;
                        float price = ItemHelper.GetPrice(item, reg);
                        if (!dict.TryGetValue(item, out float existing) || price < existing)
                            dict[item] = price;
                    }
                }
                pricingBatchActive = true;
            }
            catch (Exception e)
            {
                pricingEnabled = false;
                pricingBatchActive = false;
                rivalPricesByNeighborhood.Clear();
                PerformanceMod.Log("PricingManager rival cache disabled: " + e.Message);
            }
        }

        private static Exception PricingRunHourlyFinalizer(Exception __exception)
        {
            pricingBatchActive = false;
            rivalPricesByNeighborhood.Clear();
            return __exception;
        }

        private static bool BuildLowestRivalPricesPrefix(PricingManagerPlan __instance, ref Dictionary<string, float> __result)
        {
            if (!pricingBatchActive || __instance == null) return true;
            if (!string.IsNullOrEmpty(__instance.supervisedNeighborhood) &&
                rivalPricesByNeighborhood.TryGetValue(__instance.supervisedNeighborhood, out var cached))
            {
                pricingScansShared++;
                __result = cached;
                return false;
            }
            return true;
        }

        // --- 8. Skip No-Op Hourly FoodDeliveryJobHelper Presentation Refresh ---
        private static void FoodDeliveryRunHourlyPrefix()
        {
            inFoodDeliveryHourly = false;
            if (!Active || !foodDeliveryEnabled) return;
            try
            {
                foodOfferSnapshot.Clear();
                var offers = SaveGameManager.Current?.foodDeliveryOffers;
                if (offers != null)
                    for (int i = 0; i < offers.Count; i++) foodOfferSnapshot.Add(offers[i]);
                inFoodDeliveryHourly = true;
            }
            catch (Exception e)
            {
                foodDeliveryEnabled = false;
                inFoodDeliveryHourly = false;
                PerformanceMod.Log("Food delivery refresh skip disabled: " + e.Message);
            }
        }

        private static Exception FoodDeliveryRunHourlyFinalizer(Exception __exception)
        {
            inFoodDeliveryHourly = false;
            foodOfferSnapshot.Clear();
            return __exception;
        }

        private static bool RefreshOfferPresentationPrefix()
        {
            if (!inFoodDeliveryHourly) return true;
            var offers = SaveGameManager.Current?.foodDeliveryOffers;
            int count = offers?.Count ?? 0;
            if (count != foodOfferSnapshot.Count) return true;
            for (int i = 0; i < count; i++)
            {
                if (!ReferenceEquals(offers[i], foodOfferSnapshot[i])) return true;
            }
            foodRefreshesSkipped++;
            return false;
        }

        // --- 9. BuildingCleanliness Cache + Clean-Building Skip + Indoor Unchanged Visual Skip ---
        private static CleanlinessCacheEntry GetCleanlinessEntry(BuildingRegistration reg) =>
            cleanlinessCache.GetOrCreateValue(reg);

        private static bool GetCleanlinessPrefix(BuildingCleanliness __instance, ref float __result)
        {
            if (!Active || !cleanlinessEnabled || __instance == null) return true;
            try
            {
                var reg = fCleanlinessRegistration.GetValue(__instance) as BuildingRegistration;
                if (reg == null) return true;
                var dirtSpots = reg.dirtSpots;
                if (dirtSpots == null || dirtSpots.Count == 0) { __result = 100f; return false; }
                var entry = GetCleanlinessEntry(reg);
                if (entry.Matches(dirtSpots, dirtSpots.Count))
                {
                    cleanlinessCacheHits++;
                    __result = entry.Cleanliness;
                    return false;
                }
                float total = 0f, visible = 0f, maxDirt = 0f;
                int count = dirtSpots.Count;
                for (int i = 0; i < count; i++)
                {
                    float d = dirtSpots[i].dirtiness;
                    total += d;
                    if (d >= 5f) visible += d;
                    if (d > maxDirt) maxDirt = d;
                }
                float cleanliness = Mathf.Approximately(visible, 0f)
                    ? 100f
                    : Mathf.Max(0, (int)(100f - total / count - visible / count));
                entry.Store(dirtSpots, count, cleanliness, maxDirt);
                __result = cleanliness;
                return false;
            }
            catch (Exception e)
            {
                cleanlinessEnabled = false;
                PerformanceMod.Log("Cleanliness cache disabled: " + e.Message);
                return true;
            }
        }

        private static bool SimulateCleaningPrefix(BuildingCleanliness __instance)
        {
            if (!Active || !cleanlinessEnabled || __instance == null) return true;
            try
            {
                var reg = fCleanlinessRegistration.GetValue(__instance) as BuildingRegistration;
                if (reg == null) return true;
                var dirtSpots = reg.dirtSpots;
                if (dirtSpots == null || dirtSpots.Count == 0) return false;
                var entry = GetCleanlinessEntry(reg);
                if (entry.Matches(dirtSpots, dirtSpots.Count) && entry.MaxDirtiness <= 0f)
                {
                    cleanlinessCacheHits++;
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                cleanlinessEnabled = false;
                PerformanceMod.Log("Cleanliness simulation skip disabled: " + e.Message);
                return true;
            }
        }

        private static Exception CleanlinessMutatedFinalizer(BuildingCleanliness __instance, Exception __exception)
        {
            if (cleanlinessEnabled && __instance != null && fCleanlinessRegistration != null)
            {
                var reg = fCleanlinessRegistration.GetValue(__instance) as BuildingRegistration;
                if (reg != null && cleanlinessCache.TryGetValue(reg, out var entry))
                    entry.Invalidate();
            }
            return __exception;
        }

        private static void CleanlinessRunHourlyPrefix()
        {
            inCleanlinessHourly = Active && cleanlinessEnabled;
        }

        private static Exception CleanlinessRunHourlyFinalizer(Exception __exception)
        {
            inCleanlinessHourly = false;
            return __exception;
        }

        private static bool UpdateIndoorDirtinessPrefix(BuildingManager __instance)
        {
            if (!Active || !cleanlinessEnabled || __instance == null) return true;
            var reg = __instance.buildingRegistration;
            if (reg == null) return true;
            var entry = GetCleanlinessEntry(reg);
            if (inCleanlinessHourly && !entry.VisualDirty)
            {
                indoorDirtSkips++;
                return false;
            }
            entry.VisualDirty = false;
            return true;
        }

        internal static void StartCity()
        {
            RevalidateConflicts();
            moneyBatch.Reset();
            expenseIndex.Clear();
            expenseIndexActive = false;
            marketIndex.Clear();
            marketEntryMap.Clear();
            marketIndexActive = false;
            marketIndexGame = null;
            adLogoCache.Clear();
            orderHistoryAcc.Reset();
            demandRanker.Clear();
            rivalPricesByNeighborhood.Clear();
            pricingBatchActive = false;
            inFoodDeliveryHourly = false;
            foodOfferSnapshot.Clear();
            inCleanlinessHourly = false;
            adCacheHits = financialIndexed = marketBatches = topbarBatchesCoalesced = 0;
            orderHistoriesFast = competitionSortsFast = pricingScansShared = foodRefreshesSkipped = cleanlinessCacheHits = indoorDirtSkips = 0;
        }

        internal static void EndCity()
        {
            moneyBatch.Reset();
            expenseIndex.Clear();
            expenseIndexActive = false;
            marketIndex.Clear();
            marketEntryMap.Clear();
            marketIndexActive = false;
            marketIndexGame = null;
            adLogoCache.Clear();
            orderHistoryAcc.Reset();
            demandRanker.Clear();
            rivalPricesByNeighborhood.Clear();
            pricingBatchActive = false;
            inFoodDeliveryHourly = false;
            foodOfferSnapshot.Clear();
            inCleanlinessHourly = false;
        }

        internal static void SetEnabled(bool value)
        {
            Enabled = value;
            PerformanceMod.Log("Midnight optimization requested=" + value + "; installed=" + installed + "; faulted=" + Faulted);
        }

        internal static void Describe(List<string> output)
        {
            output.Add("midnight_opt_requested=" + Enabled + "; installed=" + installed + "; faulted=" + Faulted +
                "; financial_indexed=" + financialIndexed + "; topbar_batches_coalesced=" + topbarBatchesCoalesced +
                "; ad_logo_hits=" + adCacheHits + "; market_batches=" + marketBatches +
                "; order_histories_fast=" + orderHistoriesFast + "; competition_sorts_fast=" + competitionSortsFast +
                "; pricing_scans_shared=" + pricingScansShared + "; food_refreshes_skipped=" + foodRefreshesSkipped +
                "; cleanliness_cache_hits=" + cleanlinessCacheHits + "; indoor_dirt_skips=" + indoorDirtSkips);
        }
    }
}
