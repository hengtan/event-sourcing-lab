#!/usr/bin/env bash
set -euo pipefail

repo="$(cd "$(dirname "$0")/../.." && pwd)"
script="$repo/scripts/verify-signatures.sh"
root="$(mktemp -d)"
trap 'rm -rf "$root"' EXIT
failures=0
passed=0
current=""
sha="0123456789abcdef0123456789abcdef01234567"
other="fedcba9876543210fedcba9876543210fedcba98"
identity="https://github.com/hengtan/event-sourcing-lab/.github/workflows/ci.yml@refs/heads/main"
issuer="https://token.actions.githubusercontent.com"
digest() { printf '%s' "$1" | shasum -a 256 | cut -d' ' -f1; }
accounts="ghcr.io/hengtan/event-sourcing-lab/accounts@sha256:$(digest accounts)"
release="ghcr.io/hengtan/event-sourcing-lab/release@sha256:$(digest release)"

fail() { echo "FAIL $current: $*" >&2; failures=$((failures + 1)); }
expect_eq() { if [ "$1" != "$2" ]; then fail "$3: expected [$2], got [$1]"; fi; }
expect_grep() { if ! grep -Fq -- "$1" "$2"; then fail "$3: [$1] not found in $2"; fi; }
expect_no_grep() { if grep -Fq -- "$1" "$2"; then fail "$3: [$1] found in $2"; fi; }

bin="$root/bin"
mkdir -p "$bin"
cat > "$bin/cosign" <<'SH'
#!/usr/bin/env bash
echo "$*" >> "$FAKE_STATE/cosign.log"
command="$1"
shift
identity="" issuer="" sha="" type=""
while [ "$#" -gt 1 ]; do
  case "$1" in
    --certificate-identity) identity="$2"; shift 2 ;;
    --certificate-oidc-issuer) issuer="$2"; shift 2 ;;
    --certificate-github-workflow-sha) sha="$2"; shift 2 ;;
    --type) type="$2"; shift 2 ;;
    *) echo "fake cosign: unexpected $1" >&2; exit 2 ;;
  esac
done
image="$1"
case "$command" in
  verify) record="$FAKE_STATE/signed" ;;
  verify-attestation) [ "$type" = spdxjson ] || exit 1; record="$FAKE_STATE/attested" ;;
  *) echo "fake cosign: unexpected command $command" >&2; exit 2 ;;
esac
if [ -n "$sha" ]; then
  grep -Fxq "$image $identity $issuer $sha" "$record" 2>/dev/null || { echo "no matching signatures" >&2; exit 1; }
else
  grep -Fq "$image $identity $issuer " "$record" 2>/dev/null || { echo "no matching signatures" >&2; exit 1; }
fi
echo '[{"critical":{}}]'
SH
chmod +x "$bin/cosign"
nocosign="$root/nocosign"
mkdir -p "$nocosign"
for tool in bash env grep cat cut dirname; do ln -s "$(command -v "$tool")" "$nocosign/$tool"; done

scenario() {
  current="$1"
  dir="$root/$(digest "$1")"
  mkdir -p "$dir"
  export FAKE_STATE="$dir"
  : > "$dir/signed"
  : > "$dir/attested"
  before=$failures
}
finish() {
  if [ "$failures" -eq "$before" ]; then passed=$((passed + 1)); echo "ok   $current"; else echo "---- output of $current" >&2; cat "$dir/out.log" >&2 || true; fi
}
sign() { echo "$1 ${2:-$identity} $issuer ${3:-$sha}" >> "$dir/signed"; }
attest() { echo "$1 ${2:-$identity} $issuer ${3:-$sha}" >> "$dir/attested"; }
check() {
  local path="$1"; shift
  local rc=0
  env -u LAB_REQUIRE_SIGNATURES PATH="$path" LAB_REPO=hengtan/event-sourcing-lab "${EXTRA[@]}" bash "$script" "$@" > "$dir/out.log" 2>&1 || rc=$?
  echo "$rc"
}
EXTRA=(FAKE_STATE="$root")
lib="$repo/scripts/vps/lib.sh"
deploy="$repo/scripts/deploy-vps.sh"
release_file() {
  printf 'LAB_IMAGE_ACCOUNTS=%s\nLAB_IMAGE_RELEASE=%s\n' "$accounts" "$release" > "$dir/images.env"
  printf '%s\n' "$sha" > "$dir/images.env.sha"
}
deploy_check() {
  local path="$1"; shift
  local rc=0
  env -u LAB_REQUIRE_SIGNATURES -u LAB_SKIP_SIGNATURE_CHECK PATH="$path" LAB_REPO=hengtan/event-sourcing-lab "${EXTRA[@]}" \
    bash -c '. "$1"; verify_release_signatures "$2"' deploy "$lib" "$dir/images.env" > "$dir/out.log" 2>&1 || rc=$?
  echo "$rc"
}

