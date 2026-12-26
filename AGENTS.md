# City Performance

Independent Big Ambitions performance and diagnostics mod. Build and prepare releases from `main` (retain `workshop-release` without rewriting history). See `README.md` for the game-version gate and `docs/reviews/2026-10-22-performance-ownership.md` for the Hard Mode Patch / Mod Pack split.

## Commands
- Build and package (allowlist): `tools/build.sh`
- Core tests (no game deps): `dotnet test tests/Tests.csproj`
- Offline release checks: `tools/release-checks.sh`

## Constraints
- Ownership: City Performance owns performance/diagnostics (including Harmony perf fixes, Bakery Help discovery, and Hyperreal lamp discovery); Hard Mode Patch / HART Mod Pack owns cross-mod compatibility, economy/balance, Bakery prices, and Hyperreal map-return. Preserve legacy HMP conflict refusal. Non-Harmony fixes for other mods go upstream.
- Safety and fail-open: keep changes narrow, configurable, and fail-open. Never suppress vanilla exceptions, alter save/economy timing, disable physics globally, or claim unmeasured FPS gains.
- Gating: do not add a game version to `GameGate.Proofs` (`src/Core.cs`) without rig proof, or expand audited target assembly hashes (Bakery, Hyperreal) without re-auditing the target build. Never ship `CityPerformance.force-unproven-game` (`tools/package.py` rejects it).
- Release defaults: enable proven behavior features and disable recurring diagnostics/trace logging, preserving saved preferences and compatibility guards.
- Isolation and hygiene: never modify game assemblies, saves, running game state, or sibling mod repos during builds; live install/restart needs explicit authorization. Never commit game DLLs, decompiled source, Harmony binaries, generated packages, or saves.
- Evidence and logs: document runtime validation separately from offline/core checks. Archive historical logs and traces on Windows under `C:\Users\Peter\HART-Diagnostics\Performance` rather than keeping permanent copies on Mac.
