#!/usr/bin/env bash
# Pushes a folder of NuGet packages to nuget.org, in a way that's safe to run again for the same version: a re-run of a
# release that failed part-way pushes only what's missing.
#
#   NUGET_API_KEY=... publish-nuget.sh <folder>
#
# - A package version that's already on nuget.org, built from the same commit (the nuspec's repository commit), is
#   skipped. One built from another commit fails the step before anything is pushed: that version is taken.
# - The rest are pushed, the tool's runtime-specific packages before the pointer package that refers to them.
#   --skip-duplicate covers a package pushed moments ago that nuget.org doesn't list yet.
# - Then the symbol packages (.snupkg, the libraries') that nuget.org doesn't serve yet, whether or not their package
#   was pushed this time, so a re-run completes symbols that failed after their package went up. They're pushed on
#   their own: `dotnet nuget push` sends a package's symbols only when it pushes the package, never when nuget.org
#   already has it. One that nuget.org serves already is skipped, since uploading it again would replace it.
#   --skip-duplicate covers symbols uploaded moments ago that nuget.org is still validating.
#
# DRY_RUN=1 prints the pushes instead of running them.
set -euo pipefail

folder=${1:?usage: publish-nuget.sh <folder>}
run() { if [ -n "${DRY_RUN:-}" ]; then echo "would run: ${*/$NUGET_API_KEY/***}"; else "$@"; fi; }
element() { sed -nE "s|.*<$1>([^<]+)</$1>.*|\1|p" | head -n 1; }
commit_of() { sed -nE 's|.*<repository [^>]*commit="([0-9a-f]+)".*|\1|p' | head -n 1; }
: "${NUGET_API_KEY:?NUGET_API_KEY must be set}"

published=$(mktemp)
trap 'rm -f "$published"' EXIT
packages=()
pointers=()
symbols=()
failed=0
for package in "$folder"/*.nupkg; do
  nuspec=$(unzip -p "$package" '*.nuspec')
  id=$(element id <<< "$nuspec")
  version=$(element version <<< "$nuspec")
  commit=$(commit_of <<< "$nuspec")
  url="https://api.nuget.org/v3-flatcontainer/${id,,}/${version,,}/${id,,}.nuspec"
  status=$(curl -sS --retry 3 -o "$published" -w '%{http_code}' "$url")
  case "$status" in
    200)
      on_nuget=$(commit_of < "$published")
      if [ -z "$commit" ] || [ "$on_nuget" != "$commit" ]; then
        echo "::error::$id $version is already on nuget.org, built from commit ${on_nuget:-unknown}, not ${commit:-unknown}"
        failed=1
        continue
      fi
      echo "$id $version is already on nuget.org"
      listed=1
      ;;
    404)
      listed=0
      if [ "$id" = Kevsoft.MigrateMongo.Tool ]; then pointers+=("$package"); else packages+=("$package"); fi
      ;;
    *)
      echo "::error::Couldn't check for $id $version on nuget.org: HTTP $status from $url"
      exit 1
      ;;
  esac

  # The symbols, if this package has them: nuget.org's symbol package download, which redirects to the file when
  # nuget.org serves it. One byte is enough to tell.
  symbol_package="${package%.nupkg}.snupkg"
  if [ -f "$symbol_package" ]; then
    url="https://www.nuget.org/api/v2/symbolpackage/$id/$version"
    status=$(curl -sS --retry 3 -L -r 0-0 -o /dev/null -w '%{http_code}' "$url")
    case "$status" in
      200 | 206) echo "$id $version's symbols are already on nuget.org" ;;
      404)
        if [ "$listed" -eq 1 ]; then echo "$id $version's symbols aren't on nuget.org"; fi
        symbols+=("$symbol_package")
        ;;
      *)
        echo "::error::Couldn't check for $id $version's symbols on nuget.org: HTTP $status from $url"
        exit 1
        ;;
    esac
  fi
done

if [ "$failed" -ne 0 ]; then
  exit 1
fi

for package in "${packages[@]}" "${pointers[@]}"; do
  run dotnet nuget push "$package" --api-key "$NUGET_API_KEY" --source https://api.nuget.org/v3/index.json --skip-duplicate --no-symbols
done
for symbol_package in "${symbols[@]}"; do
  run dotnet nuget push "$symbol_package" --api-key "$NUGET_API_KEY" --source https://api.nuget.org/v3/index.json --skip-duplicate
done
echo "$(( ${#packages[@]} + ${#pointers[@]} )) packages and ${#symbols[@]} symbol packages pushed${DRY_RUN:+ (dry run)}"
