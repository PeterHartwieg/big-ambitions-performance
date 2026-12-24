#!/usr/bin/env bash
# Offline release checks for a build made by tools/build.sh. Never starts Unity and never writes the
# rig/dev marker: --force-unproven only simulates it inside the check process.
#   tools/release-checks.sh
# Inputs (environment, all optional):
#   CP_GAME_VERSION       proven game version string to check (default: the current one, as the game shows it)
#   CP_UNPROVEN_VERSION   a version string absent from the proof table (default: a made-up build string)
#   CP_MAC_GAME_MANAGED   scratch copy of the Mac game's Managed folder
#   CP_MAC_RIG_MANAGED    scratch copy of the Mac agent rig's Managed folder
#   DOTNET                dotnet executable
set -euo pipefail
repo="$(cd "$(dirname "$0")/.." && pwd)"
cd "$repo"
DOTNET="${DOTNET:-dotnet}"
version="${CP_GAME_VERSION:-Big Ambitions (Build 3682)}"
unproven="${CP_UNPROVEN_VERSION:-Big Ambitions (Build 0000 release-check unproven)}"
mac_game="${CP_MAC_GAME_MANAGED:-$HOME/Coding_Projects/.agent-logs/cp-mac-audit/managed-mac-game}"
mac_rig="${CP_MAC_RIG_MANAGED:-$HOME/Coding_Projects/.agent-logs/cp-mac-audit/managed-mac-rig}"
refs="build/refs"
dll="build/CityPerformance/CityPerformance.dll"
log_dir="$(mktemp -d "${TMPDIR:-/tmp}/cp-release-checks.XXXXXX")"
for path in "$refs/BigAmbitions.dll" "$dll" "$mac_game/BigAmbitions.dll" "$mac_rig/BigAmbitions.dll"; do
  [ -f "$path" ] || { echo "Missing $path (run tools/build.sh first; set CP_MAC_*_MANAGED for the Mac folders)" >&2; exit 2; }
done
"$DOTNET" build tools/DetailCheck -c Release --nologo -v q >/dev/null
"$DOTNET" build tools/SaveCheck -c Release --nologo -v q >/dev/null
detail=("$DOTNET" tools/DetailCheck/bin/Release/net10.0/DetailCheck.dll)
save=("$DOTNET" tools/SaveCheck/bin/Release/net10.0/SaveCheck.dll)

failed=0
run() { # run <label> <expected gate word> <command...>
  local label="$1" expect="$2"; shift 2
  local out="$log_dir/$(echo "$label" | tr -c 'A-Za-z0-9' '-').log"
  # A forced run must also log the override warning.
  if "$@" >"$out" 2>&1 && grep -q "gate=$expect" "$out" &&
     { [ "$expect" != forced ] || grep -q "WARNING: UNPROVEN GAME VERSION FORCED" "$out"; }; then
    echo "PASS $label ($(grep -E '^(ALL|PASS:? [0-9])' "$out" | tail -1))"
    # Evidence in the summary: the mod's gate line and, when forced, its warning.
    grep -m1 "^GATE gate=" "$out" | sed 's/^/  /'  || true
    grep -m1 "^GATE WARNING: UNPROVEN GAME VERSION FORCED" "$out" | sed 's/^/  /' || true
  else
    echo "FAIL $label (log: $out)"; tail -5 "$out"; failed=1
  fi
}

# Windows reference set on the proven version, without the override: the gate must be on.
for mode in --vanilla --refill-ownership --slider-labels --button-captions --cinematic --item-index; do
  run "Windows DetailCheck $mode" on "${detail[@]}" "$refs" "$dll" "$mode" --game-version "$version" --os windows
done
run "Windows SaveCheck --hooks" on "${save[@]}" "$refs" --hooks "$dll" --game-version "$version" --os windows

# Both Mac scratch folders on the proven version, without the override.
for managed in "$mac_game" "$mac_rig"; do
  name="$(basename "$managed")"
  run "macOS $name DetailCheck --vanilla" on "${detail[@]}" "$managed" "$dll" --vanilla --game-version "$version" --os macos
  run "macOS $name DetailCheck --item-index" on "${detail[@]}" "$managed" "$dll" --item-index --game-version "$version" --os macos
  run "macOS $name SaveCheck --hooks" on "${save[@]}" "$managed" --hooks "$dll" --game-version "$version" --os macos
done

# The proven version installs the behavior features without the override.
for os in windows macos; do
  managed="$refs"; [ "$os" = macos ] && managed="$mac_game"
  label="$os DetailCheck --vanilla on the proven version installs behavior features"
  out="$log_dir/proven-$os.log"
  if "${detail[@]}" "$managed" "$dll" --vanilla --game-version "$version" --os "$os" >"$out" 2>&1 &&
     grep -q "gate=on" "$out" && grep -q "proven windows=yes mac=yes -> on" "$out" &&
     ! grep -q "SKIP gate-on pass" "$out" && ! grep -q "WARNING: UNPROVEN GAME VERSION FORCED" "$out" &&
     grep -q "PASS gate on installs vanilla feature: PortraitCache" "$out"; then
    echo "PASS $label (gate=on)"
    grep -m1 "^GATE gate=" "$out" | sed 's/^/  /' || true
  else
    echo "FAIL $label (log: $out)"; tail -5 "$out"; failed=1
  fi
done

# An unproven version: off without the override (no behavior feature installs), forced with the warning by it.
for os in windows macos; do
  managed="$refs"; [ "$os" = macos ] && managed="$mac_game"
  label="$os DetailCheck --vanilla on an unproven version without --force-unproven"
  out="$log_dir/unproven-$os.log"
  if "${detail[@]}" "$managed" "$dll" --vanilla --game-version "$unproven" --os "$os" >"$out" 2>&1 &&
     grep -q "gate=off" "$out" && grep -q "SKIP gate-on pass" "$out" &&
     grep -q "PASS gate off: CP's main Harmony owner keeps only timing/trace hooks" "$out" &&
     ! grep -q "gate on installs vanilla feature" "$out"; then
    echo "PASS $label (gate=off, behavior features not installed)"
    grep -m1 "^GATE gate=" "$out" | sed 's/^/  /' || true
  else
    echo "FAIL $label (log: $out)"; tail -5 "$out"; failed=1
  fi
  run "$os DetailCheck --vanilla on an unproven version with --force-unproven" forced "${detail[@]}" "$managed" "$dll" --vanilla --game-version "$unproven" --os "$os" --force-unproven
  run "$os SaveCheck --hooks on an unproven version with --force-unproven" forced "${save[@]}" "$managed" --hooks "$dll" --game-version "$unproven" --os "$os" --force-unproven
done

# Package: the rig/dev marker never ships.
zip="$(ls build/CityPerformance-*.zip 2>/dev/null | head -1 || true)"
if [ -n "$zip" ] && python3 - "$zip" <<'PY'
import sys, zipfile, pathlib
names = zipfile.ZipFile(sys.argv[1]).namelist()
sys.exit(1 if any(pathlib.PurePosixPath(n).name == 'CityPerformance.force-unproven-game' for n in names) else 0)
PY
then echo "PASS package $(basename "$zip") has no CityPerformance.force-unproven-game"
else echo "FAIL package missing or carries CityPerformance.force-unproven-game"; failed=1
fi

echo "Logs: $log_dir"
exit "$failed"
