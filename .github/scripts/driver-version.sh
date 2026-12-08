#!/usr/bin/env bash
# Prints a MongoDB.Driver version:
#   floor       the lowest supported version, which the libraries declare (MongoDriverVersion in Directory.Build.props)
#   tool        the version the tool ships with (ToolMongoDriverVersion in Directory.Build.props)
#   latest      the newest stable release on nuget.org
#   prerelease  the newest version on nuget.org, prereleases included
# Anything else is printed as it is.
set -euo pipefail

props="$(dirname "${BASH_SOURCE[0]}")/../../Directory.Build.props"
property() { sed -nE "s#.*<$1[^>]*>([^<]+)</$1>.*#\1#p" "$props"; }

case "${1:?usage: driver-version.sh floor|tool|latest|prerelease|<version>}" in
  floor)
    property MongoDriverVersion
    ;;
  tool)
    property ToolMongoDriverVersion
    ;;
  latest | prerelease)
    # The flat container lists versions in ascending order.
    filter='.versions | last'
    if [ "$1" = latest ]; then filter='[.versions[] | select(contains("-") | not)] | last'; fi
    curl -fsSL --retry 3 https://api.nuget.org/v3-flatcontainer/mongodb.driver/index.json | jq -r "$filter"
    ;;
  *)
    echo "$1"
    ;;
esac
