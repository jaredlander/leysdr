#!/usr/bin/env bash
# SPDX-License-Identifier: Apache-2.0
# Builds what a person on Windows downloads: one folder, and a zip of it, holding the app, ley,
# leylined with the Swift and C runtimes it needs, the decoders and the licences. Nothing is
# installed; the folder runs from wherever it is unpacked (docs/guide/windows.md).
#
#   scripts/package-windows.sh         on Windows, in Git Bash; leaves windows/dist/
#
# The radio drivers are not in it: docs/guide/windows.md says where they come from.
set -euo pipefail
cd "$(dirname "$0")/.."
[[ "$(uname -s)" == MINGW* || "$(uname -s)" == MSYS* ]] || { echo "package-windows: run this on Windows, in Git Bash" >&2; exit 2; }

version="$(tr -d '[:space:]' < VERSION)"
name="Leyline-$version-windows-x64"
out="windows/dist/$name"
rm -rf "$out" "windows/dist/$name.zip"
mkdir -p "$out"

echo "==> app"
dotnet publish windows/Leyline.App -c Release -r win-x64 -p:DebugType=none -o "$out"

echo "==> leylined"
./scripts/fetch-plaintext-transport.sh
(cd engine && swift build -c release --product leylined)
cp "$(cygpath -u "$(cd engine && swift build -c release --show-bin-path)")/leylined.exe" "$out/"

echo "==> the Swift runtime"
runtime="$(dirname "$(command -v swiftCore.dll)")"
cp "$runtime"/*.dll "$out/"

echo "==> the C runtime"
vs="$("/c/Program Files (x86)/Microsoft Visual Studio/Installer/vswhere.exe" -latest -products '*' -property installationPath)"
crt=("$(cygpath -u "$vs")"/VC/Redist/MSVC/*/x64/Microsoft.VC*.CRT)
cp "${crt[-1]}"/*.dll "$out/"

echo "==> ley and the decoders"
# CI and a person's checkout stamp ley alike: the version, then the commit it was built from.
(cd go && GOBIN="$(cygpath -w "$PWD/bin")" go install \
  -ldflags "-X github.com/reflexive-labs/leysdr/go/internal/cli.Version=$version+$(git rev-parse --short HEAD)" ./cmd/...)
cp go/bin/ley.exe "$out/"
for manifest in decoders/*/manifest.json; do
  decoder="$(basename "$(dirname "$manifest")")"
  exe="$(sed -n 's/.*"executable"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$manifest" | head -1)"
  mkdir -p "$out/decoders/$decoder"
  cp "$manifest" "$out/decoders/$decoder/"
  cp "go/bin/$exe.exe" "$out/decoders/$decoder/"
done

echo "==> licences"
mkdir -p "$out/licenses"
cp LICENSE NOTICE "$out/licenses/"
cp engine/LICENSE "$out/licenses/leylined-GPL-3.0.txt"
cp third_party/licenses/*.txt "$out/licenses/"

(cd windows/dist && powershell -NoProfile -Command "Compress-Archive -Path '$name' -DestinationPath '$name.zip'")
du -sh "$out" "windows/dist/$name.zip"
