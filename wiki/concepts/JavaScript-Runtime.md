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
- A symbolic link or junction in the scripts folder works if it leads to somewhere else in the folder. One that leads
  outside it is refused, whether a script imports it or it's in `migrations/` or `collections/`.

The language is modern JavaScript: `async`/`await`, classes, destructuring, optional chaining, `BigInt`, `Map` and
`Set`, generators and `for await`, `JSON`, `Math`, `Date` and so on. What's missing is the Node.js and browser
platform: `fs`, `path`, `process`, `Buffer`, `fetch`, `setTimeout` and the other timers. `console` writes to the
migration's log.

TypeScript (`.ts`) files run too: the tool removes their types before running them, keeping every line and column where
it was, so errors point at your `.ts` file. Only TypeScript whose types can be removed is supported, the same as
TypeScript's `erasableSyntaxOnly` and Node.js's type stripping. See
[TypeScript Migrations](../guides/TypeScript-Migrations.md).

## Trust model

A script runs with your database credentials, inside the tool's process. The tool keeps it away from the machine it
runs on, but not from the database. In short: **review migration scripts as you would application code, and don't
point the tool at a scripts folder you don't trust**, not even to run `status`.

### What a script can't reach

Scripts get ECMAScript itself (the language and its built-in objects), `console` and the
[`@kevsoft/migrate-mongo`](../reference/JavaScript-API.md) module, and nothing else of the host:

- **Files:** a script can only import files in the scripts folder. A path that leads outside it (`../..`, an absolute
  path, a `file:` URL, or a link in the folder to somewhere outside it) is refused, and so is any name other than
  `@kevsoft/migrate-mongo` (`fs`, `node:fs`, an npm package). There's no other way to read or write a file.
- **The network:** no `fetch`, sockets or `http:` imports. A script's only connection is the migration's `db`.
- **Processes and the environment:** no `process`, `require` (beyond `@kevsoft/migrate-mongo` in CommonJS), timers or
  environment variables. `${VAR}` in `migrate-mongo.yaml` is filled in by the tool before any script runs.
- **.NET:** the engine's .NET interop is off, so there are no .NET types, objects or reflection. The only functions
  the host provides are the tool's own: they make BSON values, write to the migration's log and run database
  operations through the migration's context.

`eval` and `new Function` work, and the code they compile has the same limits.

Getting past any of these (reading a file outside the scripts folder, opening a connection of its own, starting a
process, reaching .NET) is a vulnerability in the tool; please [report it privately](https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/security/policy).

### What a script can do

- **Anything the connection's database user can.** `up` and `down` get the configured database and can run any
  command on it, and the tool doesn't limit what they ask for. MongoDB's privileges are the boundary: connect as a user
  with only the roles your migrations need. The commands that only read (`status`, `plan`, `validate`, `history`,
  `show`) work with a read-only user.
- **Run code during discovery.** Every command, including `status`, `plan`, `validate` and `up --dry-run`, imports
  every migration and collection definition, and so runs their top-level code and the top-level code of the helpers
  they import ([What's discovered](#whats-discovered)). That happens before the tool connects, so top-level code has no
  database, but it does run: looking at a scripts folder with the tool executes it.
- **Use time and memory.** There's no time or memory limit, because a migration can rightly run for hours over
  millions of documents. What stops one:
  - Cancelling the run (Ctrl+C, `SIGTERM`, losing the lock) stops a script between any two steps, including an
    endless loop at the top level or in `up`.
  - One regular expression match that takes longer than 10 seconds (one that backtracks without end) fails the script.
  - Strings, arrays and buffers beyond JavaScript's limits throw a `RangeError` the script can catch.
  - `Atomics.wait` throws: a migration has no other thread to wait for, and it would block where cancellation can't
    reach it.

  A script that runs the process out of memory ends the run like any crash: the lock expires `lockTtl` seconds later
  ([Locking](./Safety.md#locking)).

### C# migrations

A C# migrations project is ordinary .NET code with no sandbox at all: the tool builds it with your .NET SDK and runs
it as a process of its own, with every right the user running it has. Building it runs code too (MSBuild targets,
source generators, NuGet packages' build files). Review it like the scripts above, and the same goes for its
dependencies.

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
like a C# migration's `CancellationToken`. There's nothing to pass around. It also stops a file's top-level code while
it's being discovered. The one thing that finishes first is a single built-in call that's busy computing (a regular
expression gives up after 10 seconds; see [Trust model](#trust-model)).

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
