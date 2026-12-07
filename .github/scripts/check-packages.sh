#!/usr/bin/env bash
# Checks a folder of NuGet packages before they're published. CI runs it on the set the release pushes (the build
# job's packages plus the aot job's tool packages), and the release runs it again just before pushing.
#
#   check-packages.sh <folder> [<version>]
#
# - The package IDs are exactly those in .github/nuget-packages.txt, and every symbol package (.snupkg) is one of theirs.
# - Every package has the same version, and with <version>, that one.
# - The libraries declare the MongoDB.Driver floor (MongoDriverVersion) as their minimum, and the tool's
#   framework-dependent package carries the driver the tool ships with (ToolMongoDriverVersion), along with every other
#   assembly its deps.json lists. The Native AOT packages' driver is checked by running `migrate-mongo version` in the
#   aot job.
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

# A symbol package goes with its package, so the ID list covers it too: the release attaches both.
for symbols in "$folder"/*.snupkg; do
  if [ ! -f "${symbols%.snupkg}.nupkg" ]; then
    echo "::error::$(basename "$symbols") is a symbol package with no package of its own in $folder"
    failed=1
  fi
done

distinct=$(printf '%s\n' "${versions[@]}" | sort -u)
if [ "$(echo "$distinct" | wc -l)" -ne 1 ]; then
  echo "::error::The packages have more than one version: $(echo "$distinct" | tr '\n' ' ')"
  failed=1
elif [ -n "$expected_version" ] && [ "$distinct" != "$expected_version" ]; then
  echo "::error::The packages are version $distinct, not $expected_version"
  failed=1
fi

floor=$("$repository/.github/scripts/driver-version.sh" floor)
tool=$("$repository/.github/scripts/driver-version.sh" tool)
declared=0
for package in "${packages[@]}"; do
  while read -r dependency range; do
    declared=1
    if [ "$range" != "$floor" ]; then
      echo "::error::$(basename "$package") depends on $dependency $range, not the floor $floor"
      failed=1
    fi
  done < <(nuspec "$package" | sed -nE 's|.*<dependency id="(MongoDB\.Driver[^"]*)" version="([^"]+)".*|\1 \2|p' | sort -u)
done
if [ "$declared" -eq 0 ]; then
  echo "::error::No package depends on MongoDB.Driver"
  failed=1
fi

for package in "$folder"/Kevsoft.MigrateMongo.Tool.any.*.nupkg; do
  files=$(unzip -Z1 "$package")
  deps_file=$(grep -m 1 -E '^tools/[^/]+/any/migrate-mongo\.deps\.json$' <<< "$files" || true)
  if [ -z "$deps_file" ]; then
    echo "::error::$(basename "$package") has no migrate-mongo.deps.json"
    failed=1
    continue
  fi

  # The driver must be one of the tool's runtime assemblies, not only named: a reference that isn't published
  # (PrivateAssets="all" implies Publish="false") is still in deps.json, but without its assembly.
  deps=$(unzip -p "$package" "$deps_file")
  driver=$(jq --arg library "MongoDB.Driver/$tool" '[.targets[][$library].runtime // {} | keys[]] | length' <<< "$deps")
  if [ "$driver" -eq 0 ]; then
    echo "::error::$(basename "$package") doesn't carry MongoDB.Driver $tool"
    failed=1
  fi

  # And every runtime assembly deps.json lists must be in the package.
  while read -r assembly; do
    if ! grep -qxF "$(dirname "$deps_file")/$assembly" <<< "$files"; then
      echo "::error::$(basename "$package") doesn't contain $assembly, which migrate-mongo.deps.json lists"
      failed=1
    fi
  done < <(jq -r '[.targets[][] | .runtime // {} | keys[] | split("/") | last] | unique[]' <<< "$deps")
done

if [ "$failed" -ne 0 ]; then
  exit 1
fi

echo "${#packages[@]} packages, version $distinct; the libraries need MongoDB.Driver $floor or later, the tool ships $tool:"
printf '  %s\n' "${ids[@]}" | sort
