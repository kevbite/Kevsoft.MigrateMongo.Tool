Everything a [JavaScript or TypeScript migration or collection definition](../guides/JavaScript-Migrations.md) can
use, from the `@kevsoft/migrate-mongo` module. The same API is described for editors by the types in the
`@kevsoft/migrate-mongo` npm package, which [`init --js`](./commands/Command-init.md) adds to `package.json` (see
[Type checking](#type-checking)).

```js
import {
  defineMigration,                            // migrations
  collection, view, isDefinition,             // collection and view definitions
  ObjectId, Decimal128, Long, UUID, Timestamp // BSON types
} from '@kevsoft/migrate-mongo';
```

CommonJS files get the same with `require('@kevsoft/migrate-mongo')`.

## Migrations

A migration file exports `up`, optionally `down` and `transaction`, as a default export, named exports or
`module.exports`:

| Export | Meaning |
|---|---|
| `up(db, context)` | Required. Applies the migration. May be `async` (return a promise) or synchronous. |
| `down(db, context)` | Optional. Rolls it back; without one, `down` refuses to roll the migration back. |
| `transaction` | `'auto'` (default), `'always'` or `'never'`. See [Transactions](../guides/Transactions.md). |

`defineMigration(migration)` returns `migration` as it is. It's only there so editors know the types of `db` and
`context`.

## `db`

`db` follows the [Node.js driver](https://mongodb.github.io/node-mongodb-native/)'s `Db`. Every call runs in the
migration's session and transaction for you.

| Member | Returns |
|---|---|
| `databaseName` | The configured database's name. |
| `collection(name, options?)` | A [`Collection`](#collection). `options` are [tracking options](#tracking-options). |
| `command(command, options?)` | `Promise<Document>`: runs a database command. `options` are tracking options. |
| `createCollection(name, options?)` | `Promise<Collection>`. `options` are the `create` command's, e.g. `{ capped: true, size: 4096 }`. |
| `dropCollection(name)` | `Promise<boolean>`: `false` if it didn't exist. |
| `renameCollection(from, to, options?)` | `Promise<Collection>`. `options`: `{ dropTarget }`. |
| `listCollections(filter?, options?)` | A [cursor](#cursors). Options: `nameOnly` (just each collection's `name` and `type`), `batchSize`. MongoDB doesn't allow it in a transaction, so use it in a migration with `transaction = 'never'`. |

### `Collection`

| Method | Returns |
|---|---|
| `insertOne(document)` | `{ acknowledged, insertedId }`. A document without an `_id` gets a new `ObjectId`. |
| `insertMany(documents, { ordered }?)` | `{ acknowledged, insertedCount, insertedIds }` |
| `updateOne` / `updateMany(filter, update, options?)` | `{ acknowledged, matchedCount, modifiedCount, upsertedCount, upsertedId }`. `update` can be a pipeline (an array). Options: `upsert`, `arrayFilters`, `hint`, `collation`. |
| `replaceOne(filter, replacement, options?)` | As `updateOne`. Options: `upsert`, `hint`, `collation`. |
| `deleteOne` / `deleteMany(filter, options?)` | `{ acknowledged, deletedCount }`. Options: `hint`, `collation`. |
| `bulkWrite(operations, { ordered }?)` | `{ acknowledged, insertedCount, matchedCount, modifiedCount, deletedCount, upsertedCount, insertedIds, upsertedIds }`, where `insertedIds` and `upsertedIds` map each operation's index to its document's `_id`. Operations are the Node.js driver's: `{ insertOne: { document } }`, `{ updateOne: { filter, update } }`, ... |

Update, replace and delete filters are required: a missing (`undefined` or `null`) filter throws a `TypeError` rather than matching every document, so pass `{}` to mean "all". The same goes for a `bulkWrite` operation's `filter`. `acknowledged` is `false` under an unacknowledged (`w: 0`) write concern; the counts are then `0`, as with the Node.js driver, but inserted ids are still returned. A failed write rejects with an `Error` carrying the server's `code` and `codeName` (e.g. `11000` for a duplicate key).

| Method | Returns |
|---|---|
| `find(filter?, options?)` | A [find cursor](#cursors). Options: `sort`, `projection`, `skip`, `limit`, `batchSize`, `hint`, `collation`. |
| `findOne(filter?, options?)` | The first document, or `null`. |
| `aggregate(pipeline, options?)` | A cursor. Options: `allowDiskUse`, `batchSize`, `hint`, `collation`, `let`. A pipeline ending in `$out` or `$merge` runs as a recorded `runCommand` when you read the cursor (e.g. `await ....toArray()`), which is then empty. |
| `countDocuments(filter?, options?)` / `estimatedDocumentCount()` | A number. In a transaction `estimatedDocumentCount` counts the documents instead, since the `count` command can't run there. |
| `distinct(field, filter?)` | An array of values. |
| `createIndex(keys, options?)` | The index's name. Options are the `createIndexes` command's (`name`, `unique`, `expireAfterSeconds`, ...). |
| `dropIndex(name)` / `dropIndexes()` | `true` |
| `listIndexes()` / `indexExists(name or names)` | A cursor / a boolean. |
| `drop()` | `false` if the collection didn't exist. |
| `rename(newName, { dropTarget }?)` | The renamed collection, with the same tracking options. |
| `collectionName` / `dbName` | The collection's name / its database's name. |

### Cursors

`find`, `aggregate`, `listIndexes` and `listCollections` return cursors:

```js
for await (const user of db.collection('users').find({ email: null })) { /* ... */ }

const recent = await db.collection('orders').find().sort({ createdAt: -1 }).limit(10).toArray();
```

| | |
|---|---|
| All cursors | `for await`, `toArray()`, `next()`, `tryNext()`, `hasNext()`, `forEach(callback)`, `close()` |
| `find` cursors | `sort(sort)`, `skip(n)`, `limit(n)`, `project(projection)`, `batchSize(n)`, which return the cursor |
| `aggregate` cursors | `batchSize(n)`, which returns the cursor |

### Tracking options

Every write and command through `db` is recorded in the migration's history and listed by
[`show`](./commands/Command-show.md), like C#'s tracked collections. See
[Recording Results](../guides/Recording-Results.md#tracking-operations).

| Option | Meaning |
|---|---|
| `label` | Names the operations in `show`, and adds their counts to a [named result](../guides/Recording-Results.md#named-values) of that name. |
| `captureStatement: false` | Records only the kind, counts and timings, leaving filters, updates and commands out of the history (e.g. when they hold personal data or passwords). |

```js
const users = db.collection('users', { label: 'normalised' });
await db.command({ createUser: 'reporting', pwd: password, roles: ['read'] }, { captureStatement: false });
```

## `context`

| Member | C# equivalent | |
|---|---|---|
| `context.results.set(key, value)` / `get(key)` / `remove(key)` | `context.Results` | Named results, shown by `status` and `show`. See [Recording Results](../guides/Recording-Results.md). |
| `context.results.increment(key, by?)` | `context.Results.Increment` | Returns the new count. |
| `context.results.note(message, level?)` | `context.Results.Note` | `level` is `'info'` (default) or `'warning'`. |
| `context.logger` | `context.Logger` | `log`, `info`, `debug`, `warn`, `error`. The global `console` does the same. Output appears under the migration. |
| `context.run` | `context.Run` | `id`, `batch`, `direction` (`'up'` or `'down'`), `transactional`, `environment` (or `null`). |
| `context.migration` | `context.Migration` | `id`, `name`. |

## Values and BSON types

Documents, filters, updates and pipelines are plain objects with field names as they're stored. Values are converted
like this:

| JavaScript | Stored as |
|---|---|
| string, boolean, `null` | string, boolean, null |
| A whole number that fits in 32 bits | `int` |
| Any other number | `double` |
| `bigint`, `Long` | `long` |
| `Date` | `date` (an invalid `Date` is an error) |
| `RegExp` | `regex` |
| Array, object | array, embedded document. Properties that are `undefined` are left out. |
| `ObjectId`, `Decimal128`, `UUID`, `Timestamp` | Their BSON types |
| A function | An error |

| Stored | Read back as |
|---|---|
| `int`, `double` | number |
| `long` | number, like the Node.js driver, or a `Long` when it's beyond `Number.MAX_SAFE_INTEGER` and a number can't hold it exactly. |
| `date` | `Date` |
| `objectId`, `decimal`, `long` (when too big), UUID, `timestamp` and any other type | A BSON value that's written back exactly as it was. |

A number written back is stored by the rules above, so a `long` read as a number keeps its value but is stored as an
`int` or `double`. Wrap it in `Long(...)` to keep it a `long`.

BSON values all have `toString()`, `toJSON()` and `equals(other)`; an `ObjectId` also has `toHexString()` and
`getTimestamp()`, and a `Long` or `Decimal128` has `toNumber()`. Compare them with `equals`, not `===`, and don't use
`instanceof`: a value read from the database isn't an instance of the module's constructors.

| Type | Create one with |
|---|---|
| `ObjectId` | `new ObjectId()`, `new ObjectId(hex)`, `ObjectId.createFromTime(seconds)`. `ObjectId.isValid(hex)` checks a string. |
| `Decimal128` | `Decimal128('9.99')`, `Decimal128.fromString('9.99')` |
| `Long` | `Long(9007199254740993n)`, `Long('9007199254740993')`, `Long.fromNumber(n)`, `Long.fromString(text)` |
| `UUID` | `new UUID()` (a random one), `new UUID('2f1c6a7e-...')` |
| `Timestamp` | `new Timestamp({ t: seconds, i: increment })` |

`Long` takes a whole number, a `bigint` or an integer string that fits in 64 bits, and throws otherwise; `Long.fromNumber`
drops any fraction first. A `Timestamp`'s `t` and `i` are each whole numbers from 0 to 4294967295.

Each can be called with or without `new`. `createFromTime` gives the smallest id for that second (the rest is zeros),
for range queries such as `{ _id: { $gte: ObjectId.createFromTime(cutoff) } }`.

JavaScript puts an object's integer-like keys (`'1'`, `'2024'`) first, in numeric order, ahead of the rest. Where order
matters, such as index keys and `$sort`, don't use field names that are integers.

## Collection and view definitions

A file in `collections/` exports one or more definitions: named exports, a default export, or arrays of them. See
[Managing Collections](../guides/Managing-Collections.md).

```js
export const orders = collection('orders', c => { /* c.indexes, c.searchIndexes, c.options, c.validator */ });
export const openOrders = view('open_orders', { on: 'orders' }, v => v.pipeline([{ $match: { status: 'open' } }]));
```

`collection(name, define?)` declares a collection; with no `define` it only has to exist. `view(name, { on }, define?)`
declares a view on a collection or another view. `isDefinition(value)` tells whether a value is either.

| Builder | Members | C# equivalent |
|---|---|---|
| `c.indexes` | `add(keys, options?)`, `ignore(pattern)`, `prune`, `onRebuild` | `collection.Indexes`. See [Indexes](../guides/Indexes.md). |
| `c.searchIndexes` | `add(name, definition)`, `addVector(name, definition)`, `ignore(pattern)`, `prune` | `collection.SearchIndexes`. See [Search Indexes](../guides/Search-Indexes.md). |
| `c.options` | `capped({ maxSize, maxDocuments? })`, `timeSeries(timeField, { meta?, granularity?, bucketMaxSpan?, bucketRounding? }?)`, `expireAfter(duration)`, `clustered({ name?, expireAfter? }?)`, `collation(collation)`, `changeStreamPreAndPostImages(enabled?)`, `onUnchangeable`, `onConvertToCapped` | `collection.Options`. See [Collection Options](../guides/Collection-Options.md). |
| `c.validator` | `jsonSchema(schema)`, `level(level)`, `action(action)` | `collection.Validator`. See [Validators](../guides/Validators.md). |
| `v` (a view) | `pipeline(stages)`, `collation(collation)` | `ViewBuilder`. See [Views](../guides/Views.md). |

The methods return their builder, so they chain. Settings and their values:

| Setting | Values |
|---|---|
| `c.indexes.prune` | `'report'` (default), `'hide'`, `'drop'` |
| `c.indexes.onRebuild`, an index's `onRebuild` | `'allow'`, `'fail'` |
| `c.searchIndexes.prune` | `'report'` (default), `'drop'` |
| `c.options.onUnchangeable` | `'fail'`, `'skip'` |
| `c.options.onConvertToCapped` | `'allow'`, `'fail'` |
| `level(...)` | `'strict'`, `'moderate'`, `'constraint'`, `'off'` |
| `action(...)` | `'error'`, `'warn'`, `'errorAndLog'` |
| `granularity` | `'seconds'`, `'minutes'`, `'hours'` |

Index options are the `createIndexes` command's: `name`, `unique`, `sparse`, `hidden`, `expireAfterSeconds`,
`partialFilterExpression`, `collation`, `weights`, `default_language`, `language_override`, `textIndexVersion`,
`2dsphereIndexVersion`, `bits`, `min`, `max`, `wildcardProjection` and `storageEngine`, plus `expireAfter` (a
duration) and `onRebuild`.

Durations are seconds, or strings such as `'30d'`, `'1d12h'`, `'90m'`, `'500ms'` or `'2w'`.

## Type checking

The `@kevsoft/migrate-mongo` npm package has types for the whole API, so VS Code and other editors complete `db`,
`context` and the builders, and a `// @ts-check` comment at the top of a JavaScript file flags mistakes as you type.
The package's version matches the tool's, so the types describe the tool you run. To check every script, e.g. in CI:

```
npm install
npm run typecheck
```

This runs TypeScript (`tsc -p jsconfig.json`, or `tsconfig.json` for [TypeScript](../guides/TypeScript-Migrations.md))
without emitting anything. Documents, filters and pipelines are typed as open objects (`Record<string, any>`), the
JavaScript equivalent of a `BsonDocument`, so any field name is allowed. In TypeScript, the types are exported too:

```ts
import { defineMigration, type Db, type MigrationContext } from '@kevsoft/migrate-mongo';
```

`init --js` (or `--ts`) writes `jsconfig.json` (or `tsconfig.json`) if it doesn't exist, and adds the package,
`typescript` and the `typecheck` script to `package.json`, creating it if needed. If you already had a config, `init`
leaves it alone. These are the settings that give you the types:

```json
{
  "compilerOptions": {
    "allowJs": true,
    "checkJs": true,
    "noEmit": true,
    "strict": true,
    "noImplicitAny": false,
    "erasableSyntaxOnly": true,
    "verbatimModuleSyntax": true,
    "allowImportingTsExtensions": true,
    "module": "preserve",
    "moduleResolution": "bundler",
    "target": "es2022",
    "lib": ["es2022"],
    "types": ["@kevsoft/migrate-mongo/globals"]
  },
  "include": ["migrations/**/*.js", "migrations/**/*.ts", "migrations/**/*.mts", "collections/**/*.js", "collections/**/*.ts", "collections/**/*.mts"]
}
```

`"types": ["@kevsoft/migrate-mongo/globals"]` and `"lib": ["es2022"]` give scripts the globals they have (`console`,
and `require` and `module` for CommonJS) and keep Node.js and browser types out, so using an API scripts don't have
(`fs`, `setTimeout`, ...) is flagged. The API itself comes from importing `@kevsoft/migrate-mongo`, which doesn't add
these globals, so code that runs in Node.js can import the package's types without clashing with `@types/node`. Any
TypeScript files are checked too, with the same limits as in a TypeScript project, so JavaScript and TypeScript
migrations can be mixed. Add your helper folders to `include` to check them too. The `tsconfig.json` for TypeScript is in
[TypeScript Migrations](../guides/TypeScript-Migrations.md#type-checking).

## See also

- [JavaScript Migrations](../guides/JavaScript-Migrations.md)
- [The JavaScript Runtime](../concepts/JavaScript-Runtime.md)
