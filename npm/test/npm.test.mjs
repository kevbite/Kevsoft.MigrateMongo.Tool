import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { binaryPath, isMusl, platformKey } from '../migrate-mongo/lib/platform.js';
import { build } from '../build.mjs';

const launcher = join(dirname(fileURLToPath(import.meta.url)), '..', 'migrate-mongo', 'bin', 'migrate-mongo.js');

function temporaryDirectory(t) {
  const directory = mkdtempSync(join(tmpdir(), 'migrate-mongo-npm-'));
  t.after(() => rmSync(directory, { recursive: true, force: true }));
  return directory;
}

test('glibc is detected from the process report', () => {
  assert.equal(isMusl({ header: { glibcVersionRuntime: '2.39' } }), false);
  assert.equal(isMusl({ header: {} }), true);
});

test('each supported platform maps to its package key', () => {
  const glibc = () => false;
  const musl = () => true;
  assert.equal(platformKey('linux', 'x64', glibc), 'linux-x64');
  assert.equal(platformKey('linux', 'arm64', glibc), 'linux-arm64');
  assert.equal(platformKey('linux', 'x64', musl), 'linux-x64-musl');
  assert.equal(platformKey('linux', 'arm64', musl), 'linux-arm64-musl');
  assert.equal(platformKey('darwin', 'x64', musl), 'darwin-x64');
  assert.equal(platformKey('darwin', 'arm64', glibc), 'darwin-arm64');
  assert.equal(platformKey('win32', 'x64', glibc), 'win32-x64');
  assert.equal(platformKey('win32', 'arm64', glibc), 'win32-arm64');
});

test('unsupported platforms have no package key', () => {
  assert.equal(platformKey('freebsd', 'x64', () => false), undefined);
  assert.equal(platformKey('win32', 'ia32', () => false), undefined);
  assert.equal(platformKey('linux', 's390x', () => false), undefined);
});

test('the binary is resolved from the platform package', () => {
  const requested = [];
  const resolve = (id) => {
    requested.push(id);
    return `/node_modules/${id}`;
  };

  assert.equal(binaryPath({ env: {}, platform: 'linux', key: 'linux-arm64-musl', resolve }),
    '/node_modules/@kevsoft/migrate-mongo-linux-arm64-musl/bin/migrate-mongo');
  assert.equal(binaryPath({ env: {}, platform: 'win32', key: 'win32-x64', resolve }),
    '/node_modules/@kevsoft/migrate-mongo-win32-x64/bin/migrate-mongo.exe');
  assert.deepEqual(requested, ['@kevsoft/migrate-mongo-linux-arm64-musl/bin/migrate-mongo', '@kevsoft/migrate-mongo-win32-x64/bin/migrate-mongo.exe']);
});

