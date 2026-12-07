#!/bin/sh
# Installs the packed npm packages into a new project with npm, Yarn 1 (classic) or pnpm, as a user would, and runs
# the tool through the launcher: version, init, the project's own install, create, and the project's type check.
# POSIX sh, so it runs in node:*-alpine too.
#
#   npm-install-test.sh <npm|yarn|pnpm> <tarballs folder> <platform package key> <text the version must contain>
#
# Run it from the folder that holds <tarballs folder>; it makes demo-<manager> next to it.
#
# The packages' versions aren't on npmjs.org, so npm-registry.mjs serves every tarball in the folder as a registry and
# the project gets the @kevsoft scope from it (everything else, TypeScript say, still comes from npmjs.org). The project
# then adds @kevsoft/migrate-mongo@<version> and the manager picks the platform packages from its optionalDependencies,
# just as from npmjs.org: that's what differs between the managers (Yarn 1 ignores libc, so on Linux it installs the
# glibc and musl packages both, and the launcher picks). Feeding the tarballs to Yarn 1 through "resolutions" instead
# would fail: Yarn 1 adds every resolution to the project as a dependency that isn't optional, so it refuses the other
# platforms' packages as incompatible.
set -eu

manager=${1:?usage: npm-install-test.sh <npm|yarn|pnpm> <tarballs folder> <platform> <expected version text>}
tarballs=${2:?}
platform=${3:?}
expected=${4:?}
yarn_version=1.22.22
pnpm_version=12.26.0

scripts=$(cd "$(dirname "$0")" && pwd)
main=$(cd "$tarballs" && ls kevsoft-migrate-mongo-[0-9]*.tgz)
version=${main#kevsoft-migrate-mongo-}
version=${version%.tgz}
directory="demo-$manager"
mkdir "$directory"

# The registry, on a free port; its output goes to a file so it can't hold the step's output open. Stopped on exit.
# It reads and hashes every tarball before it's ready (about 2s for eight Native AOT binaries), so allow up to a minute.
url_file="$PWD/registry-$manager.url"
log="$PWD/registry-$manager.log"
rm -f "$url_file"
node "$scripts/npm-registry.mjs" "$tarballs" "$url_file" > "$log" 2>&1 &
registry=$!
trap 'kill "$registry" 2> /dev/null || :; cat "$log" >&2' EXIT
tries=0
until [ -s "$url_file" ]; do
  tries=$((tries + 1))
  if [ "$tries" -gt 600 ] || ! kill -0 "$registry" 2> /dev/null; then
    echo "The registry didn't start." >&2
    exit 1
  fi
  sleep 0.1
done

cd "$directory"
echo '{ "name": "demo", "version": "1.0.0", "private": true }' > package.json
echo "@kevsoft:registry=$(cat "$url_file")" > .npmrc
package="@kevsoft/migrate-mongo@$version"

# bin <name> <arguments>: runs one of the package's commands (migrate-mongo, or its alias kevsoft-migrate-mongo) the
# manager's way. npx --no fails rather than fetching a package of that name from the registry if it isn't installed.
case "$manager" in
  npm)
    npm install --no-audit --no-fund -D "$package"
    bin() { npx --no "$@"; }
    install() { npm install --no-audit --no-fund; }
    run_script() { npm run "$1"; }
    ;;
  yarn)
    yarn() { npx --yes "yarn@$yarn_version" "$@"; }
    yarn add --non-interactive --no-progress -D "$package"
    bin() { yarn --silent run "$@"; }
    install() { yarn install --non-interactive --no-progress; }
    run_script() { yarn run "$1"; }
    ;;
  pnpm)
    pnpm() { npx --yes "pnpm@$pnpm_version" "$@"; }
    pnpm add -D "$package"
    # Not frozen, as on a developer's machine: in CI pnpm would otherwise refuse to change the lockfile when init adds
    # TypeScript.
    install() { pnpm install --no-frozen-lockfile; }
    bin() { pnpm exec "$@"; }
    run_script() { pnpm run "$1"; }
    ;;
  *)
    echo "Unknown package manager: $manager" >&2
    exit 2
    ;;
esac

# The platform packages the launcher can find (it resolves them from the main package), which must include this one.
# shellcheck disable=SC2016 # the single-quoted program is JavaScript, with its own ${...}
installed=$(node -e '
  const { createRequire } = require("node:module");
  const main = require.resolve("@kevsoft/migrate-mongo/package.json");
  const { optionalDependencies } = require(main);
  const found = Object.keys(optionalDependencies).filter((name) => {
    try { return createRequire(main).resolve(`${name}/package.json`); } catch { return false; }
  });
  console.log(found.join(" "));
')
echo "Platform packages installed: $installed"
case " $installed " in
  *" @kevsoft/migrate-mongo-$platform "*) ;;
  *) echo "Expected @kevsoft/migrate-mongo-$platform to be installed." >&2; exit 1 ;;
esac

bin migrate-mongo version | tee version.txt
grep -qF "$expected" version.txt || { echo "Expected '$expected' in the version" >&2; exit 1; }
# In the order init's own next steps give: install what init added (TypeScript), then create a migration.
bin kevsoft-migrate-mongo init --js
install
bin migrate-mongo create AddUsers
run_script typecheck
