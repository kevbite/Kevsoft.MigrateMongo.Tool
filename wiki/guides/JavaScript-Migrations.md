Migrations and collection definitions can be written in JavaScript instead of C#. They run inside the
`migrate-mongo` tool itself, so a JavaScript-only project needs no .NET SDK, no `.csproj` and no build. They use the
same engine as C# migrations: the same lock, state, history, checksums, transactions, recorded results and collection
reconciliation, and every command works with them.

New to it? [Getting Started with JavaScript](../getting-started/Getting-Started-JavaScript.md) takes five minutes. This
page covers writing migrations; the [JavaScript API](../reference/JavaScript-API.md) lists everything they can use,
and [The JavaScript Runtime](../concepts/JavaScript-Runtime.md) explains how they run.

## Setting up

```
$ npx @kevsoft/migrate-mongo init --js
Created migrate-mongo.yaml
Created jsconfig.json
Created package.json
$ npm install
```

`init --js` sets up the folder the config file is in (or the one given with `--project`):

```
migrate-mongo.yaml        scripts: .
migrations/               one file per migration
collections/              collection and view definitions
jsconfig.json             type checks the scripts with TypeScript
package.json              @kevsoft/migrate-mongo (the tool and its types), typescript and npm scripts
```

An existing `package.json` gets what's missing added, and nothing in it is changed. `init --ts` does the same with a
`tsconfig.json`, for [TypeScript migrations](./TypeScript-Migrations.md).

