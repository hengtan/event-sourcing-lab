#!/usr/bin/env bash
set -euo pipefail

LAB_REPO="${LAB_REPO:-hengtan/event-sourcing-lab}"
LAB_REGISTRY="${LAB_REGISTRY:-ghcr.io}"
prefix="$LAB_REGISTRY/$(printf '%s' "$LAB_REPO" | tr '[:upper:]' '[:lower:]')"

usage() {
  cat >&2 <<USAGE
usage: scripts/vps/fetch-release.sh [--image <release image pinned by digest>] <commit> <directory>

Obtains everything a server deploys for one commit, given only the commit and an anonymous docker pull. It pulls the
release image CI promoted for that commit ($prefix/release:promoted-<commit>), which carries release.json, the
compose file, the Caddyfile, the seed and the smoke of that commit, and then the console image release.json pins.
<directory> ends up with release.json, images.env, deploy/vps, scripts and web, or it is not created at all.

--image unpacks a release image that was built but not promoted, which is how CI checks its own candidate. The
reference must be pinned by digest, and promotion is not checked.

Exit codes: 64 the request is not valid, 66 CI promoted no release for that commit, 1 anything else.
USAGE
  exit 64
}

image=""
promoted=yes
if [ "${1:-}" = --image ]; then
  [ "$#" -eq 4 ] || usage
  image="$2"
  promoted=no
  shift 2
fi
[ "$#" -eq 2 ] || usage
commit="$1"
dir="$2"

if ! [[ "$commit" =~ ^[0-9a-f]{40}$ ]]; then
  echo "a release is named by its full commit, 40 lowercase hex digits" >&2
  exit 64
fi
if [ "$promoted" = no ]; then
  digest="${image#"$prefix/release@sha256:"}"
  if [ "$digest" = "$image" ] || ! [[ "$digest" =~ ^[0-9a-f]{64}$ ]]; then
    echo "--image takes $prefix/release@sha256:<64 hex digits>" >&2
    exit 64
  fi
  echo "unpacking $image as given: promotion is not checked"
else
  image="$prefix/release:promoted-$commit"
fi
if [ -z "$dir" ] || [ -e "$dir" ] || [ -L "$dir" ]; then
  echo "the directory must not exist yet, so a fetch that fails leaves nothing half written: [$dir]" >&2
  exit 64
fi
for tool in docker python3; do
  command -v "$tool" >/dev/null || { echo "$tool is required to fetch a release" >&2; exit 1; }
done

partial="$dir.partial.$$"
container=""
cleanup() {
  local rc=$?
  if [ -n "$container" ]; then docker rm -f "$container" >/dev/null 2>&1 || true; fi
  rm -rf "$partial"
  exit "$rc"
}
trap cleanup EXIT

pull() {
  local ref="$1" log
  if log=$(docker pull --quiet "$ref" 2>&1); then return 0; fi
  printf '%s\n' "$log" | tail -n 5 >&2
  if grep -Eqi 'manifest unknown|not found' <<<"$log"; then return 66; fi
  if grep -Eqi 'denied|unauthorized|authentication required|forbidden' <<<"$log"; then
    cat >&2 <<MSG
$LAB_REGISTRY refused an anonymous pull of $ref. Either the package does not exist yet (CI never pushed it) or it is
private. A server can only fetch a release by itself when every package it pulls is public: on GitHub, open the package
(the Packages tab of the repository), then Package settings, Change visibility, Public.
MSG
  fi
  return 1
}

copy_out() {
  local ref="$1" from="$2" to="$3" log
  container=$(docker create "$ref" none)
  mkdir -p "$to"
  if ! log=$(docker cp "$container:$from/." "$to/" 2>&1); then
    printf '%s\n' "$log" | tail -n 5 >&2
    echo "$ref carries no $from" >&2
    return 1
  fi
  docker rm "$container" >/dev/null
  container=""
  docker rmi "$ref" >/dev/null 2>&1 || true
}

no_links() {
  if [ -n "$(find "$1" -type l -print | head -n 1)" ]; then
    echo "refusing this release: $2 carries a symbolic link, and a release is plain files only" >&2
    return 1
  fi
}

rc=0
pull "$image" || rc=$?
if [ "$rc" -eq 66 ] && [ "$promoted" = yes ]; then
  echo "CI promoted no release for commit $commit. Its run on main failed, has not finished, or the commit is older than the release image." >&2
  exit 66
fi
if [ "$rc" -ne 0 ]; then
  echo "could not pull $image" >&2
  exit 1
fi

mkdir -p "$(dirname "$dir")"
copy_out "$image" /release "$partial"
no_links "$partial" "the release image"
for file in release.json deploy/vps/docker-compose.yml deploy/vps/edge/Caddyfile scripts/seed-demo.py scripts/smoke-public.py scripts/smoke-public.sh; do
  [ -f "$partial/$file" ] || { echo "refusing this release: the release image carries no $file" >&2; exit 1; }
done

python3 - "$partial/release.json" "$commit" "$prefix" "$partial/deploy/vps/docker-compose.yml" "$partial/images.env" <<'PY'
import json
import re
import sys

manifest, commit, prefix, compose, out = sys.argv[1:6]


def refuse(reason):
    print(f"refusing this release: {reason}", file=sys.stderr)
    sys.exit(1)


try:
    with open(manifest, encoding="utf-8") as source:
        release = json.load(source)
except (OSError, ValueError) as error:
    refuse(f"release.json cannot be read ({error})")
if not isinstance(release, dict):
    refuse("release.json is not an object")
if release.get("commit") != commit:
    refuse(f"release.json is for commit {release.get('commit')!r}, not for {commit}")
run = release.get("run_id")
if not isinstance(run, int) or isinstance(run, bool):
    refuse("release.json names no CI run")
images = release.get("images")
if not isinstance(images, dict) or not images:
    refuse("release.json lists no image")
for name, ref in images.items():
    pinned = re.escape(f"{prefix}/{name}") + r"@sha256:[0-9a-f]{64}"
    if not re.fullmatch(r"[a-z0-9]+", name) or not isinstance(ref, str) or not re.fullmatch(pinned, ref):
        refuse(f"image {name!r} is not pinned by digest under {prefix}: {ref!r}")
with open(compose, encoding="utf-8") as source:
    wanted = set(re.findall(r"\$\{LAB_IMAGE_([A-Z0-9]+)", source.read()))
if not wanted:
    refuse("its compose file reads no LAB_IMAGE_ variable, so it would not run the promoted digests")
lines = []
for variable in sorted(wanted | {"CONSOLE"}):
    ref = images.get(variable.lower())
    if ref is None:
        refuse(f"it needs LAB_IMAGE_{variable}, but release.json has no image named {variable.lower()}")
    lines.append(f"LAB_IMAGE_{variable}={ref}\n")
with open(out, "w", encoding="utf-8") as target:
    target.writelines(lines)
print(f"release {commit} from CI run {run}, {len(images)} images pinned by digest")
PY

console=$(sed -n 's/^LAB_IMAGE_CONSOLE=//p' "$partial/images.env")
if ! pull "$console"; then
  echo "could not pull the console image release.json pins, $console" >&2
  exit 1
fi
copy_out "$console" /dist "$partial/web"
no_links "$partial/web" "the console image"
[ -f "$partial/web/index.html" ] || { echo "refusing this release: the console image carries no index.html" >&2; exit 1; }

mv "$partial" "$dir"
cat "$dir/images.env"
echo "everything this release deploys is in $dir: release.json, images.env, deploy/vps, scripts and web"
