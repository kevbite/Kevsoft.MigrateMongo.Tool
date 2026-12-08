#!/usr/bin/env bash
# Creates the GitHub release for a tag with the files in a folder, or finishes one a failed run left behind, so it's
# safe to run again for the same tag.
#
#   GH_TOKEN=... GITHUB_REPOSITORY=owner/repo publish-github-release.sh <tag> <folder>
#
# - No release for the tag yet: create it, with generated notes, marked as a prerelease for a v1.2.3-beta.1 tag.
# - A release (or a draft, which `gh release create` leaves if an upload fails) already exists: upload the files it's
#   missing, replace any whose content differs (SHA256SUMS lists the new ones), leave the rest, and publish it if it's
#   still a draft. The tag check means the release can only be this commit's.
#
# DRY_RUN=1 prints the changes instead of making them; it still reads the release.
set -euo pipefail

tag=${1:?usage: publish-github-release.sh <tag> <folder>}
folder=${2:?usage: publish-github-release.sh <tag> <folder>}
repository=${GITHUB_REPOSITORY:?GITHUB_REPOSITORY must be set}
run() { if [ -n "${DRY_RUN:-}" ]; then echo "would run: $*"; else "$@"; fi; }

prerelease=false
if [[ "$tag" == *-* ]]; then prerelease=true; fi

# The releases API is the one place that lists drafts with their tag; each release as one line of JSON.
release=$(gh api --paginate "repos/$repository/releases?per_page=100" \
  --jq ".[] | select(.tag_name == \"$tag\") | {draft, prerelease, assets: [.assets[] | {name, digest}]} | tojson" | head -n 1)

if [ -z "$release" ]; then
  flags=()
  if [ "$prerelease" = true ]; then flags+=(--prerelease); fi
  run gh release create "$tag" "$folder"/* --repo "$repository" --verify-tag --title "$tag" --generate-notes "${flags[@]}"
  exit 0
fi

missing=()
changed=()
for file in "$folder"/*; do
  name=$(basename "$file")
  digest="sha256:$(sha256sum "$file" | cut -d ' ' -f 1)"
  on_release=$(jq -r --arg name "$name" '.assets[] | select(.name == $name) | .digest // "unknown"' <<< "$release")
  if [ -z "$on_release" ]; then
    missing+=("$file")
  elif [ "$on_release" != "$digest" ]; then
    echo "$name differs from the release's copy ($on_release): replacing it"
    changed+=("$file")
  fi
done

if [ ${#missing[@]} -eq 0 ] && [ ${#changed[@]} -eq 0 ]; then
  echo "The $tag release already has every file"
else
  run gh release upload "$tag" "${missing[@]}" "${changed[@]}" --repo "$repository" --clobber
fi

if [ "$(jq -r .draft <<< "$release")" = true ] || [ "$(jq -r .prerelease <<< "$release")" != "$prerelease" ]; then
  run gh release edit "$tag" --repo "$repository" --draft=false --prerelease="$prerelease"
fi
