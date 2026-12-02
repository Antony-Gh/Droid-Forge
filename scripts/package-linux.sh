#!/usr/bin/env bash
set -euo pipefail

RUNTIME="${1:-linux-x64}"
VERSION="${2:-1.0.0}"
DEB_ARCH="amd64"
if [[ "$RUNTIME" == "linux-arm64" ]]; then DEB_ARCH="arm64"; fi

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT_ROOT="$REPO_ROOT/artifacts/release/$RUNTIME"
PUBLISH_DIR="$OUT_ROOT/publish"

rm -rf "$OUT_ROOT"
mkdir -p "$PUBLISH_DIR"

echo "Publishing DroidForge $VERSION for $RUNTIME..."
dotnet publish "$REPO_ROOT/src/DroidForge.Desktop/DroidForge.Desktop.csproj" \
  -c Release -r "$RUNTIME" --self-contained true \
  -p:Version="$VERSION" \
  -o "$PUBLISH_DIR"

cp "$REPO_ROOT/LICENSE" "$PUBLISH_DIR/LICENSE"
cp "$REPO_ROOT/THIRD-PARTY-NOTICES.md" "$PUBLISH_DIR/THIRD-PARTY-NOTICES.md"

# Portable tar.gz
tar -czf "$OUT_ROOT/DroidForge-$VERSION-$RUNTIME-portable.tar.gz" -C "$PUBLISH_DIR" .

# Debian .deb package
if command -v dpkg-deb >/dev/null 2>&1; then
  DEB_ROOT="$OUT_ROOT/deb-stage"
  mkdir -p "$DEB_ROOT/DEBIAN" "$DEB_ROOT/opt/droidforge" "$DEB_ROOT/usr/bin" \
           "$DEB_ROOT/usr/share/applications" "$DEB_ROOT/usr/share/icons/hicolor/256x256/apps" \
           "$DEB_ROOT/usr/share/doc/droidforge"
  cp -R "$PUBLISH_DIR/"* "$DEB_ROOT/opt/droidforge/"
  cp "$REPO_ROOT/LICENSE" "$DEB_ROOT/usr/share/doc/droidforge/copyright"
  cp "$REPO_ROOT/THIRD-PARTY-NOTICES.md" "$DEB_ROOT/usr/share/doc/droidforge/THIRD-PARTY-NOTICES.md"
  chmod +x "$DEB_ROOT/opt/droidforge/DroidForge"
  ln -sf /opt/droidforge/DroidForge "$DEB_ROOT/usr/bin/droidforge"
  cp "$REPO_ROOT/tools/packaging/linux/droidforge.desktop" "$DEB_ROOT/usr/share/applications/droidforge.desktop"
  cp "$REPO_ROOT/tools/packaging/icons/droidforge-256.png" "$DEB_ROOT/usr/share/icons/hicolor/256x256/apps/droidforge.png"
  sed -e "s/__VERSION__/$VERSION/g" -e "s/__DEB_ARCH__/$DEB_ARCH/g" \
    "$REPO_ROOT/tools/packaging/linux/DEBIAN/control.template" > "$DEB_ROOT/DEBIAN/control"

  dpkg-deb --build --root-owner-group "$DEB_ROOT" "$OUT_ROOT/droidforge_${VERSION}_${DEB_ARCH}.deb"
  rm -rf "$DEB_ROOT"
fi

(cd "$OUT_ROOT" && sha256sum DroidForge-* droidforge_* 2>/dev/null > SHA256SUMS.txt || true)
echo "Linux packaging complete: $OUT_ROOT"
