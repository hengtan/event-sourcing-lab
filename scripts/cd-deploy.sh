#!/usr/bin/env bash
set -euo pipefail
umask 077

here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/.." && pwd)"

sha="${LAB_CD_SHA:-}"
target="${LAB_CD_TARGET:-}"
key="${LAB_CD_KEY:-}"
known_hosts="${LAB_CD_KNOWN_HOSTS:-}"
summary="${GITHUB_STEP_SUMMARY:-/dev/null}"

annotate() { printf '::%s title=%s::%s\n' "$1" "$2" "$3"; }
note() { printf '%s\n' "$@" >> "$summary"; }

stop() {
  local code="$1" title="$2" message="$3"
  annotate error "$title" "$message"
  note "Result: **$title**. $message"
  exit "$code"
}

note "### Deploy of \`${sha:0:12}\`" ""

if ! [[ "$sha" =~ ^[0-9a-f]{40}$ ]]; then
  stop 64 "Invalid commit" "the commit to deploy has to be a full 40-character lowercase sha, and [$sha] is not, so the server was not contacted."
fi

missing=()
[ -n "$key" ] || missing+=(VPS_DEPLOY_KEY)
[ -n "$known_hosts" ] || missing+=(VPS_KNOWN_HOSTS)
[ -n "$target" ] || missing+=(VPS_TARGET)
if [ "${#missing[@]}" -gt 0 ]; then
  stop 1 "Setup incomplete" "the production environment has no value for ${missing[*]}, so the server was not contacted. Follow the one-time setup in docs/DEPLOY.md."
fi

if ! [[ "$target" =~ ^[a-z_][a-z0-9_-]*@[A-Za-z0-9][A-Za-z0-9.-]*$ ]]; then
  stop 1 "Setup incomplete" "VPS_TARGET has to be user@host, with no port, option or space, so the server was not contacted."
fi
host="${target#*@}"

known_hosts="${known_hosts//$'\r'/}"
pinned=0
while IFS= read -r line; do
  case "$line" in '' | '#'*) continue ;; esac
  read -r names kind rest <<<"$line" || true
  if [[ "$names" == @* ]] || [[ "$names" == *[*?!]* ]] || [ -z "${kind:-}" ] || [ -z "${rest:-}" ]; then
    stop 1 "Setup incomplete" "VPS_KNOWN_HOSTS has to hold plain host key lines (host, key type, key), without markers, wildcards or negations, so the server was not contacted."
  fi
  IFS=, read -r -a hosts <<<"$names"
  for name in "${hosts[@]}"; do
    if [ "$name" = "$host" ]; then pinned=1; fi
  done
done <<<"$known_hosts"
if [ "$pinned" -ne 1 ]; then
  stop 1 "Setup incomplete" "VPS_KNOWN_HOSTS has no host key line for $host, the host in VPS_TARGET, so the server was not contacted."
fi

dir="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/cd-deploy.XXXXXX")"
trap 'rm -rf "$dir"' EXIT
printf '%s\n' "${key//$'\r'/}" > "$dir/key"
printf '%s\n' "$known_hosts" > "$dir/known_hosts"
chmod 600 "$dir/key" "$dir/known_hosts"

options=(
  -F /dev/null
  -i "$dir/key"
  -o IdentitiesOnly=yes
  -o IdentityAgent=none
  -o BatchMode=yes
  -o StrictHostKeyChecking=yes
  -o UserKnownHostsFile="$dir/known_hosts"
  -o GlobalKnownHostsFile=/dev/null
  -o UpdateHostKeys=no
  -o ConnectTimeout=20
  -o ServerAliveInterval=30
  -o ServerAliveCountMax=4
  -o LogLevel=ERROR
)
remote() { ssh "${options[@]}" -- "$target" "$1"; }

echo "asking the server to deploy $sha"
set +e
remote "deploy $sha" 2>&1 | tee "$dir/deploy.log"
rc="${PIPESTATUS[0]}"
set -e

