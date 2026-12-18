using System;
using System.Collections.Generic;

namespace CityPerformance
{
    // Pure, Unity-free batching and single-pass aggregation helpers for midnight calculations.
    public sealed class MoneyBatchScope
    {
        private int depth;
        private float positiveTotal;
        private float negativeTotal;
        private bool moneyEventPending;
        private bool spendSoundPlayed;

        public bool Active => depth > 0;

        public void Enter()
        {
            depth++;
        }

        public bool RecordTopbarDelta(float amount)
        {
            if (depth <= 0) return false;
            if (amount > 0f) positiveTotal += amount;
            else if (amount < 0f) negativeTotal += amount;
            return true;
        }

        public bool ShouldSuppressSpendSound()
        {
            if (depth <= 0) return false;
            if (!spendSoundPlayed) { spendSoundPlayed = true; return false; }
            return true;
        }

        public bool RecordMoneyChangeEvent()
        {
            if (depth <= 0) return false;
            moneyEventPending = true;
            return true;
        }

        public bool Exit(out float positive, out float negative, out bool fireMoneyEvent)
        {
            positive = 0f;
            negative = 0f;
            fireMoneyEvent = false;
            if (depth <= 0) return false;
            depth--;
            if (depth > 0) return false;
            positive = positiveTotal;
            negative = negativeTotal;
            fireMoneyEvent = moneyEventPending;
            positiveTotal = 0f;
            negativeTotal = 0f;
            moneyEventPending = false;
            spendSoundPlayed = false;
            return positive != 0f || negative != 0f || fireMoneyEvent;
        }

        public void Reset()
        {
            depth = 0;
            positiveTotal = 0f;
            negativeTotal = 0f;
            moneyEventPending = false;
            spendSoundPlayed = false;
        }
    }

    public struct BusinessExpenseTotals
    {
        public float Salary;
        public float Rent;
        public float Marketing;
        public float Licensing;
    }

    public sealed class BusinessExpenseIndex<TAddress>
    {
        private readonly Dictionary<TAddress, BusinessExpenseTotals> totals;

        public BusinessExpenseIndex(IEqualityComparer<TAddress> comparer = null)
        {
            totals = new Dictionary<TAddress, BusinessExpenseTotals>(comparer ?? EqualityComparer<TAddress>.Default);
        }

        public void Clear() => totals.Clear();

        public void Add(TAddress address, float amount, bool isSalary, bool isRent, bool isMarketing, bool isLicensing)
        {
            if (address == null || (!isSalary && !isRent && !isMarketing && !isLicensing)) return;
            totals.TryGetValue(address, out var t);
            if (isSalary) t.Salary += amount;
            if (isRent) t.Rent += amount;
            if (isMarketing) t.Marketing += amount;
            if (isLicensing) t.Licensing += amount;
            totals[address] = t;
        }

        public BusinessExpenseTotals Get(TAddress address)
        {
            if (address != null && totals.TryGetValue(address, out var t)) return t;
            return default;
        }
    }

    public sealed class MarketDemandIndex
    {
        private readonly Dictionary<string, int> globalImpacts = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<(string, string), int> localImpacts = new Dictionary<(string, string), int>();
        private readonly Dictionary<string, int> weeklyExports = new Dictionary<string, int>(StringComparer.Ordinal);

        public void Clear()
        {
            globalImpacts.Clear();
            localImpacts.Clear();
            weeklyExports.Clear();
        }

        public void AddActiveMarketEvent(string itemName, string neighborhood, int impact)
        {
            if (string.IsNullOrEmpty(itemName) || impact == 0) return;
            if (string.IsNullOrEmpty(neighborhood))
            {
                globalImpacts.TryGetValue(itemName, out int cur);
                globalImpacts[itemName] = cur + impact;
            }
            else
            {
                var key = (itemName, neighborhood);
                localImpacts.TryGetValue(key, out int cur);
                localImpacts[key] = cur + impact;
            }
        }

        public int GetMarketEventImpact(string itemName, string neighborhood)
        {
            if (string.IsNullOrEmpty(itemName)) return 0;
            int total = 0;
            if (globalImpacts.TryGetValue(itemName, out int g)) total += g;
            if (!string.IsNullOrEmpty(neighborhood) && localImpacts.TryGetValue((itemName, neighborhood), out int l)) total += l;
            return total;
        }

        public void AddWeeklyExport(string itemName, int amount)
        {
            if (string.IsNullOrEmpty(itemName) || amount == 0) return;
            weeklyExports.TryGetValue(itemName, out int cur);
            weeklyExports[itemName] = cur + amount;
        }

        public int GetWeeklyExport(string itemName)
        {
            if (string.IsNullOrEmpty(itemName)) return 0;
            return weeklyExports.TryGetValue(itemName, out int total) ? total : 0;
        }
    }

    // Allocation-free O(N) daily order-history aggregator preserving exact vanilla insertion order
    // for hour reports, item sales, and per-price breakdown entries.
    public sealed class OrderHistoryAccumulator
    {
        public sealed class ItemBucket
        {
            public string ItemName;
            public int Amount;
            public double TotalPrice;
            public double TotalWholesalePrice;
            public bool HasSinglePrice;
            public float SinglePrice;
            public int SinglePriceAmount;
            public List<(float Price, int Amount)> MultiPrices;
            public Dictionary<float, int> MultiPriceIndex;

