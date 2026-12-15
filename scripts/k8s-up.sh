#!/usr/bin/env bash
set -euo pipefail

. "$(dirname "$0")/k8s-cluster.sh"

for name in ledger fakebank agenttools; do
  docker build -q -f src/Services/Dockerfile --target "$name" -t "lab/$name:dev" . >/dev/null
  import_image "lab/$name:dev"
done

kubectl apply -k deploy/k8s
for name in fakebank ledger agenttools; do
  kubectl -n lab rollout status "deploy/$name" --timeout=180s
done
echo "cluster ready. export KUBECONFIG=$PWD/$kubeconfig"
