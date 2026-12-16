#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."

lock_hash() { shasum -a 256 "$1/package-lock.json" | cut -d' ' -f1; }

ensure_deps() {
  local dir="$1" stamp="$1/node_modules/.lab-lock-sha256" want
  want=$(lock_hash "$dir")
  if [ -d "$dir/node_modules" ] && [ "$(cat "$stamp" 2>/dev/null || true)" = "$want" ]; then
    echo "$dir: node_modules matches package-lock.json"
    return
  fi
  echo "$dir: npm ci (node_modules missing or package-lock.json changed)"
  ( cd "$dir" && npm ci --silent --no-audit --no-fund )
  printf '%s\n' "$want" > "$stamp"
}

ensure_deps clients/typescript
ensure_deps clients/web
guide="https://github.com/hengtan/event-sourcing-lab/blob/main/docs"
( cd clients/web && VITE_LAB_COMMERCE=off \
    VITE_LAB_DOCS_URL=/docs/ \
    VITE_LAB_DEMO_GUIDE_URL="$guide/en/DEMO.md#e-mail-and-sign-up-in-the-demo" \
    VITE_LAB_DEMO_GUIDE_URL_PT="$guide/DEPLOY.md#e-mail-e-cadastro-na-demo" \
    npm run build --silent )
test -f clients/web/dist/index.html
grep -rqF 'e-mail-and-sign-up-in-the-demo' clients/web/dist/assets
echo "console built in clients/web/dist"
