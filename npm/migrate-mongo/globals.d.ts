// The globals of migrate-mongo's script runtime, for type checking migrations without Node.js's types. List
// "@kevsoft/migrate-mongo/globals" in a tsconfig.json or jsconfig.json's "types" to use them. They're kept out of the
// main entry point because they clash with @types/node's require and module.

declare global {
  /** Writes to the migration's log. */
  interface Console {
    log(...data: any[]): void;
    info(...data: any[]): void;
    debug(...data: any[]): void;
    warn(...data: any[]): void;
    error(...data: any[]): void;
  }
  var console: Console;

  /** CommonJS migrations (module.exports = { up, down }) can require the runtime module, and nothing else. */
  function require(id: '@kevsoft/migrate-mongo'): typeof import('./index.js');
  var module: { exports: any };
  var exports: any;
}

export {};
