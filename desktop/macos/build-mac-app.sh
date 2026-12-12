#!/usr/bin/env bash
set -euo pipefail

# Build & bundle WorkFunny.app + DMG + ZIP for macOS (arm64 or x64).
# Usage: bash desktop/macos/build-mac-app.sh [arm64|x64]

ARCH="${1:-arm64}"
if [[ "$ARCH" == "arm64" ]]; then
  DOTNET_RID="osx-arm64"
  SWIFT_ARCH="arm64"
elif [[ "$ARCH" == "x64" || "$ARCH" == "x86_64" ]]; then
  ARCH="x64"
  DOTNET_RID="osx-x64"
  SWIFT_ARCH="x86_64"
else
  echo "Unsupported ARCH: $ARCH (expected arm64 or x64)" >&2
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
DESKTOP_DIR="$REPO_ROOT/desktop"
OUT_ROOT="$DESKTOP_DIR/dist/macos-$ARCH"
APP_BUNDLE="$OUT_ROOT/WorkFunny.app"
VERSION="${WORKFUNNY_VERSION:-3.2.27}"

echo "==> [1/6] Building Vue 3 UI (desktop/ui)..."
pushd "$DESKTOP_DIR/ui" >/dev/null
pnpm install --frozen-lockfile
NODE_OPTIONS="--max-old-space-size=6144" pnpm run build
popd >/dev/null

echo "==> [2/6] Publishing .NET 10 Engine Daemon ($DOTNET_RID)..."
DAEMON_OUT="$OUT_ROOT/daemon-publish"
rm -rf "$OUT_ROOT"
mkdir -p "$DAEMON_OUT"
dotnet publish "$DESKTOP_DIR/src/WorkFunny.Engine.Daemon/WorkFunny.Engine.Daemon.csproj" \
  -c Release \
  -r "$DOTNET_RID" \
  --self-contained true \
  -p:PublishSingleFile=false \
  -o "$DAEMON_OUT"

# Pin official ripgrep 14.1.1 by architecture. Do not copy `command -v rg`
# (macos-15 arm64 runners otherwise drop an arm64 rg into an osx-x64 bundle).
RG_VERSION="14.1.1"
case "$ARCH" in
  arm64)
    RG_ASSET="ripgrep-${RG_VERSION}-aarch64-apple-darwin.tar.gz"
    RG_SHA256="24ad76777745fbff131c8fbc466742b011f925bfa4fffa2ded6def23b5b937be"
    ;;
  x64)
    RG_ASSET="ripgrep-${RG_VERSION}-x86_64-apple-darwin.tar.gz"
    RG_SHA256="fc87e78f7cb3fea12d69072e7ef3b21509754717b746368fd40d88963630e2b3"
    ;;
esac
RG_URL="https://github.com/BurntSushi/ripgrep/releases/download/${RG_VERSION}/${RG_ASSET}"
RG_TMP="$(mktemp -d)"
curl -fsSL "$RG_URL" -o "$RG_TMP/$RG_ASSET"
printf '%s  %s\n' "$RG_SHA256" "$RG_ASSET" > "$RG_TMP/rg.sha256"
( cd "$RG_TMP" && shasum -a 256 -c rg.sha256 )
tar -xzf "$RG_TMP/$RG_ASSET" -C "$RG_TMP"
RG_BIN="$(find "$RG_TMP" -type f -name rg | head -n 1)"
if [[ -z "$RG_BIN" ]]; then
  echo "ripgrep binary not found in $RG_ASSET" >&2
  exit 1
fi
mkdir -p "$DAEMON_OUT/runtimes/$DOTNET_RID/native"
cp -f "$RG_BIN" "$DAEMON_OUT/runtimes/$DOTNET_RID/native/rg"
chmod +x "$DAEMON_OUT/runtimes/$DOTNET_RID/native/rg"
rm -rf "$RG_TMP"
echo "    Bundled ripgrep ${RG_VERSION} for ${DOTNET_RID}"

echo "==> [3/6] Smoke-checking published .NET Engine Daemon..."
if [[ "$(uname -m)" == "$SWIFT_ARCH" ]]; then
  "$DAEMON_OUT/WorkFunny.Engine.Daemon" --self-check
fi

echo "==> [4/6] Compiling Swift AppKit + WKWebView shell ($SWIFT_ARCH)..."
pushd "$SCRIPT_DIR/WorkFunnyMac" >/dev/null
swift build -c release --arch "$SWIFT_ARCH"
SWIFT_BIN="$(swift build -c release --arch "$SWIFT_ARCH" --show-bin-path)/WorkFunnyMac"
popd >/dev/null

echo "==> [5/6] Assembling WorkFunny.app bundle..."
mkdir -p "$APP_BUNDLE/Contents/MacOS"
mkdir -p "$APP_BUNDLE/Contents/Resources/daemon"
mkdir -p "$APP_BUNDLE/Contents/Resources/wwwroot"

