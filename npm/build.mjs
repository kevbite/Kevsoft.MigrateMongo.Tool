#!/usr/bin/env node
// Builds the npm packages from the Native AOT binaries:
//
//   node npm/build.mjs --version 1.2.3 --binaries <dir> --out <dir> [--commit <sha>]
//
// <dir> holds a folder per runtime identifier, named aot-<rid> as CI uploads them, each with migrate-mongo or
// migrate-mongo.exe. Every platform found becomes a @kevsoft/migrate-mongo-<platform> package and an optional dependency
// of @kevsoft/migrate-mongo. Without --binaries only the main package is built. Tarballs go in <out>/tarballs.
// --commit records the commit the packages were built from as each package's gitHead, which the release uses to tell a
// re-run (same commit, skip) from a clash (another commit already published this version).

import { chmodSync, cpSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { packages } from './migrate-mongo/lib/platform.js';

/** .NET runtime identifiers and the npm platform each one is published as. */
export const runtimes = {
  'linux-x64': { key: 'linux-x64', os: 'linux', cpu: 'x64', libc: 'glibc' },
  'linux-arm64': { key: 'linux-arm64', os: 'linux', cpu: 'arm64', libc: 'glibc' },
  'linux-musl-x64': { key: 'linux-x64-musl', os: 'linux', cpu: 'x64', libc: 'musl' },
  'linux-musl-arm64': { key: 'linux-arm64-musl', os: 'linux', cpu: 'arm64', libc: 'musl' },
  'osx-x64': { key: 'darwin-x64', os: 'darwin', cpu: 'x64' },
  'osx-arm64': { key: 'darwin-arm64', os: 'darwin', cpu: 'arm64' },
  'win-x64': { key: 'win32-x64', os: 'win32', cpu: 'x64' },
  'win-arm64': { key: 'win32-arm64', os: 'win32', cpu: 'arm64' },
};

const root = dirname(fileURLToPath(import.meta.url));
const repository = resolve(root, '..');

export function build({ version, binaries, out, commit, pack = true }) {
  if (!/^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$/.test(version ?? '')) {
    throw new Error(`--version must be a semantic version such as 1.2.3 or 1.2.3-beta.1, not '${version}'.`);
  }

  if (commit !== undefined && !/^[0-9a-f]{40}$/.test(commit)) {
    throw new Error(`--commit must be a full commit SHA, not '${commit}'.`);
  }

  const gitHead = commit ? { gitHead: commit } : {};

  // npm pack runs in each package's directory, so relative paths must not reach it.
  out = resolve(out);
  rmSync(out, { recursive: true, force: true });
  mkdirSync(out, { recursive: true });
  const main = JSON.parse(readFileSync(join(root, 'migrate-mongo', 'package.json'), 'utf8'));
  const optionalDependencies = {};
  const directories = [];

  for (const [rid, platform] of Object.entries(runtimes)) {
    const source = binaries && join(binaries, `aot-${rid}`);
    if (!source || !existsSync(source)) {
      continue;
    }

    const name = packages[platform.key];
    const file = platform.os === 'win32' ? 'migrate-mongo.exe' : 'migrate-mongo';
    const directory = join(out, name.replace('@kevsoft/', ''));
    mkdirSync(join(directory, 'bin'), { recursive: true });
    cpSync(join(source, file), join(directory, 'bin', file));
    chmodSync(join(directory, 'bin', file), 0o755);
    writeJson(join(directory, 'package.json'), {
      name,
      version,
      description: `The ${platform.key} binary for @kevsoft/migrate-mongo.`,
      repository: main.repository,
      license: main.license,
      os: [platform.os],
      cpu: [platform.cpu],
      ...(platform.libc ? { libc: [platform.libc] } : {}),
      files: ['bin'],
      preferUnplugged: true,
      ...gitHead,
    });
    writeFileSync(
      join(directory, 'README.md'),
      `# ${name}\n\nThe ${platform.key} binary for [@kevsoft/migrate-mongo](https://www.npmjs.com/package/@kevsoft/migrate-mongo). ` +
        'Install that package rather than this one.\n',
    );
    cpSync(join(repository, 'LICENSE'), join(directory, 'LICENSE'));
    optionalDependencies[name] = version;
    directories.push(directory);
  }

  const directory = join(out, 'migrate-mongo');
  cpSync(join(root, 'migrate-mongo'), directory, { recursive: true });
  cpSync(join(repository, 'LICENSE'), join(directory, 'LICENSE'));
  writeJson(join(directory, 'package.json'), {
    ...main,
    version,
    ...(Object.keys(optionalDependencies).length ? { optionalDependencies } : {}),
    ...gitHead,
  });
  // The main package goes last: it's published after the platform packages it depends on.
  directories.push(directory);

  if (pack) {
    const tarballs = join(out, 'tarballs');
    mkdirSync(tarballs, { recursive: true });
    for (const packageDirectory of directories) {
      execFileSync('npm', ['pack', '--pack-destination', tarballs, '--loglevel', 'warn'], {
        cwd: packageDirectory,
        stdio: ['ignore', 'ignore', 'inherit'],
        shell: process.platform === 'win32',
      });
    }
  }

  return directories;
}

function writeJson(path, value) {
  writeFileSync(path, JSON.stringify(value, null, 2) + '\n');
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const { values } = parseArgs({
    options: {
      version: { type: 'string' },
      binaries: { type: 'string' },
      out: { type: 'string', default: join(repository, 'artifacts', 'npm') },
      commit: { type: 'string' },
      'no-pack': { type: 'boolean', default: false },
    },
  });
  const directories = build({
    version: values.version,
    binaries: values.binaries,
    out: values.out,
    commit: values.commit,
    pack: !values['no-pack'],
  });
  for (const directory of directories) {
    console.log(`Built ${directory}`);
  }
}
