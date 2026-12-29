#!/usr/bin/env bash
# Publishes the npm tarballs that npm/build.mjs packed, in a way that's safe to run again for the same version: a
# re-run of a release that failed part-way publishes only what's missing.
#
#   publish-npm.sh <folder> <dist-tag>
#
# - A package version that's already on the registry, built from the same commit (its gitHead, which the build sets
#   with --commit), is skipped. One built from another commit fails the step before anything is published.
# - The rest are published with the dist-tag (latest, or next for a prerelease), the platform packages before the main
#   package that depends on them.
#
# DRY_RUN=1 prints the publishes instead of running them.
set -euo pipefail

folder=${1:?usage: publish-npm.sh <folder> <dist-tag>}
tag=${2:?usage: publish-npm.sh <folder> <dist-tag>}
# npm publish reads a relative folder/file.tgz as a GitHub owner/repo and tries to clone it; an absolute path is a file.
folder=$(cd "$folder" && pwd)
run() { if [ -n "${DRY_RUN:-}" ]; then echo "would run: $*"; else "$@"; fi; }
field() { node -e 'const p = JSON.parse(require("fs").readFileSync(0, "utf8")); console.log(p[process.argv[1]] ?? "")' "$1"; }

output=$(mktemp)
errors=$(mktemp)
trap 'rm -f "$output" "$errors"' EXIT
platforms=()
mains=()
failed=0
for tarball in "$folder"/*.tgz; do
  manifest=$(tar -xOzf "$tarball" package/package.json)
  name=$(field name <<< "$manifest")
  version=$(field version <<< "$manifest")
  commit=$(field gitHead <<< "$manifest")
  # With --json, npm prints {version, gitHead}, just the version when there's no gitHead, or an error object (E404 for
  # a version or package that doesn't exist) on stdout. Older npm versions print nothing for a missing version.
  status=0
  npm view "$name@$version" version gitHead --json > "$output" 2> "$errors" || status=$?
  if [ "$status" -eq 0 ] && [ -s "$output" ]; then
    on_npm=$(node -p 'const v = JSON.parse(require("fs").readFileSync(0, "utf8")); (v && v.gitHead) || ""' < "$output")
    if [ -n "$commit" ] && [ "$on_npm" = "$commit" ]; then
      echo "$name@$version is already published"
    else
      echo "::error::$name@$version is already published, built from commit ${on_npm:-unknown}, not ${commit:-unknown}"
      failed=1
    fi
    continue
  elif [ "$status" -ne 0 ] && ! grep -q '"E404"' "$output"; then
    echo "::error::Couldn't check for $name@$version on the registry:"
    cat "$output" "$errors"
    exit 1
  fi

  if [ "$name" = @kevsoft/migrate-mongo ]; then mains+=("$tarball"); else platforms+=("$tarball"); fi
done

if [ "$failed" -ne 0 ]; then
  exit 1
fi

for tarball in "${platforms[@]}" "${mains[@]}"; do
  run npm publish "$tarball" --access public --tag "$tag"
done
echo "$(( ${#platforms[@]} + ${#mains[@]} )) packages published${DRY_RUN:+ (dry run)}"
