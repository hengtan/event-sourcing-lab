#!/usr/bin/env bash
set -euo pipefail
docker rm -f lab-k3s >/dev/null 2>&1 || true
rm -rf "$(git rev-parse --show-toplevel)/.k8s"
echo "cluster removed"
