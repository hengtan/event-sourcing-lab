#!/usr/bin/env bash
set -euo pipefail

LAB_REPO="${LAB_REPO:-hengtan/event-sourcing-lab}"
issuer="https://token.actions.githubusercontent.com"

usage() {
  cat >&2 <<USAGE
usage: scripts/verify-signatures.sh [--optional] [--repo <owner/name>] --ref <git ref> --sha <commit> <image@sha256:...>...

Checks that every image was signed keylessly by the ci.yml workflow of <owner/name> (default $LAB_REPO) running on <git ref>
for <commit>, and that it carries an SPDX SBOM attestation signed by the same identity. The certificate has to come from the
GitHub Actions OIDC issuer, so a signature made anywhere else, by another workflow, on another branch or for another commit
does not count. Every reference must be pinned by digest, because a tag can be moved after it was verified.

--optional is for a machine that may not have cosign: without cosign it prints that the check was SKIPPED and exits 0, unless
LAB_REQUIRE_SIGNATURES=1 is set, which makes a missing cosign fatal. With cosign installed --optional changes nothing, and a
failed check still fails. Without --optional a missing cosign always fails.

Exit codes: 64 the request is not valid, 69 cosign is not installed, 1 an image is not signed or has no SBOM attestation.
USAGE
  exit 64
}

optional=""
ref=""
sha=""
while [ "$#" -gt 0 ]; do
  case "$1" in
    --optional) optional=yes; shift ;;
    --repo) [ "$#" -ge 2 ] || usage; LAB_REPO="$2"; shift 2 ;;
    --ref) [ "$#" -ge 2 ] || usage; ref="$2"; shift 2 ;;
    --sha) [ "$#" -ge 2 ] || usage; sha="$2"; shift 2 ;;
    --) shift; break ;;
    -*) usage ;;
    *) break ;;
  esac
done
[ "$#" -gt 0 ] || usage
[[ "$ref" =~ ^refs/(heads|tags|pull)/[A-Za-z0-9._/-]+$ ]] || { echo "--ref must be a full git ref such as refs/heads/main" >&2; exit 64; }
[[ "$sha" =~ ^[0-9a-f]{40}$ ]] || { echo "--sha must be the full commit, 40 lowercase hex digits" >&2; exit 64; }
[[ "$LAB_REPO" =~ ^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$ ]] || { echo "--repo must be owner/name" >&2; exit 64; }
for image in "$@"; do
  if ! [[ "$image" =~ ^[a-z0-9._/:-]+@sha256:[0-9a-f]{64}$ ]]; then
    echo "$image is not pinned by digest, so what was verified could differ from what runs" >&2
    exit 64
  fi
done

if ! command -v cosign >/dev/null 2>&1; then
  if [ -n "$optional" ] && [ -z "${LAB_REQUIRE_SIGNATURES:-}" ]; then
    cat >&2 <<MSG
SIGNATURE CHECK SKIPPED: cosign is not installed here, so the signatures and SBOM attestations of these $# images were NOT
verified on this machine. CI verified them in the promote job before it wrote release.json. Install cosign to verify them here
too, or set LAB_REQUIRE_SIGNATURES=1 to refuse to go on without it.
MSG
    exit 0
  fi
  echo "cosign is not installed, so the image signatures cannot be verified" >&2
  exit 69
fi

identity="https://github.com/$LAB_REPO/.github/workflows/ci.yml@$ref"
flags=(--certificate-identity "$identity" --certificate-oidc-issuer "$issuer" --certificate-github-workflow-sha "$sha")
echo "verifying $# images: signed by $identity for $sha, through $issuer"
failed=0
for image in "$@"; do
  if ! cosign verify "${flags[@]}" "$image" >/dev/null; then
    echo "NOT SIGNED by $identity for $sha: $image" >&2
    failed=$((failed + 1))
    continue
  fi
  if ! cosign verify-attestation --type spdxjson "${flags[@]}" "$image" >/dev/null; then
    echo "NO SBOM ATTESTATION signed by $identity for $sha: $image" >&2
    failed=$((failed + 1))
    continue
  fi
  echo "verified $image (signature and SPDX SBOM attestation)"
done
if [ "$failed" -gt 0 ]; then
  echo "$failed of $# images failed the signature check" >&2
  exit 1
fi
echo "all $# images are signed by $identity for $sha and carry an SPDX SBOM attestation"
