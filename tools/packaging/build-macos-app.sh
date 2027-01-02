#!/usr/bin/env bash
# Builds KubeKeel.app from an osx-arm64 or osx-x64 publish of KubeKeel, signs it, notarizes it and zips it.
#
#   tools/packaging/build-macos-app.sh <publish dir> <version> <rid> <output dir>
#
# What it does about Gatekeeper depends on the environment:
#   MACOS_SIGN_IDENTITY   a "Developer ID Application: ..." identity (or its SHA-1) in the keychain. Without it the
#                         app is signed ad hoc: it runs, but a downloaded copy needs Open Anyway.
#   and, to have Apple notarize the signed app, either
#   NOTARY_PROFILE        a profile saved with `xcrun notarytool store-credentials`, or
#   NOTARY_KEY, NOTARY_KEY_ID, NOTARY_ISSUER_ID   an App Store Connect API key: the .p8's path, its ID and issuer
#
# Run by .github/workflows/dotnet-desktop.yml; docs/macos-signing.md has the setup, and how to run it locally.
set -euo pipefail

publish="${1:?publish directory}"
version="${2:?version}"
rid="${3:?osx-arm64 or osx-x64}"
out="${4:?output directory}"

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
identity="${MACOS_SIGN_IDENTITY:-}"

notary=()
if [[ -n "${NOTARY_PROFILE:-}" ]]; then
  notary=(--keychain-profile "$NOTARY_PROFILE")
elif [[ -n "${NOTARY_KEY:-}" ]]; then
  notary=(--key "$NOTARY_KEY" --key-id "${NOTARY_KEY_ID:?}" --issuer "${NOTARY_ISSUER_ID:?}")
fi
if [[ ${#notary[@]} -gt 0 && -z "$identity" ]]; then
  echo "error: notarizing needs MACOS_SIGN_IDENTITY: Apple rejects an ad-hoc signature" >&2
  exit 1
fi

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
app="$work/KubeKeel.app"

# ---------- files ----------
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" "$out"
cp -R "$publish/." "$app/Contents/MacOS/"
chmod +x "$app/Contents/MacOS/KubeKeel"

# codesign only accepts code in Contents/MacOS, and takes folders with a dot in their name (wwwroot's
# _content/KubeKeel.UI) for nested bundles, so the web assets go in Contents/Resources, where the app looks for them
# (Program.WebRoot)
mv "$app/Contents/MacOS/wwwroot" "$app/Contents/Resources/wwwroot"

# anything else that would trip codesign the same way: fail here with a clear message
dotted="$(find "$app/Contents/MacOS" -mindepth 1 -type d -name '*.*')"
if [[ -n "$dotted" ]]; then
  echo "error: folders with a dot in Contents/MacOS (codesign reads them as bundles): $dotted" >&2
  exit 1
fi

# macOS ignores the window icon file; the bundle's .icns is what the Dock and Finder show
icon="$repo/src/KubeKeel.Desktop/appicon.png"
iconset="$work/AppIcon.iconset"
mkdir -p "$iconset"
for size in 16 32 64 128 256; do
  sips -z $size $size "$icon" --out "$iconset/icon_${size}x${size}.png" > /dev/null
done
for size in 16 32 64 128; do
  sips -z $((size * 2)) $((size * 2)) "$icon" --out "$iconset/icon_${size}x${size}@2x.png" > /dev/null
done
iconutil -c icns "$iconset" -o "$app/Contents/Resources/AppIcon.icns"

# CFBundleShortVersionString must be numeric, so drop any -ci suffix
cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>KubeKeel</string>
  <key>CFBundleDisplayName</key><string>KubeKeel</string>
  <key>CFBundleIdentifier</key><string>com.putridparrot.kubekeel</string>
  <key>CFBundleExecutable</key><string>KubeKeel</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleVersion</key><string>${version}</string>
  <key>CFBundleShortVersionString</key><string>${version%%-*}</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
PLIST

# ---------- signature ----------
if [[ -n "$identity" ]]; then
  # Inside out: everything beside the executable, then the bundle (which signs the executable, the only one that gets
  # the entitlements). Not --deep, which Apple advises against for signing. The timestamp keeps the signature valid
  # after the certificate expires; each one is a request to Apple, hence several at a time.
  sign=(codesign --force --timestamp --options runtime --sign "$identity")
  find "$app/Contents/MacOS" -type f ! -path "$app/Contents/MacOS/KubeKeel" -print0 |
    xargs -0 -n 8 -P 6 "${sign[@]}"
  "${sign[@]}" --entitlements "$here/macos/entitlements.plist" "$app"
else
  # without any signature, Apple Silicon Macs report a downloaded app as "damaged"
  echo "MACOS_SIGN_IDENTITY isn't set: signing ad hoc, so a downloaded copy will need Open Anyway"
  codesign --force --deep --sign - "$app"
fi
codesign --verify --deep --strict --verbose=2 "$app"

# ---------- notarization ----------
if [[ ${#notary[@]} -gt 0 ]]; then
  ditto -c -k --keepParent "$app" "$work/notarize.zip"
  # notarytool can exit 0 for a rejected app, so go by the status it reports
  result="$work/notary.plist"
  xcrun notarytool submit "$work/notarize.zip" "${notary[@]}" --wait --timeout 30m --output-format plist > "$result" ||
    { cat "$result" >&2; exit 1; }
  id="$(plutil -extract id raw "$result")"
  status="$(plutil -extract status raw "$result" || true)"
  echo "Notarization $id: $status"
  if [[ "$status" != "Accepted" ]]; then
    xcrun notarytool log "$id" "${notary[@]}" >&2 || true
    exit 1
  fi
  # staple the ticket to the app, so it opens without asking Apple (offline, say), then check as Gatekeeper would
  xcrun stapler staple "$app"
  xcrun stapler validate "$app"
  spctl --assess --type execute --verbose=2 "$app"
else
  echo "No notary credentials: not notarized"
fi

# ditto keeps the bundle's permissions, structure and extended attributes (the signatures of the .dlls are in those),
# which a plain zip can lose
ditto -c -k --keepParent "$app" "$out/KubeKeel-${version}-${rid}.zip"
echo "Built $out/KubeKeel-${version}-${rid}.zip"
