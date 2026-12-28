#!/usr/bin/env bash
# Generates the Windows x64 packages in artifacts/:
#   Setplecs-<version>-win-x64.zip          → per-user installer (Install.cmd) + self-contained application
#   Setplecs-<version>-win-x64.msi          → per-user MSI installer without the wizard (if wixl is available)
#   Setplecs.RdpProbe-<version>-win-x64.zip → RDP technical probe (H0)
# Works on Windows (Git Bash/WSL), macOS or Linux with the .NET 10 SDK.
# The MSI is generated with wixl (msitools): macOS `brew install msitools`, Debian/Ubuntu `apt install wixl`.
set -euo pipefail
cd "$(dirname "$0")/.."
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -1)
OUT=artifacts
rm -rf "$OUT/publish" "$OUT/package"
mkdir -p "$OUT/package"

dotnet publish src/Setplecs.App -c Release -r win-x64 --self-contained true -o "$OUT/publish/Setplecs" -nologo
dotnet publish tools/Setplecs.RdpProbe -c Release -r win-x64 --self-contained true -o "$OUT/publish/Setplecs.RdpProbe" -nologo
# The .pdb files are not distributed (they are kept in artifacts/publish for diagnostics).
PKG="$OUT/package/Setplecs-$VERSION-win-x64"
mkdir -p "$PKG"
rsync -a --exclude '*.pdb' --exclude '*.xml' "$OUT/publish/Setplecs/" "$PKG/Setplecs/"
cp installer/Install-Setplecs.ps1 installer/Uninstall-Setplecs.ps1 installer/Install.cmd installer/README.txt "$PKG/"

(cd "$OUT/package" && rm -f "../Setplecs-$VERSION-win-x64.zip" && zip -qr "../Setplecs-$VERSION-win-x64.zip" "Setplecs-$VERSION-win-x64")
# Per-user MSI: the file list is generated on each build from the published folder.
MSI="$OUT/Setplecs-$VERSION-win-x64.msi"
rm -f "$MSI"
if command -v wixl >/dev/null && command -v wixl-heat >/dev/null; then
  OBJ="$OUT/obj-msi"; rm -rf "$OBJ"; mkdir -p "$OBJ"
  (cd "$PKG" && find Setplecs -type f | LC_ALL=C sort) |
    wixl-heat -p Setplecs/ --directory-ref INSTALLDIR --component-group CG.App --var var.SourceDir --win64 > "$OBJ/app-files.wxs"
  wixl -a x64 -D Version="$VERSION" -D Win64=yes \
    -D SourceDir="$PWD/$PKG/Setplecs" -D IconFile="$PWD/src/Setplecs.App/Assets/brand/setplecs.ico" \
    -o "$MSI" installer/msi/Setplecs.wxs "$OBJ/app-files.wxs"
  # Check: the contents of the MSI are exactly the published folder.
  if command -v msiextract >/dev/null; then
    msiextract -C "$OBJ/extracted" "$MSI" >/dev/null
    diff -r "$OBJ/extracted/Programs/Setplecs" "$PKG/Setplecs" >/dev/null \
      && echo "MSI checked: $(find "$OBJ/extracted" -type f | wc -l | tr -d ' ') files identical to the published folder" \
      || { echo "ERROR: the contents of the MSI do not match the published folder" >&2; exit 1; }
  fi
else
  echo "WARNING: wixl is not installed; the MSI is not generated (macOS: brew install msitools)." >&2
fi

(cd "$OUT/publish" && rm -f "../Setplecs.RdpProbe-$VERSION-win-x64.zip" && zip -qr "../Setplecs.RdpProbe-$VERSION-win-x64.zip" Setplecs.RdpProbe -x '*.pdb')
(cd "$OUT" && shasum -a 256 *.zip $(ls *.msi 2>/dev/null) > SHA256SUMS.txt)
ls -lh "$OUT"/*.zip "$OUT"/*.msi 2>/dev/null
cat "$OUT/SHA256SUMS.txt"