cp -f "$SWIFT_BIN" "$APP_BUNDLE/Contents/MacOS/WorkFunnyMac"
chmod +x "$APP_BUNDLE/Contents/MacOS/WorkFunnyMac"
cp -f "$SCRIPT_DIR/Info.plist" "$APP_BUNDLE/Contents/Info.plist"
cp -R "$DAEMON_OUT/." "$APP_BUNDLE/Contents/Resources/daemon/"
chmod +x "$APP_BUNDLE/Contents/Resources/daemon/WorkFunny.Engine.Daemon"
cp -R "$DESKTOP_DIR/ui/dist/." "$APP_BUNDLE/Contents/Resources/wwwroot/"

# Fail closed before codesign. Every Mach-O must contain $SWIFT_ARCH.
# LC_BUILD_VERSION minos and LC_VERSION_MIN_MACOSX version, when present, must be
# major*100+minor <= 1400. A binary with neither load command is rejected.
assert_macho_baseline() {
  local bundle="$1"
  local required_arch="$2"
  local failed=0
  local bin file_desc archs otool_out verdict

  while IFS= read -r -d '' bin; do
    file_desc="$(file -b "$bin" 2>/dev/null || true)"
    if [[ "$file_desc" != *"Mach-O"* ]]; then
      continue
    fi

    archs="$(lipo -archs "$bin" 2>/dev/null || true)"
    if [[ " $archs " != *" $required_arch "* ]]; then
      echo "MACH-O ARCH FAIL: $bin archs=[$archs] need $required_arch" >&2
      failed=1
    fi

    otool_out="$(otool -l "$bin" 2>/dev/null || true)"
    verdict="$(printf '%s\n' "$otool_out" | awk '
      function check(ver,    parts, n, major, minor, packed) {
        n = split(ver, parts, ".")
        major = parts[1] + 0
        minor = (n >= 2 ? parts[2] + 0 : 0)
        packed = major * 100 + minor
        seen = 1
        if (packed > 1400) bad = 1
      }
      /cmd LC_BUILD_VERSION/ { mode = "build"; next }
      /cmd LC_VERSION_MIN_MACOSX/ { mode = "vermin"; next }
      /^Load command/ { mode = "" }
      mode == "build" && $1 == "minos" { check($2); next }
      mode == "vermin" && $1 == "version" { check($2); next }
      END {
        if (!seen || bad) print "fail"
        else print "ok"
      }
    ')"
    if [[ "$verdict" != "ok" ]]; then
      echo "MACH-O MINOS FAIL: $bin (need a minos/version <= 14.0; neither load command is a failure)" >&2
      failed=1
    fi
  done < <(find "$bundle" -type f -print0)

  if [[ "$failed" -ne 0 ]]; then
    echo "Mach-O baseline gate failed for $bundle" >&2
    exit 1
  fi
}

# Ad-hoc sign so Apple Silicon macOS allows local execution cleanly after quarantine removal
echo "==> [6/6] Mach-O arch/minos gate, then code signing and packaging..."
assert_macho_baseline "$APP_BUNDLE" "$SWIFT_ARCH"
codesign --force --deep --sign - "$APP_BUNDLE"
codesign --verify --deep --strict "$APP_BUNDLE"

cat > "$OUT_ROOT/README-macOS首次打开说明.txt" <<'EOF'
WorkFunny macOS 测试版首次打开说明
========================================

本安装包仅支持 macOS 14 Sonoma 及以上（Apple Silicon 推荐原生 arm64 包）。

1. 将 WorkFunny.app 拖入「应用程序」(Applications) 文件夹。
2. 由于当前测试版尚未完成 Apple 开发者公证，首次双击若提示“无法验证开发者”或“应用已损坏”，
   请打开 macOS「终端」(Terminal) 执行以下一条命令即可正常打开：

   xattr -cr /Applications/WorkFunny.app

3. 如测试中遇到任何问题，请将以下目录中的日志打包发给研发团队：
   ~/Library/Logs/WorkFunny/
EOF

ZIP_PATH="$OUT_ROOT/WorkFunny-${VERSION}-macOS-${ARCH}.zip"
(cd "$OUT_ROOT" && zip -r -y "$ZIP_PATH" "WorkFunny.app" "README-macOS首次打开说明.txt" >/dev/null)

DMG_STAGING="$OUT_ROOT/dmg-staging"
mkdir -p "$DMG_STAGING"
cp -R "$APP_BUNDLE" "$DMG_STAGING/"
cp -f "$OUT_ROOT/README-macOS首次打开说明.txt" "$DMG_STAGING/"
ln -s /Applications "$DMG_STAGING/Applications"

DMG_PATH="$OUT_ROOT/WorkFunny-${VERSION}-macOS-${ARCH}.dmg"
hdiutil create -volname "WorkFunny ${VERSION}" -srcfolder "$DMG_STAGING" -ov -format UDZO "$DMG_PATH"

echo "==> Done!"
echo "    ZIP: $ZIP_PATH"
echo "    DMG: $DMG_PATH"
