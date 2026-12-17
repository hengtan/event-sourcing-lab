#!/usr/bin/env bash
set -euo pipefail

repo="$(cd "$(dirname "$0")/../.." && pwd)"
root="$(mktemp -d)"
trap 'rm -rf "$root"' EXIT
failures=0
passed=0
prefix="ghcr.io/hengtan/event-sourcing-lab"

fail() { echo "FAIL $current: $*" >&2; failures=$((failures + 1)); }
expect_eq() { if [ "$1" != "$2" ]; then fail "$3: expected [$2], got [$1]"; fi; }
expect_grep() { if ! grep -Eq -- "$1" "$2"; then fail "$3: [$1] not found in $2"; echo "---- $2" >&2; cat "$2" >&2 || true; fi; }
expect_no_grep() { if grep -Eq -- "$1" "$2"; then fail "$3: [$1] found in $2"; fi; }

digest() { printf '%s' "$1" | shasum -a 256 | cut -d' ' -f1; }
key() { printf '%s' "${1##*/}" | tr ':@' '__'; }
lower() { printf '%s' "$1" | tr '[:upper:]' '[:lower:]'; }

reads=()
while IFS= read -r name; do reads+=("$name"); done < <(grep -Eo 'LAB_IMAGE_[A-Z0-9]+' "$repo/deploy/vps/docker-compose.yml" | sed 's/^LAB_IMAGE_//' | LC_ALL=C sort -u)
pins=()
while IFS= read -r name; do pins+=("$name"); done < <(printf '%s\n' "${reads[@]}" CONSOLE | LC_ALL=C sort -u)
published=()
while IFS= read -r name; do published+=("$name"); done < <(for name in "${pins[@]}" AGENTTOOLS LEDGER; do lower "$name"; echo; done | LC_ALL=C sort -u)

make_fakes() {
  local bin="$1"
  mkdir -p "$bin"
  cat > "$bin/docker" <<'SH'
#!/usr/bin/env bash
state="$FAKE_STATE"
key() { printf '%s' "${1##*/}" | tr ':@' '__'; }
echo "$*" >> "$state/docker.log"
case "$1" in
  pull)
    ref="${*: -1}"
    if [ -n "${FAKE_DOWN:-}" ]; then echo 'Error response from daemon: Get "https://ghcr.io/v2/": dial tcp: lookup ghcr.io: no such host' >&2; exit 1; fi
    if [ -n "${FAKE_DENY:-}" ]; then case "$ref" in *"$FAKE_DENY"*) echo "Error response from daemon: Head \"https://ghcr.io/v2/${ref#ghcr.io/}\": denied" >&2; exit 1 ;; esac; fi
    if [ ! -d "$state/registry/$(key "$ref")" ]; then echo "Error response from daemon: manifest unknown" >&2; exit 1; fi
    echo "$ref" >> "$state/pulled"
    echo "$ref" ;;
  create)
    ref="$2"
    if ! grep -Fxq "$ref" "$state/pulled" 2>/dev/null; then echo "Unable to find image '$ref' locally" >&2; exit 1; fi
    id="c$(($(ls "$state/containers" | wc -l) + 1))-$$"
    key "$ref" > "$state/containers/$id"
    echo "$id" ;;
  cp)
    id="${2%%:*}"
    from="${2#*:}"
    from="${from%/.}"
    src="$state/registry/$(cat "$state/containers/$id")$from"
    if [ ! -d "$src" ]; then echo "Error response from daemon: Could not find the file $from in container $id" >&2; exit 1; fi
    cp -Rp "$src/." "$3" ;;
  rm)
    id="${*: -1}"
    rm -f "$state/containers/$id" ;;
  rmi) ;;
  *) echo "fake docker: unexpected $*" >&2; exit 1 ;;
