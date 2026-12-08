#!/usr/bin/env node
// A read-only npm registry for the install test (npm-install-test.sh). It serves the packed tarballs in a folder as
// packages, so npm, Yarn and pnpm install @kevsoft/migrate-mongo as they would from npmjs.org: they read its
// optionalDependencies and each picks the platform packages for this machine by their os, cpu and libc.
//
//   node npm-registry.mjs <tarballs folder> <url file>
//
// It listens on a free port on 127.0.0.1 and writes its URL to <url file> once it's ready, then serves until it's
// stopped. It knows only the packages in the folder (one version of each) and answers 404 for anything else, so point
// only the @kevsoft scope at it. No dependencies, so it runs wherever Node does, in node:*-alpine too.

import { createHash } from 'node:crypto';
import { readdirSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { join } from 'node:path';
import { gunzipSync } from 'node:zlib';

const [folder, urlFile] = process.argv.slice(2);
if (!folder || !urlFile) {
  console.error('usage: node npm-registry.mjs <tarballs folder> <url file>');
  process.exit(2);
}

// package/package.json from a tarball: a gzipped tar of 512-byte headers, each followed by its file padded to 512 bytes.
function readManifest(tarball) {
  const tar = gunzipSync(tarball);
  const text = (start, end) => tar.toString('utf8', start, end).replace(/\0.*$/s, '');
  for (let offset = 0; offset + 512 <= tar.length && tar[offset] !== 0; ) {
    const prefix = text(offset + 345, offset + 500);
    const name = text(offset, offset + 100);
    const size = parseInt(text(offset + 124, offset + 136).trim() || '0', 8);
    if ((prefix ? `${prefix}/${name}` : name) === 'package/package.json') {
      return JSON.parse(tar.toString('utf8', offset + 512, offset + 512 + size));
    }

    offset += 512 + Math.ceil(size / 512) * 512;
  }

  throw new Error('It has no package/package.json.');
}

const packages = new Map();
const tarballs = new Map();
for (const file of readdirSync(folder).filter((file) => file.endsWith('.tgz'))) {
  const bytes = readFileSync(join(folder, file));
  let manifest;
  try {
    manifest = readManifest(bytes);
  } catch (error) {
    throw new Error(`Can't read ${file}: ${error.message}`);
  }

  if (packages.has(manifest.name)) {
    throw new Error(`${file} is a second tarball of ${manifest.name}; serve one version of each package.`);
  }

  tarballs.set(file, bytes);
  packages.set(manifest.name, {
    ...manifest,
    _id: `${manifest.name}@${manifest.version}`,
    dist: {
      file,
      shasum: createHash('sha1').update(bytes).digest('hex'),
      integrity: `sha512-${createHash('sha512').update(bytes).digest('base64')}`,
    },
  });
}

if (packages.size === 0) {
  throw new Error(`There are no tarballs in ${folder}.`);
}

// What the registry answers for GET /<name>: every version (here, one) with where to download it and its hashes.
function packument({ dist: { file, ...dist }, ...manifest }, url) {
  const version = { ...manifest, dist: { ...dist, tarball: `${url}-/${encodeURIComponent(file)}` } };
  return { name: manifest.name, 'dist-tags': { latest: manifest.version }, versions: { [manifest.version]: version } };
}

const server = createServer((request, response) => {
  const reply = (status, type, body) => {
    response.writeHead(status, { 'content-type': type, 'content-length': Buffer.byteLength(body) });
    response.end(request.method === 'HEAD' ? undefined : body);
  };

  try {
    if (request.method !== 'GET' && request.method !== 'HEAD') {
      return reply(405, 'text/plain', 'This registry is read-only.\n');
    }

    // Package names come as /@scope%2fname (npm, Yarn) or /@scope/name; tarballs as /-/<file>.
    const path = decodeURIComponent(new URL(request.url, 'http://registry').pathname);
    const tarball = path.startsWith('/-/') && tarballs.get(path.slice(3));
    if (tarball) {
      return reply(200, 'application/octet-stream', tarball);
    }

    const manifest = packages.get(path.slice(1));
    if (manifest) {
      return reply(200, 'application/json', JSON.stringify(packument(manifest, url)));
    }

    console.error(`404 ${request.method} ${request.url}`);
    return reply(404, 'application/json', JSON.stringify({ error: 'not_found' }));
  } catch (error) {
    console.error(`500 ${request.method} ${request.url}: ${error.stack}`);
    return reply(500, 'text/plain', `${error.message}\n`);
  }
});

let url;
server.listen(0, '127.0.0.1', () => {
  url = `http://127.0.0.1:${server.address().port}/`;
  writeFileSync(`${urlFile}.tmp`, url);
  renameSync(`${urlFile}.tmp`, urlFile);
  console.error(`Serving ${[...packages.keys()].join(', ')} at ${url}`);
});
