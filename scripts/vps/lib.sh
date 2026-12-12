#!/usr/bin/env bash
set -euo pipefail

LAB_SSH="${LAB_SSH:-darktube}"
LAB_HOST="${LAB_HOST:-lab.mocktstudio.com}"
LAB_DIR="${LAB_DIR:-/srv/lab}"
LAB_PROXY_DIR="${LAB_PROXY_DIR:-/srv/proxy}"
LAB_MIN_AVAILABLE_MB="${LAB_MIN_AVAILABLE_MB:-7000}"

remote() { ssh -o ConnectTimeout=15 "$LAB_SSH" "$@"; }
say() { printf '\n== %s\n' "$*"; }

compose() { remote "cd $LAB_DIR/app/deploy/vps && docker compose --project-directory $LAB_DIR/app/deploy/vps --env-file $LAB_DIR/.env -p lab $*"; }

caddy_block() {
  cat <<BLOCK
# >>> lab (managed by scripts/deploy-vps.sh)
$LAB_HOST {
    reverse_proxy lab-edge:80 {
        flush_interval -1
        transport http {
            response_header_timeout 0
            dial_timeout 5s
        }
    }
}
# <<< lab
BLOCK
}

caddy_apply() {
  local mode="$1"
  remote "LAB_PROXY_DIR=$LAB_PROXY_DIR MODE=$mode BLOCK='$(caddy_block | base64 | tr -d '\n')' bash -s" <<'REMOTE'
set -euo pipefail
file="$LAB_PROXY_DIR/Caddyfile"
backup="$file.bak-lab-$(date +%Y%m%d%H%M%S)"
has=$(grep -c '^# >>> lab (managed' "$file" || true)
if [ "$MODE" = add ] && [ "$has" != 0 ]; then echo "caddy block already present"; exit 0; fi
if [ "$MODE" = remove ] && [ "$has" = 0 ]; then echo "caddy block not present"; exit 0; fi
cp -p "$file" "$backup"
if [ "$MODE" = add ]; then
  { printf '\n'; echo "$BLOCK" | base64 -d; } >> "$file"
else
  python3 - "$file" <<'PY'
import re, sys
p = sys.argv[1]
s = open(p).read()
s = re.sub(r"\n?# >>> lab \(managed.*?# <<< lab\n", "\n", s, flags=re.S)
open(p, "w").write(s)
PY
fi
if docker exec proxy-caddy caddy validate --config /etc/caddy/Caddyfile >/tmp/lab-caddy-validate.log 2>&1 && docker exec proxy-caddy caddy reload --config /etc/caddy/Caddyfile >>/tmp/lab-caddy-validate.log 2>&1; then
  echo "caddy $MODE ok (backup $backup)"
else
  cat /tmp/lab-caddy-validate.log
  cp -p "$backup" "$file"
  docker exec proxy-caddy caddy reload --config /etc/caddy/Caddyfile || true
  echo "caddy $MODE failed, Caddyfile rolled back" >&2
  exit 1
fi
REMOTE
}

ensure_study_auth() {
  remote "LAB_DIR=$LAB_DIR bash -s" <<'REMOTE'
set -euo pipefail
env_file="$LAB_DIR/.env"
touch "$env_file"; chmod 600 "$env_file"
if ! grep -q '^STUDY_BASIC_AUTH_HASH=' "$env_file"; then
  pw="$(openssl rand -base64 48 | tr -dc 'A-Za-z0-9' | head -c 28)"
  hash="$(PW="$pw" docker run --rm -e PW caddy:2-alpine sh -c 'caddy hash-password --plaintext "$PW"')"
  grep -q '^STUDY_BASIC_AUTH_USER=' "$env_file" || printf '%s=%s\n' STUDY_BASIC_AUTH_USER study >> "$env_file"
  sed -i '/^STUDY_BASIC_AUTH_PASSWORD=/d' "$env_file"
  printf 'STUDY_BASIC_AUTH_PASSWORD=%s\n' "$pw" >> "$env_file"
  printf "STUDY_BASIC_AUTH_HASH='%s'\n" "$hash" >> "$env_file"
  echo "study credentials created (variables STUDY_BASIC_AUTH_USER, STUDY_BASIC_AUTH_PASSWORD, STUDY_BASIC_AUTH_HASH in $env_file)"
else
  echo "study credentials already present"
fi
REMOTE
}

edge_health() {
  remote "docker exec lab-edge sh -c 'for s in bff identity accounts-api transfers; do wget -qO- -T 3 http://\$s:8080/health >/dev/null || exit 1; done; wget -qO /dev/null -T 3 http://docs:8080/docs/en/ || exit 1; wget -qO /dev/null -T 3 http://study:8080/estudo/ || exit 1'"
}

wait_healthy() {
  local tries=${1:-90}
  for _ in $(seq 1 "$tries"); do
    if edge_health 2>/dev/null; then echo "all services healthy"; return 0; fi
    sleep 3
  done
  echo "services did not become healthy in time" >&2
  compose ps >&2 || true
  return 1
}
