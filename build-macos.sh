#!/bin/bash
# Builds DuoSync.app for macOS into ./publish/ (self-contained: no .NET install needed to run it).
# Usage: ./build-macos.sh            (builds for this Mac's CPU)
#        ./build-macos.sh osx-x64    (Intel)   ./build-macos.sh osx-arm64 (Apple silicon)
set -euo pipefail
cd "$(dirname "$0")"

RID="${1:-}"
if [ -z "$RID" ]; then
  if [ "$(uname -m)" = "arm64" ]; then RID=osx-arm64; else RID=osx-x64; fi
fi

BIN="publish/$RID-bin"
APP="publish/DuoSync.app"
rm -rf "$BIN" "$BIN-cli" "$BIN-app" "$APP"

# publish each project on its own, then merge (one shared output folder makes the second publish remove the first's files)
dotnet publish src/DuoSync.Cli/DuoSync.Cli.csproj -c Release -r "$RID" --self-contained true -o "$BIN-cli" -p:DebugType=None -p:UseAppHost=true
dotnet publish src/DuoSync.App/DuoSync.App.csproj -c Release -r "$RID" --self-contained true -o "$BIN-app" -p:DebugType=None -p:UseAppHost=true
mkdir -p "$BIN"
cp -R "$BIN-cli/." "$BIN/"
cp -R "$BIN-app/." "$BIN/"
rm -rf "$BIN-cli" "$BIN-app"

mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp -R "$BIN/." "$APP/Contents/MacOS/"
for f in DuoSync duosync-cli; do [ -f "$BIN/$f" ] || { echo "Build output is missing $f"; exit 1; }; done
chmod +x "$APP/Contents/MacOS/DuoSync" "$APP/Contents/MacOS/duosync-cli"

# icon
ICONSET="publish/DuoSync.iconset"
rm -rf "$ICONSET"; mkdir -p "$ICONSET"
SRC=src/DuoSync.App/Assets/icon_1024.png
for s in 16 32 128 256 512; do
  sips -z $s $s "$SRC" --out "$ICONSET/icon_${s}x${s}.png" >/dev/null
  d=$((s*2)); sips -z $d $d "$SRC" --out "$ICONSET/icon_${s}x${s}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/DuoSync.icns"
rm -rf "$ICONSET"

cat > "$APP/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>DuoSync</string>
  <key>CFBundleDisplayName</key><string>DuoSync</string>
  <key>CFBundleIdentifier</key><string>com.duosync.app</string>
  <key>CFBundleVersion</key><string>1.0.0</string>
  <key>CFBundleShortVersionString</key><string>1.0.0</string>
  <key>CFBundleExecutable</key><string>DuoSync</string>
  <key>CFBundleIconFile</key><string>DuoSync.icns</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>LSMinimumSystemVersion</key><string>11.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSPrincipalClass</key><string>NSApplication</string>
</dict>
</plist>
PLIST

# ad-hoc signature so Gatekeeper lets it run on this Mac
codesign --force --deep --sign - "$APP" >/dev/null 2>&1 || true
rm -rf "$BIN"

echo
echo "Done: $APP"
echo "Drag it to /Applications. Command line tool: $APP/Contents/MacOS/duosync-cli help"
