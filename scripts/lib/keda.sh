#!/usr/bin/env bash

KEDA_VERSION=2.16.1
KEDA_SHA256=03b1fb1f6c450a171e5093301b9e9b7997e956d3e39e0bff2b8133af3cfeaf10

keda_manifest() {
  local dir file
  dir="$(git rev-parse --show-toplevel)/.k8s"
  file="$dir/keda-$KEDA_VERSION.yaml"
  mkdir -p "$dir"
  if [ ! -f "$file" ]; then
    curl -fsSL -o "$file.part" "https://github.com/kedacore/keda/releases/download/v$KEDA_VERSION/keda-$KEDA_VERSION.yaml"
    mv "$file.part" "$file"
  fi
  if ! echo "$KEDA_SHA256  $file" | shasum -a 256 -c - >/dev/null 2>&1; then
    rm -f "$file"
    echo "keda-$KEDA_VERSION.yaml does not match the pinned sha256" >&2
    return 1
  fi
  echo "$file"
}
