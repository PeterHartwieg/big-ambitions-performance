# City Performance 0.7.0 Mac rig proof

Both Mac setups crossed midnight, saved and cold-reloaded successfully. All four sessions logged **zero City Performance exceptions or faults** and **zero ReadPixels or Async GPU readback errors**. The rig marked the run **FAIL** because two pre-existing asset-bundle errors on the full reload violated its zero-error requirement.

The Windows rig has not been rerun for 0.7.0. Its [Build 3682 proof](https://github.com/PeterHartwieg/big-ambitions-performance/pull/15) covers City Performance 0.6.0.

## Tested build and save

The [PR #24 proof comment](https://github.com/PeterHartwieg/big-ambitions-performance/pull/24#issuecomment-7864538704) records the run at commit `9b25d8a8ac`. The local report is `/Users/peterhartwieg/Coding_Projects/.agent-logs/cp-070-rig-proof.md`.

- The rig ran Big Ambitions Build 3682 on macOS 26.5.2 arm64 (Apple M1 Pro, Metal). The proven game version enabled the gate automatically in all four sessions. No override marker was present.
- The packaged and staged `CityPerformance.dll` had SHA-256 `61c646ac955a10a96934e9d08bac70a2e4649cd6d57b8973ebe33ebc6790163e`.
- Each setup used a fresh throwaway copy of the 47-business save `HART. YT - Late Outfit.hsg` (SHA-256 `db8b2340d3e5e122a5476d6c38455218622ecb7ab07fa73a36cb428fed264183`). Each city crossed from day 328 to 329. A new game process then loaded a byte-identical copy of its recovery save.

## Saves and cold reloads

| Setup | Save result | Cold reload | Errors before shutdown (city / reload) |
| --- | --- | --- | --- |
| Minimal | Autosave v2 reported `byte_match=True` and `error=none`. The background recovery save was 8,369,654 bytes and passed gzip validation. | 38.9 s, `error=null` | 0 / 0 |
| Full modpack | City Performance handed both saves to the native writer for Real Life Overhaul (RLO). RLO restored all 800 district records after each write. | 62.8 s, `error=null` | 7 / 2 |

The minimal city and reload logged zero errors in total, including shutdown. In both full-modpack sessions, Bakery and PolyMods Hyperreal each logged one missing asset bundle. RLO also logged 66 teardown exceptions per session after shutdown began. Both the missing bundles and teardown errors were already present in the Mac modpack baseline with the City Performance gate off.

The other five errors in the full city came from `GetEstimatedWeeklyIncome_Patch2` during daily valuation. That stack also appeared with the gate off. The report separately lists three failed RLO self-checks in the full city.

## Cleanup and tick coverage

With the cleanup timer temporarily set to one minute, both setups logged `CLEANUP queued` → `started reason=Deadline` → `completed`. The observed memory changes were −21.6 MB in the minimal setup and −26.5 MB in the full modpack. Those readings include intervening allocations.

Both city runs reported `installed=True; faulted=False`, `financial_indexed=61`, `topbar_batches_coalesced=963` and `order_histories_fast=61`. Each trace recorded `exceptions=0` for `NewDay` and `CompetitionHelper.RunDaily` (one call each) and for `PricingManagerHelper.RunHourly` and `FoodDeliveryJobHelper.RunHourly` (seven calls each).

The save did not exercise the faster competition sort or shared pricing scans (`competition_sorts_fast=0`, `pricing_scans_shared=0`). The Food Trucks bridge patched `CityMapFilters.ApplyFilters`, so the compatibility guard kept the food-delivery refresh skip off (`food_refreshes_skipped=0`).