case "$rc" in
  0) ;;
  1) stop 1 "Stopped before the swap" "the deploy of $sha stopped before any container changed, so the release that was live is still live. The server log is above." ;;
  2) stop 2 "Rolled back" "$sha failed its health checks or the public smoke, so the server rolled back by digest to the previous release, which passed its smoke again and is live." ;;
  3) stop 3 "Needs a person" "the deploy of $sha failed and the rollback did not complete, so the server may be serving a broken release. Read the log above and run scripts/deploy-vps.sh status from a workstation." ;;
  64) stop 64 "Request rejected" "the hook accepts only 'deploy <sha>' and 'status', and it rejected this request." ;;
  65) stop 65 "Not on main" "$sha is not in the history of main on the server's copy, so it was not deployed." ;;
  66) stop 66 "Not promoted" "CI promoted no release image for $sha, so it was not deployed." ;;
  75) stop 75 "Lock busy" "another deploy held the server's lock for 20 minutes, so $sha was not deployed. Run this workflow again once it finishes." ;;
  78) stop 78 "On hold" "the server has a HOLD file, so $sha was not deployed. Remove it on the server and run this workflow again." ;;
  255) stop 255 "SSH failed" "ssh could not reach or authenticate to $host. Check VPS_TARGET, the pinned host key in VPS_KNOWN_HOSTS and the restrict,command line of the key in authorized_keys." ;;
  *) stop "$rc" "Deploy failed" "the hook ended with exit $rc for $sha. The server log is above." ;;
esac

echo "asking the server what it runs"
status_rc=0
status="$(remote status 2>&1)" || status_rc=$?
printf '%s\n' "$status"
note '```' "$status" '```'
if [ "$status_rc" -ne 0 ]; then
  stop 1 "Not confirmed" "the deploy of $sha ended with exit 0, but 'status' ended with exit $status_rc, so nothing confirms what the server runs."
fi

field() { sed -n "s/^$1: //p" <<<"$status" | head -n 1; }
running="$(field commit)"
proven="$(field proven)"
installed="$(field 'hook sha256')"

if command -v sha256sum >/dev/null; then expected="$(sha256sum "$repo/scripts/vps/deploy-hook" | cut -d' ' -f1)"; else expected="$(shasum -a 256 "$repo/scripts/vps/deploy-hook" | cut -d' ' -f1)"; fi
if [ "$installed" != "$expected" ]; then
  annotate warning "Hook drift" "the hook on the server (sha256 $installed) is not scripts/vps/deploy-hook of main ($expected). Reinstall it from a workstation with scripts/deploy-vps.sh install-hook."
  note "Warning: the installed hook is not the one on main. Reinstall it with \`scripts/deploy-vps.sh install-hook\`."
fi

if [ "$running" = "$sha" ]; then
  if [ "$proven" != yes ]; then
    stop 1 "Not confirmed" "the server runs $sha but has not marked it proven, so its health checks and smoke did not both pass."
  fi
  annotate notice "Deployed" "the server runs $sha, which passed its health checks and the public smoke."
  note "Result: **Deployed**. The server runs \`$sha\`, proven by its health checks and the public smoke."
  exit 0
fi

newer="${running%-built-on-server}"
if grep -q '^older than the running release' "$dir/deploy.log" && [[ "$newer" =~ ^[0-9a-f]{40}$ ]] \
  && git -C "$repo" merge-base --is-ancestor "$sha" "$newer" 2>/dev/null; then
  annotate notice "Already newer" "the server already runs $newer, which contains $sha, so nothing was deployed."
  note "Result: **Already newer**. The server runs \`$newer\`, which already contains \`${sha:0:12}\`."
  exit 0
fi

stop 1 "Not confirmed" "after the deploy of $sha the server reports commit [$running], which is neither that commit nor a newer one that contains it."
