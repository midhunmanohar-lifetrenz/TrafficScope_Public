#!/usr/bin/env bash
# Builds shareable releases into ./dist
#   ./publish.sh         -> macOS Apple Silicon .dmg + Windows Setup.exe + Windows portable .zip
#   ./publish.sh mac     -> macOS only
#   ./publish.sh win     -> Windows only
# Signing: set CODESIGN_IDENTITY="Developer ID Application: ..." to sign the Mac app (ad-hoc otherwise).
# The app is trimmed (see TrafficScope.App.csproj). Every Mac build runs the hidden self-test inside the signed
# app (Tapline --self-test <dir>: window, proxy capture, inspector, HAR, Runner; no system changes) and stops
# if it fails; SELFTEST=0 skips it. Windows builds cannot run here: the release workflow runs their self-test.
# DIST=<folder> writes somewhere other than ./dist.
set -euo pipefail
cd "$(dirname "$0")"
TARGET="${1:-all}"
APPPROJ="TrafficScope.App/TrafficScope.App.csproj"
SETUPPROJ="TrafficScope.Setup/TrafficScope.Setup.csproj"
VERSION="$(sed -nE 's/.*<Version>(.*)<\/Version>.*/\1/p' Directory.Build.props | head -1)"
COMMON=(-c Release --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false)
# Only the app is trimmed; the installer (Setup) uses COM for shortcuts and stays as it is.
APPSIZE=(-p:PublishTrimmed=true)
DIST="${DIST:-dist}"
mkdir -p "$DIST"

# Runs the hidden self-test of a published app binary; the result file stays in $DIST/selftest-<name>/.
self_test() {
  local exe="$1" name="$2"
  [ "${SELFTEST:-1}" = "0" ] && { echo "    self-test skipped (SELFTEST=0)"; return 0; }
  local out="$DIST/selftest-$name"
  rm -rf "$out"
  if "$exe" --self-test "$out"; then echo "    self-test passed ($out/selftest-result.json)"
  else echo "    SELF-TEST FAILED: see $out/selftest-result.json" >&2; exit 1; fi
}

publish_win() {
  echo "==> Windows x64 $VERSION"
  rm -rf "$DIST/win-x64" "$DIST/win-setup"
  dotnet publish "$APPPROJ" "${COMMON[@]}" "${APPSIZE[@]}" -r win-x64 -o "$DIST/win-x64"
  mv -f "$DIST/win-x64/TrafficScope.exe" "$DIST/win-x64/Tapline.exe"   # the project keeps its old name, the program does not
  local payload; payload="$(cd "$DIST/win-x64" && pwd)/Tapline.exe"
  dotnet publish "$SETUPPROJ" "${COMMON[@]}" -r win-x64 -o "$DIST/win-setup" -p:PayloadPath="$payload"
  cp "$DIST/win-setup/TrafficScope-Setup.exe" "$DIST/Tapline-${VERSION}-Windows-Setup.exe"
  rm -f "$DIST/Tapline-${VERSION}-Windows-Portable.zip"
  (cd "$DIST/win-x64" && zip -q -9 "../Tapline-${VERSION}-Windows-Portable.zip" Tapline.exe)
  zip -q -9 "$DIST/Tapline-${VERSION}-Windows-Portable.zip" LICENSE THIRD-PARTY-NOTICES.md   # the licence of the Inter typeface has to come with it
  echo "    $DIST/Tapline-${VERSION}-Windows-Setup.exe"
  echo "    $DIST/Tapline-${VERSION}-Windows-Portable.zip"
  echo "    (the Windows self-test runs in the release workflow: Tapline.exe --self-test <dir>)"
}

