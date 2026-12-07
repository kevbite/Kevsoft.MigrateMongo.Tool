#!/usr/bin/env bash
# Checks a folder of NuGet packages before they're published. CI runs it on the set the release pushes (the build
# job's packages plus the aot job's tool packages), and the release runs it again just before pushing.
#
#   check-packages.sh <folder> [<version>]
#
# - The package IDs are exactly those in .github/nuget-packages.txt.
# - Every package has the same version, and with <version>, that one.
set -euo pipefail

folder=${1:?usage: check-packages.sh <folder> [<version>]}
expected_version=${2:-}
repository=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)

shopt -s nullglob
packages=("$folder"/*.nupkg)
if [ ${#packages[@]} -eq 0 ]; then
  echo "::error::No .nupkg files in $folder"
  exit 1
fi

nuspec() { unzip -p "$1" '*.nuspec'; }
element() { sed -nE "s|.*<$1>([^<]+)</$1>.*|\1|p" | head -n 1; }

failed=0
ids=()
versions=()
for package in "${packages[@]}"; do
  ids+=("$(nuspec "$package" | element id)")
  versions+=("$(nuspec "$package" | element version)")
done

expected=$(sed -e 's/#.*//' -e 's/[[:space:]]//g' -e '/^$/d' "$repository/.github/nuget-packages.txt" | sort)
actual=$(printf '%s\n' "${ids[@]}" | sort)
if [ "$expected" != "$actual" ]; then
  echo "::error::The packages aren't the ones in .github/nuget-packages.txt (< expected, > built):"
  diff <(echo "$expected") <(echo "$actual") | grep '^[<>]' || true
  failed=1
fi

distinct=$(printf '%s\n' "${versions[@]}" | sort -u)
if [ "$(echo "$distinct" | wc -l)" -ne 1 ]; then
  echo "::error::The packages have more than one version: $(echo "$distinct" | tr '\n' ' ')"
  failed=1
elif [ -n "$expected_version" ] && [ "$distinct" != "$expected_version" ]; then
  echo "::error::The packages are version $distinct, not $expected_version"
  failed=1
fi

if [ "$failed" -ne 0 ]; then
  exit 1
fi

echo "${#packages[@]} packages, version $distinct:"
printf '  %s\n' "${ids[@]}" | sort