The config's `scripts` setting points at the folder holding `migrations/` and `collections/`, relative to the config
file. See [`init`](../reference/commands/Command-init.md) and [Configuration](../reference/Configuration.md#project-and-connection).

## Creating one

```
$ migrate-mongo create AddEmailIndexToUsers
Created migrations/20261014164028-add-email-index-to-users.js
```

A migration's file name is its id then its name: `20261014164028-add-email-index-to-users.js` has id `20261014164028`
and name `add-email-index-to-users`. The id is the current UTC time (`yyyyMMddHHmmss`), and migrations run in id order.
If you number migrations by hand, give every id the same number of digits (`01`, `02`, ... `10`): ids are ordered as
text, where `10` comes before `9`, so ids whose numbers differ in length are an error.
The new file has commented examples; pass `--minimal` for bare `up` and `down` functions. See
[`create`](../reference/commands/Command-create.md).

## Anatomy of a migration

```js
// @ts-check
import { defineMigration } from '@kevsoft/migrate-mongo';

export default defineMigration({
  transaction: 'always',

  async up(db, context) {
    const users = db.collection('users');
    const result = await users.updateMany(
      { fullName: { $exists: true } },
      [{ $set: {
        firstName: { $arrayElemAt: [{ $split: ['$fullName', ' '] }, 0] },
        lastName: { $arrayElemAt: [{ $split: ['$fullName', ' '] }, 1] },
      } }],
    );
    context.results.set('split', result.modifiedCount);
    context.logger.info(`Split ${result.modifiedCount} names`);
  },

  async down(db) {
    await db.collection('users').updateMany(
      { firstName: { $exists: true } },
      { $unset: { firstName: '', lastName: '' } },
    );
  },
});
```

Taking each part in turn:

- **`// @ts-check`** turns on type checking in your editor, using the types in the `@kevsoft/migrate-mongo` package.
  Optional, but it catches typos in method names and options as you type. See
  [Type checking](../reference/JavaScript-API.md#type-checking).
- **`defineMigration`** returns what it's given; it's there so editors know the types of `db` and `context`.
- **`transaction`** (optional) overrides the [`transaction`](../reference/Configuration.md#migrations) setting for this
  migration: `'auto'`, `'always'` or `'never'`. See [Transactions](./Transactions.md).
- **`up(db, context)`** applies the change, and **`down(db, context)`** undoes it for
  [`down`](../reference/commands/Command-down.md). Leave `down` out, or throw from it, if a migration can't be undone.
- **`db`** follows the API of the Node.js MongoDB driver, so what you know from the driver carries over. Every
  call runs in the migration's transaction for you, and every write is recorded, so
  [`show`](../reference/commands/Command-show.md) lists what ran.
- **`context`** records [results](./Recording-Results.md), logs, and tells you about the run. See
  [`context`](../reference/JavaScript-API.md#context).

### Other ways to export it

Named exports and CommonJS work too. In every form the second argument is `context`, not the driver's `client`: there's
no need to start a session with `client.startSession()`, as the migration already runs in a transaction where the
deployment supports one.

```js
// Named exports.
export const transaction = 'never';
export async function up(db) { await db.createCollection('audit'); }
export async function down(db) { await db.dropCollection('audit'); }
```

```js
// CommonJS.
module.exports = {
  async up(db) { await db.collection('roles').insertOne({ _id: 'admin' }); },
  async down(db) { await db.collection('roles').deleteOne({ _id: 'admin' }); },
};
```

### Sharing code

Helpers can live in any folder under the scripts folder except `migrations/` and `collections/`, and are imported by
relative path:

```js
import { normalise } from '../lib/emails.js';
```

There's no `node_modules` and no Node.js API, so npm packages and `fs`, `fetch` or timers aren't available (the
`@kevsoft/migrate-mongo` package in `package.json` is the tool and its types, and isn't loaded from `node_modules`).
See [The JavaScript Runtime](../concepts/JavaScript-Runtime.md#modules).

A migration's checksum covers its own file only, not the helpers it imports, so changing a helper doesn't flag the
migrations that use it, even though it changes what they'd do if they ran again. Once a migration that imports a helper
has been applied, treat the helper as frozen: put changes in a copy (`../lib/emails-v2.js`) that new migrations import,
or copy the code into the migration. See [Safety](../concepts/Safety.md#what-a-checksum-covers) for why and an example.

## Running it

```
npx migrate-mongo status   # see what's pending
npx migrate-mongo plan     # see what up would do, without changing anything
npx migrate-mongo up       # apply it (or: npm run migrate:up)
npx migrate-mongo down     # roll back the newest migration
```

Each `up` applies every pending migration as one **batch**. `down` rolls back only the newest applied migration by
default; use `down --batch` to roll back the whole of the last batch. See [`up`](../reference/commands/Command-up.md)
and [`down`](../reference/commands/Command-down.md).

## Declaring collections

Files in `collections/` declare how collections and views should be, and every `up` makes only the changes needed to
get there:

```js
// @ts-check
import { collection, view } from '@kevsoft/migrate-mongo';

export const orders = collection('orders', c => {
  c.indexes
    .add({ customerId: 1, createdAt: -1 })
    .add({ reference: 1 }, { unique: true, name: 'reference_unique' })
    .add({ expiresAt: 1 }, { expireAfter: '30d' });
  c.validator.jsonSchema({ bsonType: 'object', required: ['customerId', 'reference'] }).level('moderate');
});

export const openOrders = view('open_orders', { on: 'orders' }, v =>
  v.pipeline([{ $match: { status: 'open' } }, { $project: { reference: 1, customerId: 1 } }]));
```

A file can export any number of definitions. [Managing Collections](./Managing-Collections.md) explains how they're
applied, and [Indexes](./Indexes.md), [Search Indexes](./Search-Indexes.md),
[Collection Options](./Collection-Options.md), [Validators](./Validators.md) and [Views](./Views.md) have C# and
JavaScript examples for each part.

## Don't edit applied migrations

A migration's checksum is taken from its own file's code, ignoring whitespace, comments, line endings, semicolon style and
trailing commas, and not covering the helpers it imports ([see above](#sharing-code)). If an applied migration is edited, [`validate`](../reference/commands/Command-validate.md) and `up` report it (exit code `4`) and
stop, depending on [`onChecksumMismatch`](../reference/Configuration.md#migrations). Write a new migration instead.
See [Safety](../concepts/Safety.md#checksums).

Similarly, don't delete an applied migration's file, and don't add a migration with an id older than one that's already
applied; both are reported by `validate`.

## Tips

- **`await` every database call.** Calls run in order and the migration waits for all of them, but without `await` you
  get a promise instead of a result. See [Await every call](../concepts/JavaScript-Runtime.md#await-every-call).
- **Make migrations safe to re-run where you can.** A [transactional migration](./Transactions.md) can run more than
  once on a transient error, and a non-transactional one that fails part-way leaves whatever it already did. Filter on
  what you're changing, e.g. `{ fullName: { $exists: true } }`, so a second run is a no-op.
- **Use `Long` and `Decimal128` where the type matters.** A whole number is stored as an `int` (or a `double` if it's
  too big), like the Node.js driver. See [Numbers](../concepts/JavaScript-Runtime.md#numbers).
- **Pass `{ captureStatement: false }`** to `db.collection` or `db.command` when filters or commands hold personal data
  or passwords, so they aren't stored in the history. See
  [Tracking options](../reference/JavaScript-API.md#tracking-options).
- **Review scripts like application code.** A script can't reach files outside the scripts folder, the network or
  other processes, but it can do anything the connection's database user can, and every command (even `status`) runs
  each file's top-level code. Don't run the tool on a scripts folder you don't trust. See
  [Trust model](../concepts/JavaScript-Runtime.md#trust-model).

## Running in Docker

A JavaScript-only project runs in the `-bundle` image, which has no .NET at all. There's nothing to
[bundle](./Bundles.md), so `bundle` isn't needed:

```bash
docker run --rm -v "$PWD:/src" -e PROD_MONGODB_URL ghcr.io/kevbite/migrate-mongo:0.2.0-bundle up --env prod
```

The container doesn't need `npm install` or Node.js. [Docker](./Docker.md#javascript-and-typescript-projects) covers
setting up a project with it, Docker Compose, and building an image with your migrations in it.

## See also

- [JavaScript API](../reference/JavaScript-API.md)
- [TypeScript Migrations](./TypeScript-Migrations.md)
- [The JavaScript Runtime](../concepts/JavaScript-Runtime.md)
- [Writing Migrations](./Writing-Migrations.md) for the C# equivalent
