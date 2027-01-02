#!/usr/bin/env bash
set -euo pipefail

resolve_deb_version() {
  local ver="$1"
  if [[ "$ver" =~ ^([0-9]+\.[0-9]+\.[0-9]+)-([0-9A-Za-z.-]+)(\+.*)?$ ]]; then
    printf '%s~%s\n' "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}"
  elif [[ "$ver" =~ ^([0-9]+\.[0-9]+\.[0-9]+~[0-9A-Za-z.-]+)(\+.*)?$ ]]; then
    printf '%s\n' "${BASH_REMATCH[1]}"
  elif [[ "$ver" =~ ^([0-9]+\.[0-9]+\.[0-9]+)(\+.*)?$ ]]; then
    printf '%s\n' "${BASH_REMATCH[1]}"
  else
    printf '%s\n' "$ver"
  fi
}

normalize_app_payload_permissions() {
  local app_dir="$1"
  find "$app_dir" -type d -exec chmod 0755 {} +
  find "$app_dir" -type f -exec chmod 0644 {} +

  for bin in "$app_dir/DroidForge" "$app_dir/droidforge-cli" "$app_dir/createdump"; do
    if [[ -f "$bin" ]]; then
      chmod 0755 "$bin"
    fi
  done

  find "$app_dir" -maxdepth 2 -type f \( -name '*.so' -o -name '*.so.*' \) -exec chmod 0755 {} +
}

RUNTIME="${1:-linux-x64}"
VERSION="${2:-8.6.0}"
DEB_VERSION="$(resolve_deb_version "$VERSION")"
DEB_ARCH="amd64"
if [[ "$RUNTIME" == "linux-arm64" ]]; then DEB_ARCH="arm64"; fi

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT_ROOT="$REPO_ROOT/artifacts/release/$RUNTIME"
PUBLISH_DIR="$OUT_ROOT/publish"

if [[ -n "${DROIDFORGE_PREPUBLISHED_DIR:-}" ]]; then
  if [[ ! -d "$DROIDFORGE_PREPUBLISHED_DIR" ]]; then
    echo "DROIDFORGE_PREPUBLISHED_DIR does not exist: $DROIDFORGE_PREPUBLISHED_DIR" >&2
    exit 1
  fi
  SRC_ABS="$(cd "$DROIDFORGE_PREPUBLISHED_DIR" && pwd)"
  PUB_ABS="$(mkdir -p "$PUBLISH_DIR" && cd "$PUBLISH_DIR" && pwd)"
  rm -rf "$OUT_ROOT"/*.tar.gz "$OUT_ROOT"/*.deb "$OUT_ROOT/SHA256SUMS.txt"
  if [[ "$SRC_ABS" != "$PUB_ABS" ]]; then
    rm -rf "$PUBLISH_DIR"
    mkdir -p "$PUBLISH_DIR"
    cp -R "$SRC_ABS/"* "$PUBLISH_DIR/"
  fi
else
  rm -rf "$OUT_ROOT"
  mkdir -p "$PUBLISH_DIR"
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
fi

# Strip debug symbols before staging archives/.deb packages
find "$PUBLISH_DIR" -type f -name '*.pdb' -delete

# Always stage on a native POSIX filesystem (TMPDIR / /tmp) so chmod 0755/0644
# and dpkg-deb metadata permissions succeed even when REPO_ROOT is mounted via DrvFs (/mnt/*).
WORK_STAGE="$(mktemp -d "${TMPDIR:-/tmp}/droidforge-pkg.XXXXXX")"
trap 'rm -rf "$WORK_STAGE"' EXIT

TAR_STAGE="$WORK_STAGE/tar-stage"
mkdir -p "$TAR_STAGE"
cp -R "$PUBLISH_DIR/"* "$TAR_STAGE/"
cp "$REPO_ROOT/LICENSE" "$TAR_STAGE/LICENSE"
cp "$REPO_ROOT/THIRD-PARTY-NOTICES.md" "$TAR_STAGE/THIRD-PARTY-NOTICES.md"
normalize_app_payload_permissions "$TAR_STAGE"

# Keep normalized notices inside PUBLISH_DIR as well
cp "$REPO_ROOT/LICENSE" "$PUBLISH_DIR/LICENSE"
cp "$REPO_ROOT/THIRD-PARTY-NOTICES.md" "$PUBLISH_DIR/THIRD-PARTY-NOTICES.md"

# Portable tar.gz with deterministic root ownership and explicit POSIX permissions
tar --owner=0 --group=0 --numeric-owner -czf "$OUT_ROOT/DroidForge-$VERSION-$RUNTIME-portable.tar.gz" -C "$TAR_STAGE" .

# Debian .deb package
if command -v dpkg-deb >/dev/null 2>&1; then
  DEB_ROOT="$WORK_STAGE/deb-stage"
  mkdir -p "$DEB_ROOT/DEBIAN" "$DEB_ROOT/opt/droidforge" "$DEB_ROOT/usr/bin" \
           "$DEB_ROOT/usr/share/applications" "$DEB_ROOT/usr/share/icons/hicolor/256x256/apps" \
           "$DEB_ROOT/usr/share/doc/droidforge"

  cp -R "$TAR_STAGE/"* "$DEB_ROOT/opt/droidforge/"
  ln -sf /opt/droidforge/DroidForge "$DEB_ROOT/usr/bin/droidforge"
  if [[ -f "$DEB_ROOT/opt/droidforge/droidforge-cli" ]]; then
    ln -sf /opt/droidforge/droidforge-cli "$DEB_ROOT/usr/bin/droidforge-cli"
  fi
  cp "$REPO_ROOT/tools/packaging/linux/droidforge.desktop" "$DEB_ROOT/usr/share/applications/droidforge.desktop"
  cp "$REPO_ROOT/tools/packaging/icons/droidforge-256.png" "$DEB_ROOT/usr/share/icons/hicolor/256x256/apps/droidforge.png"
  cp "$REPO_ROOT/LICENSE" "$DEB_ROOT/usr/share/doc/droidforge/copyright"
  cp "$REPO_ROOT/THIRD-PARTY-NOTICES.md" "$DEB_ROOT/usr/share/doc/droidforge/THIRD-PARTY-NOTICES.md"
  sed -e "s/__VERSION__/$DEB_VERSION/g" -e "s/__DEB_ARCH__/$DEB_ARCH/g" \
    "$REPO_ROOT/tools/packaging/linux/DEBIAN/control.template" > "$DEB_ROOT/DEBIAN/control"

  find "$DEB_ROOT" -type d -exec chmod 0755 {} +
  find "$DEB_ROOT" -type f -exec chmod 0644 {} +
  normalize_app_payload_permissions "$DEB_ROOT/opt/droidforge"
  for maintainer_script in preinst postinst prerm postrm config; do
    if [[ -f "$DEB_ROOT/DEBIAN/$maintainer_script" ]]; then
      chmod 0755 "$DEB_ROOT/DEBIAN/$maintainer_script"
    fi
  done

  if command -v desktop-file-validate >/dev/null 2>&1; then
    desktop-file-validate "$DEB_ROOT/usr/share/applications/droidforge.desktop"
  fi

  dpkg-deb --build --root-owner-group "$DEB_ROOT" "$OUT_ROOT/droidforge_${DEB_VERSION}_${DEB_ARCH}.deb"
fi

(cd "$OUT_ROOT" && sha256sum DroidForge-* droidforge_* 2>/dev/null > SHA256SUMS.txt || true)
echo "Linux packaging complete (deb_version=$DEB_VERSION): $OUT_ROOT"
