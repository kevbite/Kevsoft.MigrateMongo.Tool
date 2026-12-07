#!/usr/bin/env bash
# For a re-run of a release: prints the digest of an image that's already in the registry, built from <commit> (the
# org.opencontainers.image.revision annotation on its index), and nothing if there's no such tag. Fails if the tag is
# there but was built from another commit: that version is taken.
#
#   existing-image.sh <image>:<tag> <commit>
set -euo pipefail

reference=${1:?usage: existing-image.sh <image>:<tag> <commit>}
commit=${2:?usage: existing-image.sh <image>:<tag> <commit>}

errors=$(mktemp)
trap 'rm -f "$errors"' EXIT
if index=$(docker buildx imagetools inspect "$reference" --format '{{json .Manifest}}' 2> "$errors"); then
  revision=$(jq -r '.annotations["org.opencontainers.image.revision"] // ""' <<< "$index")
  if [ "$revision" != "$commit" ]; then
    echo "::error::$reference is already in the registry, built from commit ${revision:-unknown}, not $commit" >&2
    exit 1
  fi

  jq -r .digest <<< "$index"
elif ! grep -q ': not found' "$errors"; then
  echo "::error::Couldn't check for $reference in the registry:" >&2
  cat "$errors" >&2
  exit 1
fi
