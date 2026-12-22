#!/usr/bin/env bash
# SPDX-License-Identifier: Apache-2.0
# Fetches grpc-swift-nio-transport at the version engine/Package.resolved pins into
# engine/.deps and removes its TLS, zlib and Network.framework halves, for a platform where
# swift-nio-ssl does not build: Windows (docs/design/windows.md, "The gRPC transport").
# engine/Package.swift uses the copy on Windows, and elsewhere when LEYLINE_PLAINTEXT_TRANSPORT=1,
# which is how Linux runs the engine's tests over it.
#
#   scripts/fetch-plaintext-transport.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dest="$root/engine/.deps/grpc-swift-nio-transport"
patch="$root/third_party/patches/grpc-swift-nio-transport-plaintext.patch"
url=https://github.com/grpc/grpc-swift-nio-transport.git

# The pin is three lines after its identity; tr is for a checkout with CRLF line endings.
version="$(tr -d '\r' < "$root/engine/Package.resolved" | grep -A 8 '"identity" : "grpc-swift-nio-transport"' \
  | sed -n 's/.*"version" : "\(.*\)".*/\1/p' | head -1 || true)"
[[ -n "$version" ]] || { echo "fetch-plaintext-transport: engine/Package.resolved has no grpc-swift-nio-transport pin; a build with the copy removes it: git checkout origin/main -- engine/Package.resolved" >&2; exit 1; }

stamp="$version $(git hash-object "$patch")"
if [[ -f "$dest/.stamp" && "$(cat "$dest/.stamp")" == "$stamp" ]]; then
  echo "grpc-swift-nio-transport $version (plaintext) is in place"
  exit 0
fi

rm -rf "$dest"
mkdir -p "$(dirname "$dest")"
git -c advice.detachedHead=false clone --quiet --depth 1 --config core.autocrlf=false --branch "$version" "$url" "$dest"
cd "$dest"
rm -rf Sources/CGRPCNIOTransportZlib Sources/GRPCNIOTransportHTTP2TransportServices Tests IntegrationTests \
  Sources/GRPCNIOTransportHTTP2Posix/NIOSSL+GRPC.swift \
  Sources/GRPCNIOTransportHTTP2Posix/ValidatedCertificateChain.swift \
  Sources/GRPCNIOTransportHTTP2Posix/Config+TLS.swift \
  Sources/GRPCNIOTransportCore/Compression/Zlib.swift
git apply --whitespace=nowarn "$patch"
rm -rf .git
printf '%s\n' "$stamp" > .stamp
echo "grpc-swift-nio-transport $version (plaintext) fetched"
