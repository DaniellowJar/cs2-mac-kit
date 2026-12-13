#!/usr/bin/env bash
# Builds "Cities Skylines II.app" (the launcher) and installs it into /Applications.
# Usage (from setup.sh): build.sh <game folder> <art folder>; the art is taken from the player's own game files.
set -euo pipefail
HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=${1:?game folder}; ART=${2:?art folder}
OUT=${OUT:-"/Applications/Cities Skylines II.app"}
TMP=$(mktemp -d)
APP="$TMP/Cities Skylines II.app"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

printf 'enum KitConfig { static let root = "%s" }\n' "$ROOT" > "$TMP/KitConfig.swift"
swiftc -O -target arm64-apple-macos13 -framework AppKit -o "$APP/Contents/MacOS/CS2Launcher" "$HERE/main.swift" "$TMP/KitConfig.swift"
cp "$ART/AppIcon.icns" "$APP/Contents/Resources/AppIcon.icns"
cp "$ART/GameLogo.svg" "$APP/Contents/Resources/GameLogo.svg"
sips -s format jpeg -s formatOptions 82 -Z 1760 "$ART/Background2.jpg" --out "$APP/Contents/Resources/Background.jpg" >/dev/null

cat > "$APP/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>Cities: Skylines II</string>
  <key>CFBundleDisplayName</key><string>Cities: Skylines II</string>
  <key>CFBundleIdentifier</key><string>local.cs2port.launcher</string>
  <key>CFBundleExecutable</key><string>CS2Launcher</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>1.0</string>
  <key>CFBundleVersion</key><string>1</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.simulation-games</string>
  <key>LSMinimumSystemVersion</key><string>13.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSRemovableVolumesUsageDescription</key><string>The game is stored on your external drive.</string>
</dict></plist>
PLIST

xattr -cr "$APP"
codesign -f -s - "$APP"
rm -rf "$OUT"; ditto "$APP" "$OUT"; rm -rf "$TMP"
touch "$OUT"; /System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister -f "$OUT"
echo "installed: $OUT"
