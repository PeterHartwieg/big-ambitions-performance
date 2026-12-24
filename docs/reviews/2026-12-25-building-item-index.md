# Building item index

25 December 2026, on top of City Performance 0.7.0 (642e9a9), Windows Build 3682 assemblies. Offline work only: nothing here has run in the game.

## Why this

The CP 0.6.0 soak on the large test save (`cp-largesave-soak-20261215/all-on-1hour`, 33 in-game hours, all options on) shows `BusinessHelper.RunHourly` as the most expensive hourly game method: 454.7 ms in total, 13.8 ms on average, 83.1 ms at worst. `UpdateAllSecurityLevels` adds 1.65 ms on average.

A read-only count of that save found 66 rented buildings holding about 23,000 items, up to 1,738 in one building. The hourly run, the stock to-do list and restocking each loop over all of a building's items to find a few shelves, containers or workstations. The stock count repeats the loop for every product. The trace does not split `RunHourly` further, so how much of its time these loops take is not known.

## What changes

Nine game methods load a building's item dictionary and loop over `.Values`. A transpiler inserts one call between those two instructions. The call returns a smaller dictionary with only the items that method would not skip, in the same order. No game instruction is removed, and the game's own conditions still run on every item left.

| Scan | Method | Items kept |
|---|---|---|
| assignable | `BuildingRegistration.GetAssignableItems` | `assignable` |
| job-board | `JobBoardCandidateGenerator.IsThereAJobBoard` | tag `isattractingcandidates` |
| theft | `BusinessSecurityHelper.SimulateTheft` | tills and showcase shelves; then tag `issecuritysign` |
| security | `BusinessSecurityHelper.GetSecurityCamerasAndPanelsProtection` | showcase shelves, tag `issecuritypanel` |
| fill | `ItemHelper.FillUpShowcaseShelfOrPointOfSale` | tag `isstockcontainer` |
| stock-count | `BuildingHelper.CountTotalResourcesInStock` | tags `isstockcontainer`, `iswarehousestorage`; plus tills and shelves when `includeProducers` is set |
| restock-count | `ReStockingHelper.CountAvailableStock` | tag `isstockcontainer` |
| restock-move | `ReStockingHelper.MoveStockFromBuildingStorage` | tag `isstockcontainer` |
| stock-tasks | `RetailBusinessSimulator.UpdateStockTasksFromFurniture` | tills and showcase shelves |

Filters use only what is fixed for an item type. Cargo, stock amounts and `isSecured` change without the item list changing, so those tests stay with the game.

## Why a stale list cannot be used

- The game's `Dictionary` raises a private `_version` on every add, replace, remove and clear. A list is served only while `_version` and `Count` equal the values it was built from. If the field cannot be found, the feature does not install.
- A published list is never written to. A change leads to a new one, so a loop already running is not disturbed.
- `ItemInstance.itemName` is only changed in place on new instances before they are placed, or while a save loads.
- Item type data (`type`, `assignable`, tags) could be edited by a mod during play. None of the HART mods or Real Life Overhaul does so (source search). All lists are dropped at city start and on each new in-game day, which bounds the effect to a day.

The first request after a change walks the building's own dictionary, and only the second builds a list. A building that changes between every two requests costs one native loop each time, as before.

## When the game walks everything itself

The option is off, the feature faulted, another thread is calling, the city is not ready, a multiplayer mod is loaded, or the building has fewer than 16 items. The same holds while a building contains a null entry or an item name the game does not know: the game then logs and throws exactly where it did before.

One difference remains. If something changed a building's items while one of these loops was running, the game would throw "collection was modified"; a loop over a filtered list would finish instead. The game defers its own removals until after the loops, so it does not do this.

## Other mods

Each scan has its own guard, so another mod's patch returns only that method to the game's own loop. Guards are checked at install, at city start and on each new in-game day. If another mod's transpiler moves the anchor later, CP hands that code through unchanged and that mod's patch still applies.

Persistent City's food-contract postfix `Hook9` on `FillUpShowcaseShelfOrPointOfSale` is accepted. It takes no arguments and only marks Persistent City's own quantity entry dirty. No other hook on the nine methods was found in Food Trucks, Persistent City, Hard Mode Patch, Real Life Overhaul, the MCP mod or the agent rig.

## Offline evidence

- `tests/Tests.csproj`: the cache alone, including 20,000 random changes and requests compared with a fresh loop.
- `tools/DetailCheck --item-index`: 70 checks. It runs the game's real methods over fabricated buildings, first unpatched and then with the index, from four seeds of 4,000 steps each. Items are added, removed and swapped, days pass, and unknown and null items appear. Results, stock changes, Random draws, logged errors and exceptions are identical. A deliberately lossy filter is caught, and every scan is shown to use the index.
- The same tool prints a timing for a synthetic 66-building, 22,968-item hour: 9.6 to 26.0 ms native and 5.5 to 8.4 ms indexed over four runs, so it is noisy. This is .NET on a desktop, includes the harness's reflection calls and counts stock for 12 products per building. It does not predict an in-game gain.

The engine, UI and catalogue calls around these methods are replaced by stand-ins in both passes. The Mac assemblies were not available on this PC, so only the Windows bodies were checked.

## Still to prove on the rig

1. Mac: `tools/release-checks.sh`, which now runs `--item-index` on both Mac reference sets.
2. The log line `Active: building item index on 9 of 9 building scans` on Unity Mono, in the minimal setup and the full modpack.
3. The large save with the option off and on: `BusinessHelper.RunHourly` and `UpdateAllSecurityLevels` in the trace, `item_visits_avoided` above 0, and no City Performance errors.
4. The same hours give the same stock, to-do list and security levels with the option off and on.
