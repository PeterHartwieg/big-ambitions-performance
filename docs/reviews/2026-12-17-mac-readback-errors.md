# Mac readback errors: the business-logo generator, not the portrait cache

17 December 2026, City Performance 0.6.0 on PR #13 after ef27eb9.

The previous Mac rig run (report `~/Coding_Projects/.agent-logs/cp-060-guard-fix-rig.md`, evidence in the folder of the same name) counted this Unity line in Player.log:

```
'B8G8R8A8_SRGB' doesn't support ReadPixels usage on this platform. Async GPU readback failed.
```

It found 230 in the minimal forced city, 252 on its forced cold reload, 3 in the full forced city and 0 in every other arm. One probe turned the portrait cache off and got 0, so the portrait cache was blamed. That attribution is wrong. The game's own `BusinessLogoGenerator` logs the line, and the arms that counted it were the arms that generated business logos.

## Where the line comes from

Unity writes it when `AsyncGPUReadback.Request` gets a texture whose format fails `SystemInfo.IsFormatSupported(format, FormatUsage.ReadPixels)`. Only two methods in `BigAmbitions.dll` (Mac game and Mac rig) call `AsyncGPUReadback.Request`:

- `PortraitGenerator.CaptureScreenRenderAsync`. On the Mac it renders into `new RenderTexture(w, h, 24, GraphicsFormat.R8G8B8A8_SRGB)`, then runs `supportsAsyncGPUReadback` and `IsFormatSupported(..., ReadPixels)` before requesting. The portrait cache mirrors this body (`docs/reviews/2026-12-16-macos-build.md`). The rig log shows it used that path: `capture path RenderTexture(depth 24, GraphicsFormat 4), TextureFormat 4, device check FormatUsage 9`. GraphicsFormat 4 is R8G8B8A8_SRGB, not the format in the message.
- `BusinessLogoGenerator.RequestReadback`. It requests a readback of every logo render texture whenever `SystemInfo.supportsAsyncGPUReadback` is true. Those textures come from `RenderTexture.GetTemporary(w, h, 24)` and from descriptors copied from it. In a linear-color project on Metal, that default format is B8G8R8A8_SRGB. Unity refuses the request, logs the line, and `CompleteCapture` sees `request.hasError` and reads the same texture with `ReadPixels`. The logos come out right. Each `GenerateBusinessLogo` makes three requests (billboard, square downscale, wide sign), so each logo logs the line three times. The class is byte-identical on Windows 3682 and the Mac apart from method RVAs. On Windows the default format can be read back, so nothing fails there.

## Evidence that CP is not involved

- **The line appears without CP's portrait cache.** Earlier Mac rig logs carry it 3 times each (one logo): `persistent-city-rig-2026-11-24g-mac/flows/sf-e6a-mac-01/Player.log` has no City Performance line at all, and `persistent-city-rig-2026-11-29{c,d,e,f,g}-mac/*-Player-gate/full/Player.log` run CP 0.5.1 with `verified=False`, where the portrait cache is not installed.
- **The counts follow logo generation, not the gate.** The previous run used a new disposable character folder with no player logos. The 144 logo files that cleanup later removed (48 businesses × 3 sizes) have these mtimes: 114 at 13:50 (minimal forced city) and 30 at 13:52 (minimal forced reload). No logo file was written later. The forced arms ran first, so they paid for logo generation. Every later arm, including the portrait-off probe at 14:15, found the logos on disk and logged nothing.
- **The minimal forced log ends inside the logo queue.** Its last lines are this error, and 230 is not a multiple of three. The process stopped while queued logos were still rendering, which is why the reload had more to generate.
- **The portrait counts don't match.** The minimal forced trace shows `fresh_renders=1`, and each fresh render makes one readback. That cannot produce 230 lines.

## What changed

The portrait cache already renders and reads back like the Mac game. Its capture path stays as it is. Two changes:

1. **Logo readback check** (new option, on by default, `src/LogoReadback.cs`). A transpiler on `BusinessLogoGenerator.RequestReadback` replaces the one `SystemInfo.supportsAsyncGPUReadback` read that sets `PendingCapture.usesReadback` with `UsesReadback(renderTexture)`. That returns false only when the device supports async readback and `IsFormatSupported(texture.graphicsFormat, FormatUsage.ReadPixels)` is false. Unity applies the same test and fails exactly those requests. With `usesReadback` false, `PendingCapture.IsDone` is true at once and `CompleteCapture` takes the `ReadPixels` branch it already took after the failed request. The pixels are the same and the error line is gone. A readable format keeps the async request, which covers every logo on Windows. The check logs once per session when it first skips a texture and counts requests and skips in the trace (`logo_readback_requested=...; async_readbacks=N; skipped_unreadable=M`). Install requires the game version gate and refuses a changed body: the support read must happen once, be stored straight into `usesReadback`, and come before the one `AsyncGPUReadback.Request`. Install also refuses any foreign patch on the method (guard `logo-readback`, with no accepted owners). An exception inside the check keeps the game's value and turns the check off for the session.
2. **Portrait readback counters.** The trace line now ends `; readbacks=N; readback_failures=M`. The first failed portrait readback in a session also logs one CP line naming the render texture format and capture path. Unity's own message names no owner, so the next run can attribute a failure without a toggle A/B.

Not changed: the gate, the override marker, the foreign-patch guards for other features, `BackgroundSaves`' RLO district-save yield, and the vanilla game when the check is off or the gate is off.

## Offline checks

- `tests/Tests.csproj`: `CaptureReadbackPolicy` (no async support, check off, readable, unreadable, missing probe, failing probe).
- `tools/DetailCheck --vanilla` on the Windows reference set and both Mac folders. It runs the rewrite on the real `RequestReadback` and checks that it inserts exactly `ldarg.0; call UsesReadback` in place of the support read and leaves every other instruction alone. It also checks that four changed bodies refuse, that the gate-on install adds exactly one CP transpiler, and that gate off logs `Not active: logo readback check (game version gate off)`. `DefaultsChecks` covers the new `logoreadback` default.

None of this ran in Unity. Whether Metal's `IsFormatSupported(B8G8R8A8_SRGB, ReadPixels)` returns false on the rig is inferred from Unity's message, which reports that same check failing. The rig run below has to show it.

## Rig method

A fresh disposable character folder has no player logos, so the first load generates them. That is the case that used to log the line.

- Count `doesn't support ReadPixels usage on this platform` and `Async GPU readback failed` per Player.log. With the gate forced and both options on, expect 0, plus one `Logo readback check: this GPU cannot read back B8G8R8A8_SRGB logo textures` line, a non-zero `skipped_unreadable` in the trace, and logo files written to the disposable folder. Check that the signs and billboards show the logos.
- Portrait cache: `readback_failures=0` with `readbacks` at least `fresh_renders`, and the HUD and save portraits rendered.
- Red to green: an optional control load on another fresh copy with the gate off, or with only the logo readback check off, should show the line three times per generated logo. That is the game's own behavior, so it is not a CP regression.
