#!/usr/bin/env node
// Runs this platform's native migrate-mongo binary with the same arguments, streams and exit code.

import { spawn } from 'node:child_process';
import { binaryPath } from '../lib/platform.js';

let binary;
try {
  binary = binaryPath();
} catch (error) {
  console.error(`migrate-mongo: ${error.message}`);
  process.exit(1);
}

const child = spawn(binary, process.argv.slice(2), { stdio: 'inherit', windowsHide: false });

// Ctrl+C reaches the binary from the terminal too; this process waits for it to release its lock and exit rather than
// exiting first. Interrupts are forwarded as well so ones sent only to this process aren't lost: the binary treats
// the two arriving together as one.
const forward = (signal) => () => child.kill(signal);
const handlers = {
  SIGINT: forward('SIGINT'),
  SIGBREAK: forward('SIGBREAK'),
  SIGTERM: forward('SIGTERM'),
  SIGHUP: forward('SIGHUP'),
};
for (const [signal, handler] of Object.entries(handlers)) {
  process.on(signal, handler);
}

child.on('error', (error) => {
  console.error(`migrate-mongo: couldn't run ${binary}: ${error.message}`);
  process.exit(1);
});

child.on('exit', (code, signal) => {
  for (const [name, handler] of Object.entries(handlers)) {
    process.off(name, handler);
  }

  if (signal) {
    process.kill(process.pid, signal);
    return;
  }

  process.exit(code ?? 1);
});
