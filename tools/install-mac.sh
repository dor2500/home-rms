#!/usr/bin/env bash
set -euo pipefail

ARCH="$(uname -m)"
if [[ "$ARCH" == "arm64" ]]; then
  ASSET="HomeRmsController-macOS-osx-arm64.zip"
else
  ASSET="HomeRmsController-macOS-osx-x64.zip"
fi

echo "Fetching latest Home RMS Controller ($ASSET) from GitHub..."
URL="$(curl -fsSL https://api.github.com/repos/dor2500/home-rms/releases/latest | grep -o "\"browser_download_url\": *\"[^\"]*${ASSET}\"" | head -n1 | cut -d'"' -f4)"

if [[ -z "$URL" ]]; then
  echo "Error: Could not find $ASSET in latest GitHub release." >&2
  exit 1
fi

TMP_DIR="$(mktemp -d)"
trap 'rm -rf "$TMP_DIR"' EXIT

echo "Downloading $ASSET..."
curl -fL "$URL" -o "$TMP_DIR/controller.zip"

echo "Verifying SHA-256 against the release checksums.sha256..."
SUMS_URL="${URL%/*}/checksums.sha256"
curl -fsSL "$SUMS_URL" -o "$TMP_DIR/checksums.sha256" || { echo "Error: checksums.sha256 not found in the release; refusing to install an unverified download." >&2; exit 1; }
EXPECTED="$(awk -v a="$ASSET" '$2 == a || $2 == "*" a { print tolower($1); exit }' "$TMP_DIR/checksums.sha256")"
ACTUAL="$(shasum -a 256 "$TMP_DIR/controller.zip" | awk '{ print tolower($1) }')"
if [[ ! "$EXPECTED" =~ ^[0-9a-f]{64}$ || "$EXPECTED" != "$ACTUAL" ]]; then
  echo "Error: SHA-256 mismatch for $ASSET (expected ${EXPECTED:-none}, got $ACTUAL). Nothing was installed." >&2
  exit 1
fi
echo "SHA-256 verified."
unzip -q "$TMP_DIR/controller.zip" -d "$TMP_DIR/out"

echo "Installing HomeRmsController.app into /Applications..."
rm -rf /Applications/HomeRmsController.app
cp -R "$TMP_DIR/out/HomeRmsController.app" /Applications/HomeRmsController.app
chmod +x /Applications/HomeRmsController.app/Contents/MacOS/HomeRmsController
xattr -cr /Applications/HomeRmsController.app 2>/dev/null || true

echo "Installed! Launching Home RMS Controller..."
open /Applications/HomeRmsController.app