test('a missing platform package explains how to get it', () => {
  const resolve = () => {
    throw new Error('Cannot find module');
  };

  assert.throws(() => binaryPath({ env: {}, platform: 'darwin', key: 'darwin-arm64', resolve }),
    /@kevsoft\/migrate-mongo-darwin-arm64 isn't installed.*--omit=optional.*run `npm install` again/s);
});

test('an unsupported platform points at the other ways to install', () => {
  assert.throws(() => binaryPath({ env: {}, platform: 'freebsd', arch: 'x64', key: undefined }),
    /no binary for freebsd-x64\. Use the Docker image or the \.NET tool/);
});

test('MIGRATE_MONGO_BINARY_PATH overrides the platform package', (t) => {
  const file = join(temporaryDirectory(t), 'migrate-mongo');
  writeFileSync(file, '');

  assert.equal(binaryPath({ env: { MIGRATE_MONGO_BINARY_PATH: file }, key: undefined }), file);
  assert.throws(() => binaryPath({ env: { MIGRATE_MONGO_BINARY_PATH: file + '-missing' } }),
    /MIGRATE_MONGO_BINARY_PATH is set to .*migrate-mongo-missing, which doesn't exist\./);
});

test('a relative MIGRATE_MONGO_BINARY_PATH is the file in the current directory, not one on PATH', (t) => {
  const directory = temporaryDirectory(t);
  writeFileSync(join(directory, 'custom-binary'), '');

  assert.equal(binaryPath({ env: { MIGRATE_MONGO_BINARY_PATH: 'custom-binary' }, key: undefined, cwd: directory }),
    join(directory, 'custom-binary'));
  assert.throws(() => binaryPath({ env: { MIGRATE_MONGO_BINARY_PATH: 'custom-binary' }, cwd: tmpdir() + '-elsewhere' }),
    /MIGRATE_MONGO_BINARY_PATH is set to custom-binary, which doesn't exist\./);
});

test('the launcher\'s first line is exactly the shebang, ending in a line feed', () => {
  // A carriage return there (a CRLF checkout) makes Linux and macOS look for a program called "node\r".
  const start = readFileSync(launcher).subarray(0, 20).toString('latin1');
  assert.equal(start, '#!/usr/bin/env node\n');
});

// Node stands in for the binary: the launcher runs `node <args>`, so `-e` scripts show what the binary received.
function runLauncher(args) {
  return spawnSync(process.execPath, [launcher, ...args], {
    env: { ...process.env, MIGRATE_MONGO_BINARY_PATH: process.execPath },
    encoding: 'utf8',
  });
}

test('the launcher passes the arguments through and returns the exit code', () => {
  const result = runLauncher(['-e', 'console.log(JSON.stringify(process.argv.slice(1))); process.exit(7)', 'up', '--env', 'prod "eu"', '']);

  assert.equal(result.status, 7, result.stderr);
  assert.equal(result.stdout.trim(), JSON.stringify(['up', '--env', 'prod "eu"', '']));
});

test('the launcher passes stdin and stderr through', () => {
  const result = spawnSync(process.execPath, [launcher, '-e', 'process.stdin.pipe(process.stderr)'], {
    env: { ...process.env, MIGRATE_MONGO_BINARY_PATH: process.execPath },
    input: 'yes\n',
    encoding: 'utf8',
  });

  assert.equal(result.status, 0);
  assert.equal(result.stderr, 'yes\n');
});

test('the launcher ends with the signal that ended the binary', { skip: process.platform === 'win32' && 'POSIX signals' }, () => {
  const result = runLauncher(['-e', "process.kill(process.pid, 'SIGTERM')"]);

  assert.equal(result.signal, 'SIGTERM');
});

test('the launcher passes SIGTERM on to the binary', { skip: process.platform === 'win32' && 'POSIX signals' }, async () => {
  const { spawn } = await import('node:child_process');
  const child = spawn(process.execPath, [launcher, '-e', "process.on('SIGTERM', () => { console.log('stopping'); process.exit(3); }); console.log('ready'); setInterval(() => {}, 1000);"], {
    env: { ...process.env, MIGRATE_MONGO_BINARY_PATH: process.execPath },
  });
  let output = '';
  await new Promise((resolve) => child.stdout.on('data', (data) => {
    output += data;
    if (output.includes('ready')) resolve();
  }));

  child.kill('SIGTERM');
  const code = await new Promise((resolve) => child.on('exit', resolve));
  assert.equal(code, 3);
  assert.match(output, /stopping/);
});

test('the launcher passes an interrupt sent only to it on to the binary', { skip: process.platform === 'win32' && 'POSIX signals' }, async () => {
  const { spawn } = await import('node:child_process');
  const child = spawn(process.execPath, [launcher, '-e', "process.on('SIGINT', () => { console.log('interrupted'); process.exit(4); }); console.log('ready'); setInterval(() => {}, 1000);"], {
    env: { ...process.env, MIGRATE_MONGO_BINARY_PATH: process.execPath },
  });
  let output = '';
  await new Promise((resolve) => child.stdout.on('data', (data) => {
    output += data;
    if (output.includes('ready')) resolve();
  }));

  child.kill('SIGINT');
  const code = await new Promise((resolve) => child.on('exit', resolve));
  assert.equal(code, 4);
  assert.match(output, /interrupted/);
});

test('the build makes a package per platform found and points the main package at them', (t) => {
  const directory = temporaryDirectory(t);
  const binaries = join(directory, 'aot');
  mkdirSync(join(binaries, 'aot-linux-musl-arm64'), { recursive: true });
  writeFileSync(join(binaries, 'aot-linux-musl-arm64', 'migrate-mongo'), 'linux binary');
  mkdirSync(join(binaries, 'aot-win-x64'), { recursive: true });
  writeFileSync(join(binaries, 'aot-win-x64', 'migrate-mongo.exe'), 'windows binary');
  const out = join(directory, 'out');

  build({ version: '1.2.3-beta.1', binaries, out, pack: false });

  const musl = JSON.parse(readFileSync(join(out, 'migrate-mongo-linux-arm64-musl', 'package.json'), 'utf8'));
  assert.equal(musl.name, '@kevsoft/migrate-mongo-linux-arm64-musl');
  assert.equal(musl.version, '1.2.3-beta.1');
  assert.deepEqual([musl.os, musl.cpu, musl.libc], [['linux'], ['arm64'], ['musl']]);
  assert.equal(readFileSync(join(out, 'migrate-mongo-linux-arm64-musl', 'bin', 'migrate-mongo'), 'utf8'), 'linux binary');

  const windows = JSON.parse(readFileSync(join(out, 'migrate-mongo-win32-x64', 'package.json'), 'utf8'));
  assert.deepEqual([windows.os, windows.cpu, windows.libc], [['win32'], ['x64'], undefined]);
  assert.equal(readFileSync(join(out, 'migrate-mongo-win32-x64', 'bin', 'migrate-mongo.exe'), 'utf8'), 'windows binary');

  const main = JSON.parse(readFileSync(join(out, 'migrate-mongo', 'package.json'), 'utf8'));
  assert.equal(main.name, '@kevsoft/migrate-mongo');
  assert.equal(main.version, '1.2.3-beta.1');
  assert.deepEqual(main.optionalDependencies, {
    '@kevsoft/migrate-mongo-linux-arm64-musl': '1.2.3-beta.1',
    '@kevsoft/migrate-mongo-win32-x64': '1.2.3-beta.1',
  });
  assert.deepEqual(main.bin, { 'migrate-mongo': 'bin/migrate-mongo.js', 'kevsoft-migrate-mongo': 'bin/migrate-mongo.js' });
  assert.deepEqual(readdirSync(join(out, 'migrate-mongo')).sort(), ['LICENSE', 'README.md', 'bin', 'globals.d.ts', 'index.d.ts', 'index.js', 'lib', 'package.json']);
});

test('the build records the commit as every package\'s gitHead', (t) => {
  const directory = temporaryDirectory(t);
  const binaries = join(directory, 'aot');
  mkdirSync(join(binaries, 'aot-linux-x64'), { recursive: true });
  writeFileSync(join(binaries, 'aot-linux-x64', 'migrate-mongo'), 'linux binary');
  const out = join(directory, 'out');
  const commit = '0123456789abcdef0123456789abcdef01234567';

  build({ version: '1.2.3', binaries, out, commit, pack: false });

  for (const name of ['migrate-mongo', 'migrate-mongo-linux-x64']) {
    assert.equal(JSON.parse(readFileSync(join(out, name, 'package.json'), 'utf8')).gitHead, commit);
  }
  assert.throws(() => build({ version: '1.2.3', binaries, out, commit: 'main', pack: false }), /--commit must be a full commit SHA/);
});

test('the build refuses a version that npm would not accept', (t) => {
  const out = join(temporaryDirectory(t), 'out');

  assert.throws(() => build({ version: 'v1.2', out, pack: false }), /--version must be a semantic version/);
});
