#!/usr/bin/env bash
set -euo pipefail

root="$(git rev-parse --show-toplevel)"
cd "$root"
. scripts/lib/keda.sh

kubeconform="${KUBECONFORM:-kubeconform}"
if ! command -v "$kubeconform" >/dev/null 2>&1; then
  echo "kubeconform not found. Install it or set KUBECONFORM=/path/to/kubeconform" >&2
  exit 2
fi

mkdir -p .k8s
python=python3
if ! python3 -c 'import yaml' 2>/dev/null; then
  python3 -m venv .k8s/venv >/dev/null
  .k8s/venv/bin/pip install -q pyyaml==6.0.2
  python=.k8s/venv/bin/python
fi

out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT

kubectl kustomize deploy/k8s > "$out/base.yaml"
kubectl kustomize deploy/k8s/scaling > "$out/scaling.yaml"
mkdir -p "$out/schemas"
echo "KEDA $KEDA_VERSION schemas: $("$python" scripts/k8s-check.py schemas "$(keda_manifest)" "$out/schemas")"

"$kubeconform" -strict -summary -kubernetes-version 1.31.5 \
  -schema-location default \
  -schema-location "$out/schemas/{{.ResourceKind}}_{{.ResourceAPIVersion}}.json" \
  "$out/base.yaml" "$out/scaling.yaml"

"$python" scripts/k8s-check.py invariants "$out/scaling.yaml"
echo "manifests are valid for Kubernetes 1.31.5 and KEDA $KEDA_VERSION, and no ScaledObject can pass the partition count"
