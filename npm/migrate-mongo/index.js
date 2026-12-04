// The @kevsoft/migrate-mongo module only exists inside migrate-mongo's script runtime, where migrations import it.
// This package gives Node the `migrate-mongo` command and editors the types; it can't be used from Node itself.
throw new Error(
  "@kevsoft/migrate-mongo can only be imported by migrations run with `migrate-mongo` (e.g. `npx migrate-mongo up`), not from Node.js.",
);
