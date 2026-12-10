#!/usr/bin/env bash
set -euo pipefail

mode="${1:---staged}"
root="$(git rev-parse --show-toplevel)"
cd "$root"

patterns=(
  '-----BEGIN (RSA |EC |DSA |OPENSSH |PGP )?PRIVATE KEY-----'
  'AKIA[0-9A-Z]{16}'
  'ASIA[0-9A-Z]{16}'
  'sk_live_[0-9A-Za-z]{16,}'
  'rk_live_[0-9A-Za-z]{16,}'
  'ghp_[0-9A-Za-z]{36}'
  'github_pat_[0-9A-Za-z_]{40,}'
  'xox[baprs]-[0-9A-Za-z-]{10,}'
  'AIza[0-9A-Za-z_-]{35}'
  'https://hooks\.slack\.com/services/T[0-9A-Z]+/B[0-9A-Z]+/[0-9A-Za-z]+'
  'AccountKey=[0-9A-Za-z+/=]{40,}'
  'SharedAccessKey=[0-9A-Za-z+/=]{30,}'
  'eyJ[0-9A-Za-z_-]{20,}\.eyJ[0-9A-Za-z_-]{20,}\.[0-9A-Za-z_-]{20,}'
  '([sS]ecret|[pP]assword|[pP]asswd|[aA]pi[_-]?[kK]ey|[tT]oken|SECRET|PASSWORD|API_?KEY|TOKEN)[A-Za-z0-9_]*["'"'"']?[[:space:]]*[:=][[:space:]]*["'"'"'][A-Za-z0-9+/=_-]{32,}["'"'"']'
)

skip='(^|/)(bin|obj|node_modules|dist|\.git)/|\.(png|jpg|jpeg|gif|ico|svg|pdf|woff2?|lock)$|(^|/)package-lock\.json$|(^|/)secret-scan\.sh$|(^|/)SecretScanTests\.cs$'

case "$mode" in
  --staged) files="$(git diff --cached --name-only --diff-filter=ACM)" ;;
  --all)    files="$(git ls-files)" ;;
  *)        echo "usage: secret-scan.sh [--staged|--all]" >&2; exit 2 ;;
esac

found=0
while IFS= read -r file; do
  [ -z "$file" ] && continue
  echo "$file" | grep -Eq "$skip" && continue
  [ -f "$file" ] || continue
  if [ "$mode" = "--staged" ]; then
    content="$(git show ":$file" 2>/dev/null || true)"
  else
    content="$(cat "$file")"
  fi
  for pattern in "${patterns[@]}"; do
    if hit="$(printf '%s' "$content" | grep -nEo -- "$pattern" | head -1)" && [ -n "$hit" ]; then
      line="${hit%%:*}"
      echo "secret-scan: $file:$line matches a secret pattern" >&2
      found=1
      break
    fi
  done
done <<< "$files"

if [ "$found" -ne 0 ]; then
  echo "secret-scan: refused. Move the value to an environment variable and keep it out of git." >&2
  exit 1
fi

echo "secret-scan: clean ($mode)"