scenario "every image signed by ci.yml on main for the commit, with its SBOM attestation, passes"
sign "$accounts"; attest "$accounts"; sign "$release"; attest "$release"
EXTRA=(FAKE_STATE="$dir")
rc=$(check "$bin:$PATH" --ref refs/heads/main --sha "$sha" "$accounts" "$release")
expect_eq "$rc" 0 "exit code"
expect_grep "all 2 images are signed by $identity for $sha" "$dir/out.log" "summary"
expect_eq "$(grep -c '^verify ' "$dir/cosign.log")" 2 "one signature check per image"
expect_eq "$(grep -c '^verify-attestation --type spdxjson ' "$dir/cosign.log")" 2 "one SPDX attestation check per image"
finish

scenario "an image without a signature fails and is named"
sign "$accounts"; attest "$accounts"
EXTRA=(FAKE_STATE="$dir")
rc=$(check "$bin:$PATH" --ref refs/heads/main --sha "$sha" "$accounts" "$release")
expect_eq "$rc" 1 "exit code"
expect_grep "NOT SIGNED by $identity for $sha: $release" "$dir/out.log" "message"
expect_grep "1 of 2 images failed the signature check" "$dir/out.log" "summary"
finish

scenario "a signature without the SBOM attestation fails"
sign "$accounts"
EXTRA=(FAKE_STATE="$dir")
rc=$(check "$bin:$PATH" --ref refs/heads/main --sha "$sha" "$accounts")
expect_eq "$rc" 1 "exit code"
expect_grep "NO SBOM ATTESTATION signed by $identity for $sha: $accounts" "$dir/out.log" "message"
finish

scenario "a signature made for another commit does not count"
sign "$accounts" "$identity" "$other"; attest "$accounts" "$identity" "$other"
EXTRA=(FAKE_STATE="$dir")
rc=$(check "$bin:$PATH" --ref refs/heads/main --sha "$sha" "$accounts")
expect_eq "$rc" 1 "exit code"
expect_grep "NOT SIGNED" "$dir/out.log" "message"
finish

scenario "a signature made by the workflow on another branch does not count"
sign "$accounts" "${identity%@*}@refs/heads/feature"; attest "$accounts" "${identity%@*}@refs/heads/feature"
EXTRA=(FAKE_STATE="$dir")
rc=$(check "$bin:$PATH" --ref refs/heads/main --sha "$sha" "$accounts")
expect_eq "$rc" 1 "exit code"
finish

scenario "a reference that is not pinned by digest is refused before anything is checked"
EXTRA=(FAKE_STATE="$dir")
rc=$(check "$bin:$PATH" --ref refs/heads/main --sha "$sha" "ghcr.io/hengtan/event-sourcing-lab/accounts:main")
expect_eq "$rc" 64 "exit code"
expect_grep "is not pinned by digest" "$dir/out.log" "message"
if [ -s "$dir/cosign.log" ]; then fail "cosign was called"; fi
finish

scenario "a short commit or a ref that is not a full git ref is refused"
EXTRA=(FAKE_STATE="$dir")
rc=$(check "$bin:$PATH" --ref refs/heads/main --sha "${sha:0:7}" "$accounts")
expect_eq "$rc" 64 "short commit"
rc=$(check "$bin:$PATH" --ref main --sha "$sha" "$accounts")
expect_eq "$rc" 64 "short ref"
finish

scenario "without cosign the check fails, even when every image is signed"
EXTRA=(FAKE_STATE="$dir")
rc=$(check "$nocosign" --ref refs/heads/main --sha "$sha" "$accounts")
expect_eq "$rc" 69 "exit code"
expect_grep "cosign is not installed" "$dir/out.log" "message"
finish

scenario "--optional without cosign says loudly that the check was skipped and goes on"
EXTRA=(FAKE_STATE="$dir")
rc=$(check "$nocosign" --optional --ref refs/heads/main --sha "$sha" "$accounts" "$release")
expect_eq "$rc" 0 "exit code"
expect_grep "SIGNATURE CHECK SKIPPED" "$dir/out.log" "message"
expect_grep "these 2 images were NOT" "$dir/out.log" "count"
finish

scenario "--optional without cosign fails when LAB_REQUIRE_SIGNATURES=1"
EXTRA=(FAKE_STATE="$dir" LAB_REQUIRE_SIGNATURES=1)
rc=$(check "$nocosign" --optional --ref refs/heads/main --sha "$sha" "$accounts")
expect_eq "$rc" 69 "exit code"
expect_no_grep "SKIPPED" "$dir/out.log" "message"
finish

