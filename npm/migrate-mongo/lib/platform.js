// Finds the native migrate-mongo binary for this machine. Each platform's binary is in its own package
// (@kevsoft/migrate-mongo-<platform>-<arch>[-musl]), an optional dependency that npm only installs where it runs.

import { createRequire } from 'node:module';
import { existsSync } from 'node:fs';
import { resolve as resolvePath } from 'node:path';

const require = createRequire(import.meta.url);

export const packages = {
  'linux-x64': '@kevsoft/migrate-mongo-linux-x64',
  'linux-arm64': '@kevsoft/migrate-mongo-linux-arm64',
  'linux-x64-musl': '@kevsoft/migrate-mongo-linux-x64-musl',
  'linux-arm64-musl': '@kevsoft/migrate-mongo-linux-arm64-musl',
  'darwin-x64': '@kevsoft/migrate-mongo-darwin-x64',
  'darwin-arm64': '@kevsoft/migrate-mongo-darwin-arm64',
  'win32-x64': '@kevsoft/migrate-mongo-win32-x64',
  'win32-arm64': '@kevsoft/migrate-mongo-win32-arm64',
};

/** True on Linux distributions that use musl rather than glibc, such as Alpine. */
export function isMusl(report = process.report?.getReport?.()) {
  return !report?.header?.glibcVersionRuntime;
}

/** The key into `packages` for a platform and architecture, or undefined if there's no build for it. */
export function platformKey(platform = process.platform, arch = process.arch, musl = () => isMusl()) {
  const key = platform === 'linux' && musl() ? `${platform}-${arch}-musl` : `${platform}-${arch}`;
  return Object.hasOwn(packages, key) ? key : undefined;
}

/**
 * The absolute path of the binary to run: MIGRATE_MONGO_BINARY_PATH if it's set (relative to the current directory),
 * otherwise the one in this platform's package. Throws an error with a message for the user when there isn't one.
 */
export function binaryPath({
  env = process.env,
  platform = process.platform,
  arch = process.arch,
  key = platformKey(platform, arch),
  resolve = (id) => require.resolve(id),
  cwd = process.cwd(),
} = {}) {
  if (env.MIGRATE_MONGO_BINARY_PATH) {
    // Absolute, so spawn runs this file rather than searching PATH for a bare name.
    const file = resolvePath(cwd, env.MIGRATE_MONGO_BINARY_PATH);
    if (!existsSync(file)) {
      throw new Error(`MIGRATE_MONGO_BINARY_PATH is set to ${env.MIGRATE_MONGO_BINARY_PATH}, which doesn't exist.`);
    }

    return file;
  }

  if (!key) {
    throw new Error(
      `@kevsoft/migrate-mongo has no binary for ${platform}-${arch}. Use the Docker image or the .NET tool instead: ` +
        'https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/wiki/Installation',
    );
  }

  const name = packages[key];
  const file = platform === 'win32' ? 'migrate-mongo.exe' : 'migrate-mongo';
  try {
    return resolve(`${name}/bin/${file}`);
  } catch {
    throw new Error(
      `${name} isn't installed, so there's no migrate-mongo binary for this machine. ` +
        'npm leaves it out when optional dependencies are omitted (--omit=optional) or when node_modules came from ' +
        'another platform; run `npm install` again on this machine.',
    );
  }
}
