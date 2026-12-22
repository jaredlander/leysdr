#!/usr/bin/env bash
# SPDX-License-Identifier: Apache-2.0
# Fetches the two Swift packages Windows needs changed into engine/.deps, at the versions
# engine/Package.resolved pins, and applies third_party/patches to them
# (docs/design/windows.md, "The gRPC transport"):
#
#   grpc-swift-nio-transport  without its TLS, zlib and Network.framework halves
#   swift-nio                 with a full socket buffer read as "wait", not as an error
#
# engine/Package.swift uses the copies on Windows, and elsewhere when LEYLINE_PATCHED_PACKAGES=1,
# which is how Linux runs the engine's tests over them.
#
#   scripts/fetch-patched-packages.sh
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"

# The version pinned for package $1. A build with the copies removes their pins from
# Package.resolved, so the committed file stands in for one that has lost them. The version is a
# few lines after the identity; tr is for a checkout with CRLF line endings.
pinned() {
  local from version
  for from in "cat $root/engine/Package.resolved" "git -C $root show HEAD:engine/Package.resolved"; do
    version="$($from | tr -d '\r' | grep -A 8 "\"identity\" : \"$1\"" | sed -n 's/.*"version" : "\(.*\)".*/\1/p' | head -1 || true)"
    if [[ -n "$version" ]]; then
      echo "$version"
      return
    fi
  done
  echo "fetch-patched-packages: engine/Package.resolved has no $1 pin; restore it with: git checkout origin/main -- engine/Package.resolved" >&2
  return 1
}

# fetch NAME URL PATCH [PATH...]: the paths are deleted before the patch is applied.
fetch() {
  local name="$1" url="$2" patch="$root/third_party/patches/$3" dest="$root/engine/.deps/$1" version stamp
  shift 3
  version="$(pinned "$name")"
  stamp="$version $(git hash-object "$patch")"
  if [[ -f "$dest/.stamp" && "$(cat "$dest/.stamp")" == "$stamp" ]]; then
    echo "$name $version (patched) is in place"
    return
  fi
  rm -rf "$dest"
  mkdir -p "$(dirname "$dest")"
  git -c advice.detachedHead=false clone --quiet --depth 1 --config core.autocrlf=false --branch "$version" "$url" "$dest"
  (
    cd "$dest"
    if (($#)); then rm -rf "$@"; fi
    git apply --whitespace=nowarn "$patch"
    rm -rf .git
    printf '%s\n' "$stamp" > .stamp
  )
  echo "$name $version (patched) fetched"
}

fetch grpc-swift-nio-transport https://github.com/grpc/grpc-swift-nio-transport.git grpc-swift-nio-transport-plaintext.patch \
  Sources/CGRPCNIOTransportZlib Sources/GRPCNIOTransportHTTP2TransportServices Tests IntegrationTests \
  Sources/GRPCNIOTransportHTTP2Posix/NIOSSL+GRPC.swift \
  Sources/GRPCNIOTransportHTTP2Posix/ValidatedCertificateChain.swift \
  Sources/GRPCNIOTransportHTTP2Posix/Config+TLS.swift \
  Sources/GRPCNIOTransportCore/Compression/Zlib.swift
fetch swift-nio https://github.com/apple/swift-nio.git swift-nio-windows-would-block.patch