            public void Reset(string itemName)
            {
                ItemName = itemName;
                Amount = 0;
                TotalPrice = 0;
                TotalWholesalePrice = 0;
                HasSinglePrice = false;
                SinglePrice = 0f;
                SinglePriceAmount = 0;
                MultiPrices?.Clear();
                MultiPriceIndex?.Clear();
            }

            public void Add(float price, float wholesalePrice)
            {
                Amount++;
                TotalPrice += price;
                TotalWholesalePrice += wholesalePrice;
                if (!HasSinglePrice)
                {
                    HasSinglePrice = true;
                    SinglePrice = price;
                    SinglePriceAmount = 1;
                    return;
                }
                if (MultiPrices == null || MultiPrices.Count == 0)
                {
                    if (price.Equals(SinglePrice))
                    {
                        SinglePriceAmount++;
                        return;
                    }
                    if (MultiPrices == null)
                    {
                        MultiPrices = new List<(float, int)>(2);
                        MultiPriceIndex = new Dictionary<float, int>(2);
                    }
                    MultiPriceIndex[SinglePrice] = 0;
                    MultiPrices.Add((SinglePrice, SinglePriceAmount));
                    MultiPriceIndex[price] = 1;
                    MultiPrices.Add((price, 1));
                    return;
                }
                if (MultiPriceIndex.TryGetValue(price, out int idx))
                {
                    var cur = MultiPrices[idx];
                    MultiPrices[idx] = (cur.Price, cur.Amount + 1);
                }
                else
                {
                    MultiPriceIndex[price] = MultiPrices.Count;
                    MultiPrices.Add((price, 1));
                }
            }
        }

        private readonly int[] hourSlot = new int[24];
        private readonly List<(int Hour, int Customers)> hours = new List<(int, int)>(24);
        private readonly Dictionary<string, ItemBucket> byItem = new Dictionary<string, ItemBucket>(StringComparer.Ordinal);
        private readonly List<ItemBucket> itemOrder = new List<ItemBucket>(32);
        private readonly List<ItemBucket> pool = new List<ItemBucket>(64);
        private int poolUsed;
        public int TotalCustomers { get; private set; }
        public IReadOnlyList<(int Hour, int Customers)> Hours => hours;
        public IReadOnlyList<ItemBucket> Items => itemOrder;

        public OrderHistoryAccumulator()
        {
            for (int i = 0; i < 24; i++) hourSlot[i] = -1;
        }

        public void Reset()
        {
            for (int i = 0; i < hours.Count; i++)
            {
                int h = hours[i].Hour;
                if ((uint)h < 24u) hourSlot[h] = -1;
            }
            hours.Clear();
            byItem.Clear();
            itemOrder.Clear();
            poolUsed = 0;
            TotalCustomers = 0;
        }

        public void RecordCustomer(int hour, bool hasHour)
        {
            TotalCustomers++;
            if (!hasHour) return;
            if ((uint)hour < 24u)
            {
                int slot = hourSlot[hour];
                if (slot >= 0)
                {
                    var cur = hours[slot];
                    hours[slot] = (cur.Hour, cur.Customers + 1);
                }
                else
                {
                    hourSlot[hour] = hours.Count;
                    hours.Add((hour, 1));
                }
            }
            else
            {
                for (int i = 0; i < hours.Count; i++)
                {
                    if (hours[i].Hour == hour) { hours[i] = (hour, hours[i].Customers + 1); return; }
                }
                hours.Add((hour, 1));
            }
        }

        public void RecordSale(string itemName, float price, float wholesalePrice)
        {
            string key = itemName ?? "";
            if (!byItem.TryGetValue(key, out var bucket))
            {
                if (poolUsed < pool.Count) bucket = pool[poolUsed++];
                else { bucket = new ItemBucket(); pool.Add(bucket); poolUsed++; }
                bucket.Reset(itemName);
                byItem.Add(key, bucket);
                itemOrder.Add(bucket);
            }
            bucket.Add(price, wholesalePrice);
        }
    }

    // Precomputes item demand once per entry before sorting, avoiding O(N log N) linear demand lookups.
    public sealed class DemandRanker<T>
    {
        private readonly List<(T Entry, float Demand)> buffer = new List<(T, float)>(128);
        private static readonly Comparison<(T Entry, float Demand)> Descending = (a, b) => b.Demand.CompareTo(a.Demand);

        public void Clear() => buffer.Clear();
        public void Add(T entry, float demand) => buffer.Add((entry, demand));
        public void SortDescending() => buffer.Sort(Descending);
        public int Count => buffer.Count;
        public T EntryAt(int index) => buffer[index].Entry;
    }

    // Tracks cached cleanliness state for a BuildingRegistration so unchanged dirt lists skip O(D) scans
    // and clean buildings skip hourly SimulateCleaning loops and redundant indoor tile visual refreshes.
    public sealed class CleanlinessCacheEntry
    {
        public object DirtListRef;
        public int DirtCount;
        public float Cleanliness;
        public float MaxDirtiness;
        public bool Valid;
        public bool VisualDirty = true;

        public void Invalidate()
        {
            Valid = false;
            VisualDirty = true;
        }

        public bool Matches(object listRef, int count) =>
            Valid && ReferenceEquals(DirtListRef, listRef) && DirtCount == count;

        public void Store(object listRef, int count, float cleanliness, float maxDirtiness)
        {
            DirtListRef = listRef;
            DirtCount = count;
            Cleanliness = cleanliness;
            MaxDirtiness = maxDirtiness;
            Valid = true;
        }
    }
}
