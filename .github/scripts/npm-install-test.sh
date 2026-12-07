#!/bin/sh
# Installs the packed npm packages into a new project with npm, Yarn 1 (classic) or pnpm, as a user would, and runs
# the tool through the launcher: version, init, the project's own install, create, and the project's type check.
# POSIX sh, so it runs in node:*-alpine too.
#
#   npm-install-test.sh <npm|yarn|pnpm> <tarballs folder> <platform package key> <text the version must contain>
#
# Run it from the folder that holds <tarballs folder>; it makes demo-<manager> next to it.
#
# The packages' versions aren't on the registry, so for Yarn and pnpm the main package comes from its tarball and every
# platform package is pointed at its tarball (Yarn's resolutions, pnpm's overrides). Each manager then reads the
# platform packages' os, cpu and libc and installs only the ones for this machine, as from the registry: that's what
# differs between them (Yarn 1 ignores libc, so on Linux it installs the glibc and musl packages both, and the launcher
# picks). npm installs the main and this platform's tarballs directly.
set -eu

manager=${1:?usage: npm-install-test.sh <npm|yarn|pnpm> <tarballs folder> <platform> <expected version text>}
tarballs=${2:?}
platform=${3:?}
expected=${4:?}
yarn_version=1.22.22
pnpm_version=12.26.0

main=$(cd "$tarballs" && ls kevsoft-migrate-mongo-[0-9]*.tgz)
mine=$(cd "$tarballs" && ls "kevsoft-migrate-mongo-$platform-"[0-9]*.tgz)
directory="demo-$manager"
mkdir "$directory"

# A package.json whose only dependency is the main package's tarball, and every platform package's tarball as an
# override where the manager reads it: package.json "resolutions" for Yarn, pnpm-workspace.yaml "overrides" for pnpm
# (pnpm 11 and later ignore the "pnpm" field in package.json; JSON is YAML).
write_package_json() {
  # shellcheck disable=SC2016 # the single-quoted program is JavaScript, with its own ${...}
  for tarball in "$tarballs"/kevsoft-migrate-mongo-*.tgz; do
    name=$(tar -xOzf "$tarball" package/package.json | node -p 'JSON.parse(require("fs").readFileSync(0, "utf8")).name')
    echo "$name $(basename "$tarball")"
  done | node -e '
    const fs = require("fs");
    const [tarballs, main, manager, directory] = process.argv.slice(1);
    const write = (file, json) => fs.writeFileSync(`${directory}/${file}`, JSON.stringify(json, null, 2) + "\n");
    const overrides = {};
    for (const line of fs.readFileSync(0, "utf8").trim().split("\n")) {
      const [name, file] = line.split(" ");
      if (file !== main) overrides[name] = `file:../${tarballs}/${file}`;
    }
    const project = { name: "demo", version: "1.0.0", private: true };
    project.devDependencies = { "@kevsoft/migrate-mongo": `file:../${tarballs}/${main}` };
    if (manager === "yarn") project.resolutions = overrides;
    else write("pnpm-workspace.yaml", { overrides });
    write("package.json", project);
  ' "$tarballs" "$main" "$manager" "$directory"
}

# bin <name> <arguments>: runs one of the package's commands (migrate-mongo, or its alias kevsoft-migrate-mongo) the
# manager's way. npx --no fails rather than fetching a package of that name from the registry if it isn't installed.
case "$manager" in
  npm)
    cd "$directory"
    npm init -y > /dev/null
    npm install --no-audit --no-fund -D "../$tarballs/$main" "../$tarballs/$mine"
    bin() { npx --no "$@"; }
    install() { npm install --no-audit --no-fund; }
    run_script() { npm run "$1"; }
    ;;
  yarn)
    write_package_json
    cd "$directory"
    yarn() { npx --yes "yarn@$yarn_version" "$@"; }
    yarn install --non-interactive --no-progress
    bin() { yarn --silent run "$@"; }
    install() { yarn install --non-interactive --no-progress; }
    run_script() { yarn run "$1"; }
    ;;
  pnpm)
    write_package_json
    cd "$directory"
    pnpm() { npx --yes "pnpm@$pnpm_version" "$@"; }
    # Not frozen, as on a developer's machine: in CI pnpm would otherwise refuse to change the lockfile when init adds
    # TypeScript.
    install() { pnpm install --no-frozen-lockfile; }
    install
    bin() { pnpm exec "$@"; }
    run_script() { pnpm run "$1"; }
    ;;
  *)
    echo "Unknown package manager: $manager" >&2
    exit 2
    ;;
esac

bin migrate-mongo version | tee version.txt
grep -qF "$expected" version.txt || { echo "Expected '$expected' in the version" >&2; exit 1; }
# In the order init's own next steps give: install what init added (TypeScript), then create a migration.
bin kevsoft-migrate-mongo init --js
install
bin migrate-mongo create AddUsers
run_script typecheck
