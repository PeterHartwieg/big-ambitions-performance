using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BigAmbitions.DayNightCycle;
using BigAmbitions.Items;
using Entities;
using Extensions;
using HarmonyLib;
using Helpers;
using UI;
using UI.Topbar;
using UnityEngine;

namespace CityPerformance
{
    // Eliminates O(B*T) midnight financial summaries, repeated Topbar money-UI animations during wages,
    // repeated Addressable logo checks in AdManager.RunDaily, and O(Items*Buildings) factory export scans
    // and market-event LINQ allocations in ProductMarketHelper.UpdateMarketDemands.
    internal static class MidnightOptimization
    {
        internal static volatile bool Enabled = true, Faulted;
        private static bool installed;
        private static bool financialEnabled, moneyUiEnabled, adLogoEnabled, marketEnabled;
        private static MethodInfo mCreateSummary, mCreateBizStatement, mPayWages, mBizRunDaily;
        private static MethodInfo mTopbarAddTx, mReduceTxQueue;
        private static MethodInfo mAdHasLogoKey;
        private static MethodInfo mUpdateMarketDemands, mGetMarketEntry, mCalcDemand, mGetWeeklyExport;
        private static MethodInfo mGetBizSales, mGetBizPurchases;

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
        private static long adCacheHits, financialIndexed, marketBatches, topbarBatchesCoalesced;

        internal static void Install()
        {
            installed = false;
            Faulted = false;
            financialEnabled = moneyUiEnabled = adLogoEnabled = marketEnabled = false;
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
                if (!financialEnabled && !moneyUiEnabled && !adLogoEnabled && !marketEnabled)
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

                installed = true;
                PerformanceMod.Log("Active: midnight O(B+T) financial summary, batched Topbar money UI, AdManager logo cache, and indexed market demand; defaults on" +
                    "; groups financial=" + financialEnabled + " moneyUi=" + moneyUiEnabled + " adLogo=" + adLogoEnabled + " market=" + marketEnabled + ".");
            }
            catch (Exception e)
            {
                Faulted = true;
                PerformanceMod.Log("Not active: midnight optimization: " + e.Message);
            }
        }

        private static bool Group(string guard, params MethodInfo[] methods) =>
            !ForeignPatches.Conflict(guard, "midnight " + guard.Substring(guard.IndexOf('.') + 1), methods);

        private static void RevalidateConflicts(bool requireInstalled = true)
        {
            if (requireInstalled && !installed) return;
            financialEnabled = Group(ForeignPatchCatalog.MidnightFinancial, mCreateSummary, mCreateBizStatement);
            moneyUiEnabled = Group(ForeignPatchCatalog.MidnightMoneyUi, mPayWages, mBizRunDaily, mTopbarAddTx, mReduceTxQueue);
            adLogoEnabled = Group(ForeignPatchCatalog.MidnightAdLogo, mAdHasLogoKey);
            marketEnabled = Group(ForeignPatchCatalog.MidnightMarket, mUpdateMarketDemands, mGetMarketEntry, mCalcDemand, mGetWeeklyExport);
            if (requireInstalled && (!financialEnabled || !moneyUiEnabled || !adLogoEnabled || !marketEnabled))
                PerformanceMod.Log("Midnight optimization late-mod guard: financial=" + financialEnabled +
                    " moneyUi=" + moneyUiEnabled + " adLogo=" + adLogoEnabled + " market=" + marketEnabled + " (the Foreign patch lines above name the owners).");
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
            adCacheHits = financialIndexed = marketBatches = topbarBatchesCoalesced = 0;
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
                "; ad_logo_hits=" + adCacheHits + "; market_batches=" + marketBatches);
        }
    }
}
