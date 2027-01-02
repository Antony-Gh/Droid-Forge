#!/usr/bin/env bash
set -euo pipefail

RUNTIME="${1:-osx-arm64}"
VERSION="${2:-8.5.0}"
REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT_ROOT="$REPO_ROOT/artifacts/release/$RUNTIME"
PUBLISH_DIR="$OUT_ROOT/publish"
APP_BUNDLE="$OUT_ROOT/DroidForge.app"

rm -rf "$OUT_ROOT"
mkdir -p "$PUBLISH_DIR" "$APP_BUNDLE/Contents/MacOS" "$APP_BUNDLE/Contents/Resources"

echo "Publishing DroidForge $VERSION for $RUNTIME..."
dotnet publish "$REPO_ROOT/src/DroidForge.Desktop/DroidForge.Desktop.csproj" \
  -c Release -r "$RUNTIME" --self-contained true \
  -p:DebugType=none -p:DebugSymbols=false \
  -p:Version="$VERSION" \
  -o "$PUBLISH_DIR"

echo "Publishing droidforge-cli $VERSION for $RUNTIME..."
dotnet publish "$REPO_ROOT/src/DroidForge.Cli/DroidForge.Cli.csproj" \
  -c Release -r "$RUNTIME" --self-contained true \
  -p:DebugType=none -p:DebugSymbols=false \
  -p:Version="$VERSION" \
  -p:ErrorOnDuplicatePublishOutputFiles=false \
  -o "$PUBLISH_DIR"

# Strip any symbol files and separate runtime binaries/assemblies from non-executable bundle resources
find "$PUBLISH_DIR" -type f -name '*.pdb' -delete
cp -R "$PUBLISH_DIR/"* "$APP_BUNDLE/Contents/MacOS/"
# Relocate non-runtime resources/docs/tools out of Contents/MacOS into Contents/Resources for codesign compliance
find "$APP_BUNDLE/Contents/MacOS" -maxdepth 2 -type f \( -name '*.png' -o -name '*.ico' -o -name '*.md' -o -name '*.txt' -o -name 'LICENSE*' \) \
  -exec mv -f {} "$APP_BUNDLE/Contents/Resources/" \;
if [[ -d "$APP_BUNDLE/Contents/MacOS/tools" ]]; then
  mv -f "$APP_BUNDLE/Contents/MacOS/tools" "$APP_BUNDLE/Contents/Resources/tools"
fi

cp "$REPO_ROOT/LICENSE" "$APP_BUNDLE/Contents/Resources/LICENSE"
cp "$REPO_ROOT/THIRD-PARTY-NOTICES.md" "$APP_BUNDLE/Contents/Resources/THIRD-PARTY-NOTICES.md"
sed "s/__VERSION__/$VERSION/g" "$REPO_ROOT/tools/packaging/macos/Info.plist.template" > "$APP_BUNDLE/Contents/Info.plist"
cp "$REPO_ROOT/tools/packaging/icons/droidforge-512.png" "$APP_BUNDLE/Contents/Resources/droidforge.png"
chmod +x "$APP_BUNDLE/Contents/MacOS/DroidForge"
if [[ -f "$APP_BUNDLE/Contents/MacOS/droidforge-cli" ]]; then
  chmod +x "$APP_BUNDLE/Contents/MacOS/droidforge-cli"
fi

if [[ -n "${APPLE_DEVELOPER_ID:-}" ]]; then
  echo "Signing DroidForge.app with Developer ID..."
  codesign --deep --force --verify --verbose --options runtime \
    --entitlements "$REPO_ROOT/tools/packaging/macos/entitlements.plist" \
    --sign "$APPLE_DEVELOPER_ID" \
    "$APP_BUNDLE"
fi

DMG_PATH="$OUT_ROOT/DroidForge-$VERSION-$RUNTIME.dmg"
if command -v hdiutil >/dev/null 2>&1; then
  hdiutil create -volname "DroidForge" -srcfolder "$APP_BUNDLE" -ov -format UDZO "$DMG_PATH"
  if [[ -n "${APPLE_NOTARY_PROFILE:-}" ]]; then
    xcrun notarytool submit "$DMG_PATH" --keychain-profile "$APPLE_NOTARY_PROFILE" --wait
    xcrun stapler staple "$DMG_PATH"
  fi
else
  tar -czf "$OUT_ROOT/DroidForge-$VERSION-$RUNTIME.tar.gz" -C "$OUT_ROOT" "DroidForge.app"
fi

(cd "$OUT_ROOT" && shasum -a 256 DroidForge-* > SHA256SUMS.txt)
echo "macOS packaging complete: $OUT_ROOT"
