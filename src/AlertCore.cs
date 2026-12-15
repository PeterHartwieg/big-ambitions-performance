using System;
using System.Collections.Generic;

namespace CityPerformance
{
    // Pure, Unity-free alert routing and sorting helpers.
    [Flags]
    public enum AlertCategoryMask
    {
        None = 0,
        Stock = 1 << 0,
        Employee = 1 << 1,
        Money = 1 << 2,
        Building = 1 << 3,
        Cleanliness = 1 << 4,
        PlayerNeed = 1 << 5,
        All = ~0
    }

    public static class AlertCore
    {
        // Maps known GameEvent strings to the alert categories they can possibly resolve.
        // Unknown, empty, hourly, daily, and time-machine-end events conservatively return All.
        public static AlertCategoryMask CategoriesForEvent(string gameEvent)
        {
            if (string.IsNullOrEmpty(gameEvent)) return AlertCategoryMask.All;
            switch (gameEvent)
            {
                case "ba:gameevent_moneychange":
                    return AlertCategoryMask.Money;
                case "ba:gameevent_itemcargochanged":
                case "ba:gameevent_purchasecompleted":
                case "ba:gameevent_itemdropped":
                    return AlertCategoryMask.Stock | AlertCategoryMask.Building;
                case "ba:gameevent_employeeassigned":
                case "ba:gameevent_employeehired":
                case "ba:gameevent_trainingfinished":
                    return AlertCategoryMask.Employee;
                case "ba:gameevent_cleanedfloor":
                    return AlertCategoryMask.Cleanliness;
                case "ba:gameevent_foodeaten":
                    return AlertCategoryMask.PlayerNeed;
                case "ba:gameevent_changedbusinessopenstate":
                    return AlertCategoryMask.Building | AlertCategoryMask.Employee;
                case "ba:gameevent_interiorelementschanged":
                    return AlertCategoryMask.Building | AlertCategoryMask.Stock | AlertCategoryMask.Employee;
                default:
                    return AlertCategoryMask.All;
            }
        }

        public static AlertCategoryMask CategoriesForEvents(IEnumerable<string> events, bool forceAll)
        {
            if (forceAll || events == null) return AlertCategoryMask.All;
            AlertCategoryMask mask = AlertCategoryMask.None;
            bool any = false;
            foreach (var e in events)
            {
                any = true;
                mask |= CategoriesForEvent(e);
                if (mask == AlertCategoryMask.All) return AlertCategoryMask.All;
            }
            return any ? mask : AlertCategoryMask.None;
        }

        // Maps TodoTaskType integer enum values (matching BigAmbitions.Entities.TodoTaskType) to categories.
        // Kept pure by matching on the enum name or numeric category helper.
        public static AlertCategoryMask CategoryForTaskTypeName(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return AlertCategoryMask.All;
            switch (typeName)
            {
                case "LowStock":
                case "EmptyStock":
                case "NoProducers":
                    return AlertCategoryMask.Stock;
                case "MissingRequiredItem":
                case "MissingRequiredItemCount":
                case "MissingSchedule":
                case "BusinessTemporarilyClosed":
                    return AlertCategoryMask.Building;
                case "MissingEmployee":
                case "EmployeeUnassigned":
                case "EmployeeIdle":
                case "TheaterHasNoActors":
                    return AlertCategoryMask.Employee;
                case "DirtyFloors":
                    return AlertCategoryMask.Cleanliness;
                case "UnpaidLicensingFees":
                case "PayTaxes":
                    return AlertCategoryMask.Money;
                case "LowHunger":
                case "LowHealth":
                    return AlertCategoryMask.PlayerNeed;
                default:
                    return AlertCategoryMask.All;
            }
        }

        public static bool IsAlreadySorted<T>(IReadOnlyList<T> items, Comparison<T> comparison)
        {
            for (int i = 1; i < items.Count; i++)
                if (comparison(items[i - 1], items[i]) > 0) return false;
            return true;
        }
    }
}
