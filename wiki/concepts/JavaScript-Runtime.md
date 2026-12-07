JavaScript migrations and collection definitions look like Node.js code, but they don't run on Node.js. This page
explains where they run, what they can use, and the few places they behave differently from the code you may be used
to.

## Where scripts run

The tool has a JavaScript engine built in ([Jint](https://github.com/sebastienros/jint), an interpreter written in
.NET), so no Node.js, .NET SDK or build is needed:

A project is either JavaScript or C#: a config sets `scripts` or `project`, not both. A JavaScript project runs in the
`migrate-mongo` tool itself, with the MongoDB driver the tool was built with. That works with the npm package, the .NET
tool, the release binaries and both [Docker images](../guides/Docker.md), including `-bundle`, which has no .NET at all.

They go through the same engine as C# migrations: the same lock, state, history, checksums, transactions,
recorded results and collection reconciliation. See [How It Works](./How-It-Works.md).

## What's discovered

| Folder | Holds |
|---|---|
| `migrations/` | One `.js` or `.ts` file per migration, named `<id>-<name>.js` (or `<id>_<name>.js`). The id is digits, usually the UTC timestamp `create` gives it; every id needs the same number of digits. |
| `collections/` | `.js` or `.ts` files that export [collection and view definitions](../reference/JavaScript-API.md#collection-and-view-definitions). Any file name. |
| Anything else | Helpers, imported by the files above. |

Only `.js`, `.ts` and `.mts` files directly in `migrations/` and `collections/` are loaded (not `.d.ts`); sub-folders
aren't searched. Two migrations with the same id, e.g. a `.js` and a `.ts`, are an error.

Discovery runs every one of these files' top-level code, before the tool connects to the database and for every
command, including `status` and `plan`: that's how it sees what a file exports (a migration's `up`, `down` and
`transaction`, or a file's collection definitions). Each file gets an engine of its own. Keep top-level code to
declarations and cheap set-up; the database is only reachable from inside `up` and `down`.

## Modules

Scripts can be ES modules (`import` / `export`) or CommonJS (`module.exports`, `exports.up`, `require`). A file with no
`import` or `export` statements is run as CommonJS.

- `@kevsoft/migrate-mongo` is the only package. Scripts don't load anything from `node_modules`, so other npm packages
  can't be imported. (The `@kevsoft/migrate-mongo` npm package in your `package.json` is the tool and its types.)
- Helpers are imported by relative path with their extension, e.g. `import { normalise } from '../lib/emails.js'` or
  `'../lib/emails.ts'`, and can't be outside the scripts folder.
- A CommonJS file can only `require('@kevsoft/migrate-mongo')`. Write helpers you want to share as ES modules.

The language is modern JavaScript: `async`/`await`, classes, destructuring, optional chaining, `BigInt`, `Map` and
`Set`, generators and `for await`, `JSON`, `Math`, `Date` and so on. What's missing is the Node.js and browser
platform: `fs`, `path`, `process`, `Buffer`, `fetch`, `setTimeout` and the other timers. `console` writes to the
migration's log.

TypeScript (`.ts`) files run too: the tool removes their types before running them, keeping every line and column where
it was, so errors point at your `.ts` file. Only TypeScript whose types can be removed is supported, the same as
TypeScript's `erasableSyntaxOnly` and Node.js's type stripping. See
[TypeScript Migrations](../guides/TypeScript-Migrations.md).

## Await every call

Every database call returns a promise. Calls run one at a time, in the order they're made, and the migration doesn't
finish until all of them have, so a forgotten `await` doesn't leave a write running after the migration is recorded.

It isn't silently ignored either: a call that fails fails the migration even if nothing awaited it, with the driver's
error. Any other promise rejection that nothing handles fails it too, with an error asking whether an `await` is
missing. Await calls anyway, so errors are reported where they happen and values are there when you use them:

```js
// Without await, `result` is a promise and `result.modifiedCount` is undefined.
const result = await db.collection('users').updateMany({ email: null }, { $unset: { email: '' } });
context.results.set('cleared', result.modifiedCount);
```

`Promise.all` works, but the calls still run one after another.

## Each run starts afresh

Each time a migration runs, its file is loaded into a new engine. Nothing is kept between migrations or between
attempts, so state at the top of a module (a cache, a counter) starts again every time. That matters for
[transactions](../guides/Transactions.md#retries): a migration whose transaction hits a transient error runs again
from the start, on fresh module state.

## Numbers

JavaScript has one number type, so values are converted at the boundary
([details](../reference/JavaScript-API.md#values-and-bson-types)):

- A whole number that fits in 32 bits is stored as an `int`, any other number as a `double`, as the Node.js driver
  does. Use `Long(...)` or a `BigInt` (`123n`) for a `long`, and `Decimal128('9.99')` for money.
- A `long` reads back as a number. One beyond `Number.MAX_SAFE_INTEGER` reads back as a `Long` instead, so it isn't
  rounded.

## Cancellation

Cancelling a run (Ctrl+C, `SIGTERM`, or losing the lock) stops the script straight away, even in the middle of a loop,
like a C# migration's `CancellationToken`. There's nothing to pass around.

## Checksums

A migration's checksum is taken from its tokens, so reformatting an applied migration, changing its comments or
checking it out with other line endings (LF or CR LF, including inside template literals) doesn't trip
[`onChecksumMismatch`](../reference/Configuration.md#migrations). Line breaks count only where JavaScript treats
them as the end of a statement: `return` and its value on separate lines returns nothing, so that's a change, but
adding or removing semicolons or trailing commas isn't.

Only the migration's own file is in the checksum. Changing a helper it imports doesn't change it, so treat a helper as
frozen once a migration that uses it has been applied: put changes in a copy, or copy what the migration needs into it.
See [Safety](./Safety.md#what-a-checksum-covers).

A TypeScript migration's checksum is taken after its types are removed, so changing only types doesn't change it, and
neither does renaming an applied `.js` migration to `.ts` and adding types to it.

A migration file is read once, when `up` or `down` starts: the code that runs is the code that was checksummed, even if
the file is edited while the command waits for the lock or runs earlier migrations.

## Limitations

- No npm packages and no Node.js APIs (above).
- TypeScript that needs compiling rather than erasing (`enum`, `namespace`, parameter properties, decorators) is
  rejected; see [TypeScript Migrations](../guides/TypeScript-Migrations.md#what-isnt-supported).
- [Running from your application](../guides/Running-from-Your-Application.md) and [bundles](../guides/Bundles.md) only
  run C# migrations. A JavaScript project needs neither: the tool runs it anywhere.
- [AWS IAM authentication](../guides/AWS-IAM-Authentication.md) needs a C# migrations project.
- C#-only features have no JavaScript equivalent: [dependency injection](../guides/Dependency-Injection.md),
  [custom `create` templates](../guides/Custom-Templates.md) and typed (class-mapped) collection definitions.

## See also

- [JavaScript Migrations](../guides/JavaScript-Migrations.md)
- [JavaScript API](../reference/JavaScript-API.md)
- [How It Works](./How-It-Works.md)
