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
VERSION="${WORKFUNNY_VERSION:-3.2.13}"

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

# Bundle Homebrew ripgrep if available so rg_search works out of the box
if command -v rg >/dev/null 2>&1; then
  RG_SRC="$(command -v rg)"
  mkdir -p "$DAEMON_OUT/runtimes/$DOTNET_RID/native"
  cp -f "$RG_SRC" "$DAEMON_OUT/runtimes/$DOTNET_RID/native/rg"
  chmod +x "$DAEMON_OUT/runtimes/$DOTNET_RID/native/rg"
  echo "    Bundled ripgrep from $RG_SRC"
fi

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

# Ad-hoc sign so Apple Silicon macOS allows local execution cleanly after quarantine removal
echo "==> [6/6] Code signing and packaging DMG + ZIP..."
codesign --force --deep --sign - "$APP_BUNDLE"
codesign --verify --deep --strict "$APP_BUNDLE"

cat > "$OUT_ROOT/README-macOS首次打开说明.txt" <<'EOF'
WorkFunny macOS 测试版首次打开说明
========================================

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
