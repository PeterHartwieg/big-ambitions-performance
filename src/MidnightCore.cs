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
}
