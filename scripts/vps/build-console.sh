#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../.."

lock_hash() {
  if command -v shasum >/dev/null; then shasum -a 256 "$1/package-lock.json" | cut -d' ' -f1; else sha256sum "$1/package-lock.json" | cut -d' ' -f1; fi
}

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
for anchor in 'en/DEMO.md#e-mail-and-sign-up-in-the-demo' 'DEPLOY.md#e-mail-e-cadastro-na-demo'; do
  grep -rqF "$guide/$anchor" clients/web/dist/assets || { echo "console build is missing the demo guide link $anchor" >&2; exit 1; }
done
echo "console built in clients/web/dist"