scenario "--optional with cosign still fails on an unsigned image"
EXTRA=(FAKE_STATE="$dir")
rc=$(check "$bin:$PATH" --optional --ref refs/heads/main --sha "$sha" "$accounts")
expect_eq "$rc" 1 "exit code"
expect_no_grep "SKIPPED" "$dir/out.log" "message"
finish

scenario "deploy: a release whose images are all signed on main for its commit goes on"
sign "$accounts"; attest "$accounts"; sign "$release"; attest "$release"
release_file
EXTRA=(FAKE_STATE="$dir")
rc=$(deploy_check "$bin:$PATH")
expect_eq "$rc" 0 "exit code"
expect_grep "all 2 images are signed by $identity for $sha" "$dir/out.log" "summary"
finish

scenario "deploy: one unsigned image of the release stops the deploy"
sign "$accounts"; attest "$accounts"
release_file
EXTRA=(FAKE_STATE="$dir")
rc=$(deploy_check "$bin:$PATH")
expect_eq "$rc" 1 "exit code"
expect_grep "NOT SIGNED by $identity for $sha: $release" "$dir/out.log" "message"
finish

scenario "deploy: a release signed for another commit stops the deploy"
sign "$accounts" "$identity" "$other"; attest "$accounts" "$identity" "$other"; sign "$release" "$identity" "$other"; attest "$release" "$identity" "$other"
release_file
EXTRA=(FAKE_STATE="$dir")
rc=$(deploy_check "$bin:$PATH")
expect_eq "$rc" 1 "exit code"
finish

scenario "deploy: without the commit of the release nothing is verified and the deploy stops"
release_file
rm "$dir/images.env.sha"
EXTRA=(FAKE_STATE="$dir")
rc=$(deploy_check "$bin:$PATH")
expect_eq "$rc" 1 "exit code"
if [ -s "$dir/cosign.log" ]; then fail "cosign was called"; fi
finish

scenario "deploy: LAB_SKIP_SIGNATURE_CHECK=1 skips the check and says so"
release_file
EXTRA=(FAKE_STATE="$dir" LAB_SKIP_SIGNATURE_CHECK=1)
rc=$(deploy_check "$bin:$PATH")
expect_eq "$rc" 0 "exit code"
expect_grep "SIGNATURE CHECK SKIPPED: LAB_SKIP_SIGNATURE_CHECK=1" "$dir/out.log" "message"
if [ -s "$dir/cosign.log" ]; then fail "cosign was called"; fi
finish

scenario "deploy: without cosign the check is skipped out loud, and LAB_REQUIRE_SIGNATURES=1 stops the deploy"
release_file
EXTRA=(FAKE_STATE="$dir")
rc=$(deploy_check "$nocosign")
expect_eq "$rc" 0 "exit code without cosign"
expect_grep "SIGNATURE CHECK SKIPPED" "$dir/out.log" "message"
EXTRA=(FAKE_STATE="$dir" LAB_REQUIRE_SIGNATURES=1)
rc=$(deploy_check "$nocosign")
expect_eq "$rc" 69 "exit code with LAB_REQUIRE_SIGNATURES=1"
finish

scenario "deploy-vps.sh verifies the release right after resolving it, before the checkout and the lock, and lets a failure stop it"
line_of() { { grep -nE "$1" "$deploy" || true; } | head -1 | cut -d: -f1; }
resolved=$(line_of '^  resolve_release ')
verified=$(line_of '^  verify_release_signatures "\$images_file"$')
checked_out=$(line_of '^ +release_checkout "\$(\(cat |commit")')
locked=$(line_of '^acquire_lock ')
if [ -z "$resolved" ] || [ -z "$verified" ] || [ -z "$checked_out" ] || [ -z "$locked" ]; then
  fail "a step is missing: resolve [$resolved] verify [$verified] checkout [$checked_out] lock [$locked]"
elif ! { [ "$resolved" -lt "$verified" ] && [ "$verified" -lt "$checked_out" ] && [ "$checked_out" -lt "$locked" ]; }; then
  fail "wrong order: resolve $resolved, verify $verified, checkout $checked_out, lock $locked"
fi
expect_eq "$(grep -cE 'verify_release_signatures.*(\|\||;[[:space:]]*true|&&)' "$deploy")" 0 "the call is not masked"
expect_eq "$(sed -n 2p "$deploy")" "set -euo pipefail" "the deploy stops on the first failure"
finish

echo
if [ "$failures" -ne 0 ]; then
  echo "$failures check(s) failed, $passed scenario(s) passed" >&2
  exit 1
fi
echo "$passed scenarios passed"
