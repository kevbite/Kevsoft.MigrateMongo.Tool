#!/usr/bin/env bash
# Prints the newest stable MongoDB.Driver that's at least three days old (nuget.config's minimum age) if it's newer
# than the one the tool ships with (ToolMongoDriverVersion), and nothing if the tool is up to date. The nightly
# workflow opens an issue with it, since Dependabot ignores MongoDB.Driver: it can't tell the tool's pin from the
# libraries' floor, which must not move.
#
#   driver-update.sh [<minimum age in hours>]
set -euo pipefail

minimum_age_hours=${1:-72}
pinned=$("$(dirname "${BASH_SOURCE[0]}")/driver-version.sh" tool)
cutoff=$(( $(date -u +%s) - minimum_age_hours * 3600 ))

# Stable versions newer than the pin, newest first. The flat container lists versions in ascending order.
newer=$(curl -fsSL --retry 3 https://api.nuget.org/v3-flatcontainer/mongodb.driver/index.json |
  jq -r '.versions[] | select(contains("-") | not)' |
  { cat; echo "$pinned"; } | sort -V -u | sed -n "/^${pinned//./\\.}\$/,\$p" | tail -n +2 | sort -V -r)

for version in $newer; do
  published=$(curl -fsSL --retry 3 --compressed \
    "https://api.nuget.org/v3/registration5-gz-semver2/mongodb.driver/$version.json" | jq -r '.published')
  # Unlisted versions have a 1900 publish date.
  if [[ "$published" == 1900-* ]]; then
    continue
  fi

  if [ "$(date -u -d "$published" +%s)" -le "$cutoff" ]; then
    echo "$version"
    exit 0
  fi
done