publish_mac() {
  echo "==> macOS arm64 (Apple Silicon) $VERSION"
  rm -rf "$DIST/osx-arm64" "$DIST/Tapline.app"
  dotnet publish "$APPPROJ" "${COMMON[@]}" "${APPSIZE[@]}" -r osx-arm64 -o "$DIST/osx-arm64"
  local APP="$DIST/Tapline.app"
  mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
  cp "$DIST/osx-arm64/TrafficScope" "$APP/Contents/MacOS/Tapline"   # the project keeps its old name, the program does not
  chmod +x "$APP/Contents/MacOS/Tapline"
  cp "$DIST"/osx-arm64/*.dylib "$APP/Contents/MacOS/" 2>/dev/null || true
  cp TrafficScope.App/Resources/AppIcon.icns "$APP/Contents/Resources/AppIcon.icns"
  cp LICENSE THIRD-PARTY-NOTICES.md "$APP/Contents/Resources/"   # the licence of the Inter typeface has to come with it
  cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleName</key><string>Tapline</string>
  <key>CFBundleDisplayName</key><string>Tapline</string>
  <key>CFBundleIdentifier</key><string>com.lifetrenz.tapline</string>
  <key>CFBundleVersion</key><string>${VERSION}</string>
  <key>CFBundleShortVersionString</key><string>${VERSION}</string>
  <key>CFBundleExecutable</key><string>Tapline</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>LSApplicationCategoryType</key><string>public.app-category.developer-tools</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSHumanReadableCopyright</key><string>© 2026 Lifetrenz</string>
</dict></plist>
PLIST
  local SIGN_ID="${CODESIGN_IDENTITY:--}"
  codesign --force --deep --sign "$SIGN_ID" "$APP"
  codesign --verify --deep --strict "$APP" && echo "    signature OK (identity: $SIGN_ID)"
  self_test "$APP/Contents/MacOS/Tapline" osx-arm64

  local DMG="$DIST/Tapline-${VERSION}-macOS-AppleSilicon.dmg"
  rm -f "$DMG"
  local STAGE; STAGE="$(mktemp -d)"
  cp -R "$APP" "$STAGE/"
  ln -s /Applications "$STAGE/Applications"
  cat > "$STAGE/How to open Tapline.txt" <<TXT
Tapline (formerly TrafficScope) ${VERSION} for Mac (Apple Silicon: M1, M2, M3, M4 and later)

1. Drag Tapline into the Applications folder. If TrafficScope (the old name) is
   still there, quit it and move it to the Bin. Tapline keeps your settings.
2. Open Applications and double-click Tapline.
   macOS will say it cannot verify the developer, because this build is not yet
   signed with an Apple Developer ID. Click Done (not Move to Bin), then:
     System Settings > Privacy & Security > scroll down > "Tapline" was blocked
     > Open Anyway > enter your password > Open.
   You only need to do this once.
3. In Tapline press "Install certificate" and approve the macOS prompts. Coming from
   TrafficScope you are asked twice: for the new certificate and to remove the old one.
4. Switch on the apps to inspect, press Record, use the app, press Stop.

Tips
- Optional: Tools > Settings > Proxy permission stops the password prompt on Record/Stop.
- If Tapline ever quits while recording, open it again and press "Fix now"
  at the top right to switch your proxy off.
TXT
  # hdiutil create is deprecated on newer macOS and can fail with "Resource busy";
  # fall back to its replacement, diskutil image create.
  hdiutil create -quiet -volname "Tapline ${VERSION}" -srcfolder "$STAGE" -ov -format UDZO "$DMG" 2>/dev/null \
    || diskutil image create from --format UDZO --volumeName "Tapline ${VERSION}" "$STAGE" "$DMG"
  rm -rf "$STAGE"
  echo "    $DMG"
}

case "$TARGET" in
  win) publish_win ;;
  mac) publish_mac ;;
  all) publish_mac; publish_win ;;
  *) echo "usage: $0 [mac|win|all]"; exit 1 ;;
esac

(cd "$DIST" && shasum -a 256 Tapline-"${VERSION}"-* > "SHA256SUMS-${VERSION}.txt" && echo "==> checksums: $DIST/SHA256SUMS-${VERSION}.txt")
