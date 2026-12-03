This walks you from an empty folder to a JavaScript migration that's been applied, inspected and rolled back, then a
collection whose indexes are kept in line with the code. There's no .NET project, no build and no SDK. It takes about
five minutes.

Prefer C#? See [Getting Started](./Getting-Started.md).

You need:

- [Docker](https://www.docker.com/), to run MongoDB locally (or any MongoDB 5.0+ you can connect to);
- optionally [Node.js](https://nodejs.org/), only to type check your scripts. They don't run on Node.

## 1. Start MongoDB

[MongoDB Atlas Local](https://hub.docker.com/r/mongodb/mongodb-atlas-local) is a single-node replica set, so
transactions work, and it also runs Atlas Search:

```bash
docker run -d --name mongo -p 27017:27017 mongodb/mongodb-atlas-local:8.0
```

## 2. Install the tool

The install scripts download a standalone binary that needs no .NET:

```bash
curl -fsSL https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/releases/latest/download/install.sh | sh
```

```powershell
irm https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/releases/latest/download/install.ps1 | iex
```

If you have a .NET SDK, `dotnet tool install Kevsoft.MigrateMongo.Tool` works too, and you can also run the
[Docker image](../guides/Docker.md). See [Installation](./Installation.md).

## 3. Set up the folder

```
$ migrate-mongo init --js
Created migrate-mongo.yaml
Created types/migrate-mongo.d.ts
Created jsconfig.json
Created package.json
Next: set MONGODB_URL, then run `migrate-mongo create <name>` and `migrate-mongo status`. For type checking, run `npm install` then `npm run typecheck`.
```

`migrate-mongo.yaml` says where the scripts are and which database to use. The connection string comes from an
environment variable, so no secrets go in the file:

```yaml
scripts: .   # holds migrations/ and collections/
mongodb:
  url: ${MONGODB_URL}
  databaseName: myapp
```

Set the variable for your shell:

```bash
export MONGODB_URL="mongodb://localhost:27017/?directConnection=true"
```

```powershell
$env:MONGODB_URL = "mongodb://localhost:27017/?directConnection=true"
```

The other files are for your editor: `types/migrate-mongo.d.ts` describes the API, so VS Code completes `db` and
`context` as you type. See [Type checking](../reference/JavaScript-API.md#type-checking).

## 4. Write a migration

```
$ migrate-mongo create AddEmailIndexToUsers
Created migrations/20261014164028-add-email-index-to-users.js
```

The id (`20261014164028`) is the current UTC time; migrations run in id order. Replace the generated functions with:

```js
// @ts-check
import { defineMigration } from '@kevsoft/migrate-mongo';

export default defineMigration({
  // Building an index on an existing collection can't run in a transaction.
  transaction: 'never',

  async up(db) {
    await db.collection('users').createIndex({ email: 1 }, { unique: true, name: 'email_1' });
  },

  async down(db) {
    await db.collection('users').dropIndex('email_1');
  },
});
```

`up` makes the change and `down` undoes it. `db` follows the Node.js MongoDB driver, so most existing migrate-mongo
code works as it is. See [Transactions](../guides/Transactions.md) for `transaction: 'never'`.

## 5. See what would happen

```
$ migrate-mongo status
Runner: Kevsoft.MigrateMongo 0.2.0 · MongoDB.Driver 3.9.0 · .NET 10.0.12 · protocol 2
 ID              Name                      State    Batch  Applied
 20261014164028  add-email-index-to-users  pending
1 pending migration(s).
```

The tool runs JavaScript itself, so there's nothing to build. `migrate-mongo up --dry-run` shows what `up` would do
without changing anything.

## 6. Apply it

```
$ migrate-mongo up
Acquired lock (run 8b04e506af7a4dd6a67e6e262267a562).
▶ 20261014164028 add-email-index-to-users
✔ 20261014164028 add-email-index-to-users   (0.16s)
    1 operation(s) recorded – migrate-mongo show 20261014164028
Applied 1 migration(s) in batch 1.
```

Run it again and there's nothing to do: the migration is recorded as applied in the `_migrations` collection.

## 7. Inspect it

Every write through `db` is recorded, so `show` lists exactly what ran:

```
$ migrate-mongo show 20261014164028
20261014164028 add-email-index-to-users
  State     applied (batch 1, up, no transaction)
  Source    js migrations/20261014164028-add-email-index-to-users.js
  ...
Operations
  1. createIndex users  created 1  (0.07s)
       keys: { email: 1 }
       options: { name: "email_1", unique: true }
```

`migrate-mongo history` shows the audit trail of every run.

## 8. Roll it back

```
$ migrate-mongo down
Acquired lock (run 9c8728d85dd14da6b1641140bb21d463).
◀ 20261014164028 add-email-index-to-users
✔ 20261014164028 add-email-index-to-users   (0.10s)
    1 operation(s) recorded – migrate-mongo show 20261014164028
Rolled back 1 migration(s).
```

Run `migrate-mongo up` again to put it back before the next step.

## 9. Declare a collection

A migration runs once. A **collection definition** says what a collection should look like now, and every `up` makes
only the changes needed to get there. Create `collections/orders.js`:

```js
// @ts-check
import { collection } from '@kevsoft/migrate-mongo';

export const orders = collection('orders', c => {
  c.indexes
    .add({ companyId: 1, createdAt: -1 })
    .add({ reference: 1 }, { unique: true });
});
```

```
$ migrate-mongo plan
  ⟳ orders
      + create-collection collection
      + create            companyId_1_createdAt_-1   { companyId: 1, createdAt: -1 }
      + create            reference_1                { reference: 1 }  unique
Would change 1 collection(s).
```

`migrate-mongo up` creates them. Change the definition (add an index, make one a TTL index) and run `plan` and `up`
again: only the difference is applied. See [Managing Collections](../guides/Managing-Collections.md).

## 10. Type check (optional)

With Node.js installed:

```bash
npm install
npm run typecheck
```

This runs TypeScript over every script without emitting anything, which is worth adding to CI.

## Where next

- [JavaScript Migrations](../guides/JavaScript-Migrations.md) covers everything a migration can do.
- [JavaScript API](../reference/JavaScript-API.md) lists `db`, `context`, the BSON types and the definition builders.
- [The JavaScript Runtime](../concepts/JavaScript-Runtime.md) explains what scripts can and can't use.
- [Environments and Secrets](../guides/Environments-and-Secrets.md) adds staging and production.
- [Running in CI](../guides/Running-in-CI.md) runs it from your pipeline, and [Docker](../guides/Docker.md) has an
  image with no .NET at all.
