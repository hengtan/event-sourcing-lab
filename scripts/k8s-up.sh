#!/usr/bin/env bash
set -euo pipefail

. "$(dirname "$0")/k8s-cluster.sh"

dockerfile_of() {
  case "$1" in
    ledger) echo src/Services/Ledger/Lab.Ledger.Api/Dockerfile ;;
    fakebank) echo src/Services/FakeBank/Lab.FakeBank.Api/Dockerfile ;;
    agenttools) echo src/Services/AgentTools/Lab.AgentTools.Api/Dockerfile ;;
  esac
}
for name in ledger fakebank agenttools; do
  docker build -q -f "$(dockerfile_of "$name")" -t "lab/$name:dev" . >/dev/null
  import_image "lab/$name:dev"
done

kubectl apply -k deploy/k8s
for name in fakebank ledger agenttools; do
  kubectl -n lab rollout status "deploy/$name" --timeout=180s
done
echo "cluster ready. export KUBECONFIG=$PWD/$kubeconfig"
