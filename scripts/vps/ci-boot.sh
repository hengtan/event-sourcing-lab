#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."

export LAB_DIR=/srv/lab LAB_PROXY_DIR=/srv/proxy
. scripts/vps/lib.sh
remote() { bash -c "$*"; }

say "Lay out $LAB_DIR as the deploy does (the sources, a console page, the image digests)"
sudo mkdir -p "$LAB_DIR/web" "$LAB_PROXY_DIR"
sudo chown -R "$(id -u):$(id -g)" "$LAB_DIR" "$LAB_PROXY_DIR"
ln -sfn "$PWD" "$LAB_DIR/app"
printf '<!doctype html><html lang="en"><title>Event Sourcing Lab</title><p>console placeholder</p></html>\n' > "$LAB_DIR/web/index.html"
if [ -n "${IMAGES_JSON:-}" ]; then
  for name in "${LAB_DEPLOY_IMAGES[@]}"; do
    ref=$(jq -r --arg n "$name" '.[$n] // empty' <<<"$IMAGES_JSON")
    [ -n "$ref" ] || { echo "the images job published no digest for $name" >&2; exit 1; }
    printf 'LAB_IMAGE_%s=%s\n' "$(tr '[:lower:]' '[:upper:]' <<<"$name")" "$ref"
  done > "$LAB_DIR/images.env"
  cat "$LAB_DIR/images.env"
fi

say "Secrets and settings"
ensure_secrets
ensure_study_auth

say "The front proxy the server already runs (proxy-caddy on the web network), signing with a local CA"
docker network inspect web >/dev/null 2>&1 || docker network create web >/dev/null
printf '{\n\tlocal_certs\n}\n' > "$LAB_PROXY_DIR/Caddyfile"
docker rm -f proxy-caddy >/dev/null 2>&1 || true
docker run -d --name proxy-caddy --network web -p 80:80 -p 443:443 -v "$LAB_PROXY_DIR/Caddyfile:/etc/caddy/Caddyfile" caddy:2-alpine >/dev/null
echo "127.0.0.1 $LAB_HOST" | sudo tee -a /etc/hosts >/dev/null

say "The edge runs as uid 65534, so the console and its Caddyfile must be readable by others"
edge_mounts_readable

say "Pull and start the stack"
if [ -f "$LAB_DIR/images.env" ]; then
  pull_images "$LAB_DIR/images.env" accounts-api identity transfers bff docs study ledger-migrate
fi
compose "up -d --remove-orphans --no-build"
wait_healthy

say "Every container runs hardened"
hardening_check

say "Split the ledger database roles and verify the book with the hardened ledger-migrate container, as the deploy does"
compose "--profile migrate run --rm -T ledger-migrate" | tee /tmp/vps-ledger-migrate.log
grep -qx "outcome: migrated" /tmp/vps-ledger-migrate.log
compose "--profile migrate run --rm -T ledger-migrate verify"

say "Seed the demo customers (SEED_DAYS=${SEED_DAYS:-60})"
seed_demo

say "Route the public host through the front proxy"
caddy_apply add
for _ in $(seq 1 30); do
  if docker exec proxy-caddy test -f /data/caddy/pki/authorities/local/root.crt; then break; fi
  sleep 1
done
docker exec proxy-caddy cat /data/caddy/pki/authorities/local/root.crt > "$LAB_DIR/local-root.crt"

say "Smoke against https://$LAB_HOST"
password=$(grep '^DEMO_PASSWORD=' "$LAB_DIR/.env" | cut -d= -f2-)
SSL_CERT_FILE="$LAB_DIR/local-root.crt" LAB_URL="https://$LAB_HOST" DEMO_PASSWORD="$password" scripts/smoke-public.sh

say "The Mongo health check keeps the mongosh logs out of the data volume"
if docker exec "$(docker ps -q --filter label=com.docker.compose.project=lab --filter label=com.docker.compose.service=mongo)" test -e /data/db/.mongodb; then
  echo "mongosh wrote /data/db/.mongodb, the health check runs with HOME pointing at the data volume" >&2
  exit 1
fi
echo "no .mongodb directory in /data/db"
