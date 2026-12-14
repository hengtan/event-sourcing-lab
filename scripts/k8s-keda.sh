#!/usr/bin/env bash
set -euo pipefail

. "$(dirname "$0")/k8s-cluster.sh"
. "$(dirname "$0")/lib/keda.sh"

keda_manifest >/dev/null
kubectl apply --server-side --force-conflicts -f "$(keda_manifest)" >/dev/null
for name in keda-operator keda-metrics-apiserver keda-admission; do
  kubectl -n keda rollout status "deploy/$name" --timeout=300s
done

for name in antifraud invoices; do
  docker build -q -f src/Services/Checkout/Dockerfile --target "$name" -t "lab/$name:dev" . >/dev/null
  import_image "lab/$name:dev"
done
for name in apache/kafka:3.8.0 postgres:16; do
  docker image inspect "$name" >/dev/null 2>&1 || docker pull -q "$name" >/dev/null
  import_image "$name"
done

if ! kubectl -n lab get secret lab-scaling-secrets >/dev/null 2>&1; then
  kubectl -n lab create secret generic lab-scaling-secrets \
    --from-literal=POSTGRES_PASSWORD="$(openssl rand -hex 24)" >/dev/null
fi

kubectl apply -k deploy/k8s/scaling
for name in kafka postgres antifraud invoices; do
  kubectl -n lab rollout status "deploy/$name" --timeout=300s
done
kubectl -n lab get scaledobject
echo "keda ready. export KUBECONFIG=$PWD/$kubeconfig"
