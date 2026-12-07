#!/usr/bin/env bash
# Fails unless a tag can be released: the release workflow's first job, which every other job waits for.
#
#   check-release-tag.sh <tag> <commit> [<branch>]
#
# - The tag is v<major>.<minor>.<patch>, optionally with a SemVer pre-release suffix (v1.2.0-beta.1), which MinVer,
#   npm and Docker all accept. No build metadata (+...): Docker tags can't hold it.
# - The tag points at <commit>, the commit the workflow is building (it hasn't been moved since it was pushed).
# - <commit> is on origin/<branch> (main by default), so only reviewed, merged code is released. Needs the branch's
#   history: check out with fetch-depth: 0.
set -euo pipefail

tag=${1:?usage: check-release-tag.sh <tag> <commit> [<branch>]}
commit=${2:?usage: check-release-tag.sh <tag> <commit> [<branch>]}
branch=${3:-main}

number='(0|[1-9][0-9]*)'
identifier='(0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)'
if ! [[ "$tag" =~ ^v$number\.$number\.$number(-$identifier(\.$identifier)*)?$ ]]; then
  echo "::error::$tag isn't a release tag: use v<major>.<minor>.<patch>, or v<major>.<minor>.<patch>-<pre-release> such as v1.2.0-beta.1"
  exit 1
fi

tagged=$(git rev-parse --verify --quiet "refs/tags/$tag^{commit}") || {
  echo "::error::There's no tag $tag in this checkout"
  exit 1
}
if [ "$tagged" != "$commit" ]; then
  echo "::error::$tag points at $tagged, not $commit, which this run is building: it was moved after it was pushed"
  exit 1
fi

if ! git rev-parse --verify --quiet "refs/remotes/origin/$branch" > /dev/null; then
  echo "::error::There's no origin/$branch in this checkout (check out with fetch-depth: 0)"
  exit 1
fi
if ! git merge-base --is-ancestor "$commit" "refs/remotes/origin/$branch"; then
  echo "::error::$tag is on $commit, which isn't on $branch: release from a commit that has been merged to $branch"
  exit 1
fi

echo "$tag ($commit) is on $branch and can be released"