esac
SH
  chmod +x "$bin"/*
}

release_json() {
  local out="$1" commit="$2" version="$3" first=1 name
  shift 3
  {
    printf '{\n  "commit": "%s",\n  "images": {\n' "$commit"
    for name in "$@"; do
      [ "$first" = 1 ] || printf ',\n'
      first=0
      printf '    "%s": "%s/%s@sha256:%s"' "$name" "$prefix" "$name" "$(digest "$name-$version")"
    done
    printf '\n  },\n  "run_attempt": 1,\n  "run_id": 4242\n}\n'
  } > "$out"
}

publish_release() {
  local tag="$1" commit="$2" version="$3" at
  at="$state/registry/$(key "$prefix/release:$tag")/release"
  mkdir -p "$at/deploy" "$at/scripts"
  cp -Rp "$repo/deploy/vps" "$at/deploy/vps"
  cp -p "$repo/scripts/seed-demo.py" "$repo/scripts/smoke-public.py" "$repo/scripts/smoke-public.sh" "$at/scripts/"
  release_json "$at/release.json" "$commit" "$version" "${published[@]}"
  bundle="$at"
}

release_without() {
  local drop="$1" names=() name
  for name in "${published[@]}"; do
    if [ "$name" != "$drop" ]; then names+=("$name"); fi
  done
  release_json "$bundle/release.json" "$sha" A "${names[@]}"
}

publish_console() {
  local version="$1" at
  at="$state/registry/$(key "$prefix/console@sha256:$(digest "console-$version")")/dist"
  mkdir -p "$at/assets"
  echo "<div id=\"root\">console $version</div>" > "$at/index.html"
  echo "console.log('$version')" > "$at/assets/index-$version.js"
  console="$at"
}

fetch() {
  local rc=0
  env PATH="$dir/bin:$PATH" FAKE_STATE="$state" "$@" > "$dir/out.log" 2>&1 || rc=$?
  echo "$rc"
}

script="$repo/scripts/vps/fetch-release.sh"
sha="0123456789abcdef0123456789abcdef01234567"
other="89abcdef0123456789abcdef0123456789abcdef"

scenario_count=0
scenario() {
  current="$1"
  scenario_count=$((scenario_count + 1))
  dir="$root/s$scenario_count"
  state="$dir/state"
  out="$dir/fetched"
  mkdir -p "$state/registry" "$state/containers"
  : > "$state/docker.log"
  make_fakes "$dir/bin"
  before=$failures
}

nothing_left() {
  expect_eq "$(test -e "$out" && echo yes || echo no)" no "no directory is left for a release that was refused"
  expect_eq "$(find "$dir" -maxdepth 1 -name 'fetched.partial.*' | wc -l | tr -d ' ')" 0 "no partial directory is left"
  expect_eq "$(find "$state/containers" -type f | wc -l | tr -d ' ')" 0 "no container is left"
}

finish() {
  if [ "$failures" -eq "$before" ]; then passed=$((passed + 1)); echo "ok   $current"; else echo "---- output of $current" >&2; cat "$dir/out.log" >&2 || true; fi
}

scenario "a promoted release is fetched whole, from the commit alone"
publish_release "promoted-$sha" "$sha" A
publish_console A
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 0 "exit code"
expect_eq "$(diff -r "$repo/deploy/vps" "$out/deploy/vps" > /dev/null 2>&1 && echo same || echo differ)" same "compose file and Caddyfile of the commit"
for file in seed-demo.py smoke-public.py smoke-public.sh; do
  expect_eq "$(cmp -s "$repo/scripts/$file" "$out/scripts/$file" && echo same || echo differ)" same "$file of the commit"
done
expect_eq "$(test -x "$out/scripts/smoke-public.sh" && echo yes || echo no)" yes "the smoke wrapper stays executable"
expect_eq "$(cmp -s "$bundle/release.json" "$out/release.json" && echo same || echo differ)" same "release.json as CI wrote it"
expect_eq "$(cat "$out/web/index.html")" '<div id="root">console A</div>' "console of the release"
expect_eq "$(test -f "$out/web/assets/index-A.js" && echo yes || echo no)" yes "console assets"
expected_env=""
for name in "${pins[@]}"; do
  expected_env="${expected_env}LAB_IMAGE_$name=$prefix/$(lower "$name")@sha256:$(digest "$(lower "$name")-A")
"
done
expect_eq "$(cat "$out/images.env")" "${expected_env%?}" "images.env pins what the compose file of the release reads, plus the console"
expect_no_grep "AGENTTOOLS" "$out/images.env" "an image the compose file does not read is not written to images.env"
expect_eq "$(sed -n '1p' "$state/docker.log")" "pull --quiet $prefix/release:promoted-$sha" "the only input is the commit"
expect_eq "$(find "$state/containers" -type f | wc -l | tr -d ' ')" 0 "no container is left"
expect_grep "^rmi $prefix/release:promoted-$sha$" "$state/docker.log" "the release image is removed once unpacked"
expect_grep "^rmi $prefix/console@sha256:$(digest console-A)$" "$state/docker.log" "the console image is removed once unpacked"
expect_grep "release $sha from CI run 4242, ${#published[@]} images pinned by digest" "$dir/out.log" "summary"
finish

scenario "a commit CI never promoted is refused with exit 66"
publish_release "sha-$sha" "$sha" A
publish_console A
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 66 "exit code"
expect_grep "CI promoted no release for commit $sha" "$dir/out.log" "message"
expect_no_grep "^create" "$state/docker.log" "nothing is unpacked"
nothing_left
finish

scenario "a private or missing package stops the fetch and says what to click"
publish_release "promoted-$sha" "$sha" A
publish_console A
rc=$(fetch FAKE_DENY=/release: "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "refused an anonymous pull" "$dir/out.log" "message"
expect_grep "Package settings, Change visibility, Public" "$dir/out.log" "what to click"
expect_no_grep "CI promoted no release" "$dir/out.log" "a refused pull is not reported as a commit that was not promoted"
nothing_left
finish

scenario "a registry that cannot be reached is not reported as a commit that was not promoted"
publish_release "promoted-$sha" "$sha" A
rc=$(fetch FAKE_DOWN=1 "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "could not pull $prefix/release:promoted-$sha" "$dir/out.log" "message"
nothing_left
finish

scenario "a release image that describes another commit is refused"
publish_release "promoted-$sha" "$other" A
publish_console A
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "release.json is for commit '$other', not for $sha" "$dir/out.log" "message"
nothing_left
finish

scenario "an image that is a tag and not a digest is refused"
publish_release "promoted-$sha" "$sha" A
publish_console A
sed -i.bak "s|\"bff\": \"[^\"]*\"|\"bff\": \"$prefix/bff:main\"|" "$bundle/release.json" && rm "$bundle/release.json.bak"
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "image 'bff' is not pinned by digest under $prefix" "$dir/out.log" "message"
nothing_left
finish

scenario "an image from another repository is refused, even pinned by digest"
publish_release "promoted-$sha" "$sha" A
publish_console A
sed -i.bak "s|\"ledger\": \"[^\"]*\"|\"ledger\": \"ghcr.io/someone-else/ledger@sha256:$(digest ledger-A)\"|" "$bundle/release.json" && rm "$bundle/release.json.bak"
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "image 'ledger' is not pinned by digest under $prefix" "$dir/out.log" "message"
nothing_left
finish

scenario "an image whose name is not lowercase letters and digits is refused, even pinned under that name"
publish_release "promoted-$sha" "$sha" A
publish_console A
sed -i.bak "s|\"ledger\": \"[^\"]*\"|\"ledger\": \"$prefix/ledger@sha256:$(digest ledger-A)\", \"Ledger.v2\": \"$prefix/Ledger.v2@sha256:$(digest ledger-A)\"|" "$bundle/release.json" && rm "$bundle/release.json.bak"
expect_grep '"Ledger.v2": ' "$bundle/release.json" "the release.json of this scenario lists the odd name"
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "image 'Ledger.v2' is not pinned by digest under $prefix" "$dir/out.log" "message"
nothing_left
finish

scenario "an image filed under the name of another one is refused"
publish_release "promoted-$sha" "$sha" A
publish_console A
sed -i.bak "s|\"transfers\": \"[^\"]*\"|\"transfers\": \"$prefix/accounts@sha256:$(digest accounts-A)\"|" "$bundle/release.json" && rm "$bundle/release.json.bak"
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "image 'transfers' is not pinned by digest under $prefix" "$dir/out.log" "message"
nothing_left
finish

scenario "a release that lacks an image its own compose file reads is refused, so compose cannot fall back to a local tag"
publish_release "promoted-$sha" "$sha" A
publish_console A
release_without transfers
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "it needs LAB_IMAGE_TRANSFERS, but release.json has no image named transfers" "$dir/out.log" "message"
nothing_left
finish

scenario "a release without a console image is refused"
publish_release "promoted-$sha" "$sha" A
release_without console
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "it needs LAB_IMAGE_CONSOLE, but release.json has no image named console" "$dir/out.log" "message"
nothing_left
finish

scenario "a release whose compose file pins no image by variable is refused"
publish_release "promoted-$sha" "$sha" A
publish_console A
sed -E -i.bak 's|\$\{LAB_IMAGE_[A-Z0-9]+[^}]*\}|lab/service:local|' "$bundle/deploy/vps/docker-compose.yml" && rm "$bundle/deploy/vps/docker-compose.yml.bak"
expect_eq "$(grep -c 'LAB_IMAGE_' "$bundle/deploy/vps/docker-compose.yml" || true)" 0 "the compose file of this scenario reads no LAB_IMAGE_ variable"
expect_eq "$(grep -q 'image: lab/service:local' "$bundle/deploy/vps/docker-compose.yml" && echo yes || echo no)" yes "the services of this scenario name a local tag"
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "its compose file reads no LAB_IMAGE_ variable" "$dir/out.log" "message"
nothing_left
finish

scenario "a release.json that is not JSON is refused"
publish_release "promoted-$sha" "$sha" A
publish_console A
echo "commit=$sha" > "$bundle/release.json"
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "release.json cannot be read" "$dir/out.log" "message"
nothing_left
finish

scenario "a release image without the Caddyfile is refused"
publish_release "promoted-$sha" "$sha" A
publish_console A
rm "$bundle/deploy/vps/edge/Caddyfile"
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "the release image carries no deploy/vps/edge/Caddyfile" "$dir/out.log" "message"
nothing_left
finish

scenario "a release image that carries a symbolic link is refused"
publish_release "promoted-$sha" "$sha" A
publish_console A
ln -s /etc/passwd "$bundle/scripts/extra"
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "the release image carries a symbolic link" "$dir/out.log" "message"
nothing_left
finish

scenario "a console image without index.html is refused and nothing is left behind"
publish_release "promoted-$sha" "$sha" A
publish_console A
rm "$console/index.html"
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "the console image carries no index.html" "$dir/out.log" "message"
nothing_left
finish

scenario "a console image without /dist is refused and its container is removed"
publish_release "promoted-$sha" "$sha" A
publish_console A
mv "$console" "${console%/dist}/site"
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "$prefix/console@sha256:$(digest console-A) carries no /dist" "$dir/out.log" "message"
expect_no_grep "carries no index.html" "$dir/out.log" "the fetch stops at the missing /dist and checks nothing after it"
nothing_left
finish

scenario "a release.json that names no CI run or lists no image is refused"
publish_release "promoted-$sha" "$sha" A
publish_console A
sed -i.bak 's|"run_id": 4242|"run_id": "4242"|' "$bundle/release.json" && rm "$bundle/release.json.bak"
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code without a run"
expect_grep "release.json names no CI run" "$dir/out.log" "message without a run"
nothing_left
printf '{"commit": "%s", "images": {}, "run_attempt": 1, "run_id": 4242}\n' "$sha" > "$bundle/release.json"
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code without images"
expect_grep "release.json lists no image" "$dir/out.log" "message without images"
nothing_left
finish

scenario "a console digest the registry no longer has stops the fetch"
publish_release "promoted-$sha" "$sha" A
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "could not pull the console image release.json pins, $prefix/console@sha256:$(digest console-A)" "$dir/out.log" "message"
expect_no_grep "CI promoted no release" "$dir/out.log" "a missing console is not reported as a commit that was not promoted"
nothing_left
finish

scenario "a request that is not one full commit is refused before docker is called"
publish_release "promoted-$sha" "$sha" A
publish_console A
for bad in "${sha%???????}" "$(printf '%s' "$sha" | tr 'a-f' 'A-F')" "$sha;id" "main" ""; do
  rc=$(fetch "$script" "$bad" "$out")
  expect_eq "$rc" 64 "exit code for [$bad]"
done
rc=$(fetch "$script" "$sha" "$out" extra)
expect_eq "$rc" 64 "exit code for an extra argument"
rc=$(fetch "$script" "$sha")
expect_eq "$rc" 64 "exit code without a directory"
rc=$(fetch "$script" --image)
expect_eq "$rc" 64 "exit code for --image without a reference"
rc=$(fetch "$script" --image "$prefix/release@sha256:$(digest release-A)" "$sha")
expect_eq "$rc" 64 "exit code for --image without a directory"
expect_eq "$(wc -l < "$state/docker.log" | tr -d ' ')" 0 "docker was never called"
nothing_left
finish

scenario "an existing directory is never written into"
publish_release "promoted-$sha" "$sha" A
publish_console A
mkdir -p "$out"
echo "the release that is live" > "$out/release.json"
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 64 "exit code"
expect_eq "$(cat "$out/release.json")" "the release that is live" "the existing directory is untouched"
expect_eq "$(wc -l < "$state/docker.log" | tr -d ' ')" 0 "docker was never called"
finish

scenario "a symbolic link in place of the directory is refused, even when it points nowhere"
publish_release "promoted-$sha" "$sha" A
publish_console A
ln -s "$dir/elsewhere" "$out"
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 64 "exit code"
expect_eq "$(test -L "$out" && readlink "$out" || echo gone)" "$dir/elsewhere" "the link is left as it was"
expect_eq "$(test -e "$dir/elsewhere" && echo yes || echo no)" no "nothing is written where the link points"
expect_eq "$(wc -l < "$state/docker.log" | tr -d ' ')" 0 "docker was never called"
expect_eq "$(find "$dir" -maxdepth 1 -name 'fetched.partial.*' | wc -l | tr -d ' ')" 0 "no partial directory is left"
finish

scenario "a console image that carries a symbolic link is refused"
publish_release "promoted-$sha" "$sha" A
publish_console A
ln -s /etc/passwd "$console/assets/extra"
rc=$(fetch "$script" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_grep "the console image carries a symbolic link" "$dir/out.log" "message"
nothing_left
finish

scenario "--image unpacks a candidate by digest without asking for the promoted tag"
candidate="$prefix/release@sha256:$(digest release-A)"
publish_release "x" "$sha" A
mv "$state/registry/$(key "$prefix/release:x")" "$state/registry/$(key "$candidate")"
publish_console A
rc=$(fetch "$script" --image "$candidate" "$sha" "$out")
expect_eq "$rc" 0 "exit code"
expect_eq "$(sed -n '1p' "$state/docker.log")" "pull --quiet $candidate" "the candidate is pulled by digest"
expect_no_grep "promoted-" "$state/docker.log" "the promoted tag is not asked for"
expect_grep "promotion is not checked" "$dir/out.log" "the output says promotion was not checked"
expect_eq "$(test -f "$out/web/index.html" && echo yes || echo no)" yes "console fetched"
finish

scenario "--image refuses a reference that is not this repository's release image pinned by digest"
publish_release "promoted-$sha" "$sha" A
publish_console A
for bad in "$prefix/release:promoted-$sha" "$prefix/release:main" "ghcr.io/someone-else/release@sha256:$(digest release-A)" "$prefix/bff@sha256:$(digest bff-A)" "$prefix/release@sha256:abc"; do
  rc=$(fetch "$script" --image "$bad" "$sha" "$out")
  expect_eq "$rc" 64 "exit code for [$bad]"
done
expect_eq "$(wc -l < "$state/docker.log" | tr -d ' ')" 0 "docker was never called"
nothing_left
finish

scenario "a candidate whose digest is unknown fails without being called a commit that was not promoted"
candidate="$prefix/release@sha256:$(digest release-A)"
rc=$(fetch "$script" --image "$candidate" "$sha" "$out")
expect_eq "$rc" 1 "exit code"
expect_no_grep "CI promoted no release" "$dir/out.log" "message"
nothing_left
finish

echo
if [ "$failures" -ne 0 ]; then
  echo "$failures check(s) failed, $passed scenario(s) passed" >&2
  exit 1
fi
echo "$passed scenarios passed"
