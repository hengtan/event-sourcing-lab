#!/usr/bin/env bash
set -euo pipefail

cd "$(git rev-parse --show-toplevel)"
cluster=lab-k3s
kubeconfig=.k8s/kubeconfig
image=rancher/k3s:v1.31.5-k3s1

set -a
[ -f .env ] && . ./.env
set +a
: "${AUTH_SIGNING_KEY:?set AUTH_SIGNING_KEY in .env}"

mkdir -p .k8s

if ! docker ps -a --format '{{.Names}}' | grep -qx "$cluster"; then
  docker run -d --name "$cluster" --privileged --tmpfs /run --tmpfs /var/run \
    -p 127.0.0.1:6443:6443 "$image" server \
    --disable traefik --disable metrics-server --disable servicelb \
    --tls-san 127.0.0.1 --write-kubeconfig-mode 644 >/dev/null
elif [ "$(docker inspect -f '{{.State.Running}}' "$cluster")" != "true" ]; then
  docker start "$cluster" >/dev/null
fi

until docker exec "$cluster" kubectl get nodes 2>/dev/null | grep -q " Ready"; do sleep 2; done
docker exec "$cluster" cat /etc/rancher/k3s/k3s.yaml > "$kubeconfig"
export KUBECONFIG="$PWD/$kubeconfig"

dockerfile_of() {
  case "$1" in
    ledger) echo src/Services/Ledger/Lab.Ledger.Api/Dockerfile ;;
    fakebank) echo src/Services/FakeBank/Lab.FakeBank.Api/Dockerfile ;;
    agenttools) echo src/Services/AgentTools/Lab.AgentTools.Api/Dockerfile ;;
  esac
}
for name in ledger fakebank agenttools; do
  docker build -q -f "$(dockerfile_of "$name")" -t "lab/$name:dev" . >/dev/null
  docker save "lab/$name:dev" | docker exec -i "$cluster" ctr -n k8s.io images import - >/dev/null
done

kubectl apply -f deploy/k8s/namespace.yaml >/dev/null
kubectl -n lab create secret generic lab-secrets \
  --from-literal=AUTH_SIGNING_KEY="$AUTH_SIGNING_KEY" \
  --from-literal=BANK_API_KEY="${BANK_API_KEY:-dev-bank-key}" \
  --from-literal=BANK_WEBHOOK_SECRET="${BANK_WEBHOOK_SECRET:-dev-webhook-secret}" \
  --dry-run=client -o yaml | kubectl apply -f - >/dev/null
kubectl apply -k deploy/k8s
for name in fakebank ledger agenttools; do
  kubectl -n lab rollout status "deploy/$name" --timeout=180s
done
echo "cluster ready. export KUBECONFIG=$PWD/$kubeconfig"
