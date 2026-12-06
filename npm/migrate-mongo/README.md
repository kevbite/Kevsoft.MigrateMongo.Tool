# @kevsoft/migrate-mongo

MongoDB migrations in JavaScript or TypeScript, with collection, index and view definitions kept next to them. It's
the npm package for [Kevsoft.MigrateMongo](https://github.com/kevbite/Kevsoft.MigrateMongo.Tool): the `migrate-mongo`
command is a single native binary, so you don't need .NET or anything else installed.

```
npm install --save-dev @kevsoft/migrate-mongo
npx migrate-mongo init --ts      # or --js
npx migrate-mongo create add-email-to-users
MONGODB_URL=mongodb://localhost:27017 npx migrate-mongo up
```

```ts
// migrations/20260101120000-add-email-to-users.ts
import { defineMigration } from '@kevsoft/migrate-mongo';

export default defineMigration({
  async up(db, context) {
    const result = await db.collection('users').updateMany({ email: { $exists: false } }, { $set: { email: null } });
    context.results.set('updated', result.modifiedCount);
  },

  async down(db) {
    await db.collection('users').updateMany({ email: null }, { $unset: { email: '' } });
  },
});
```

The package also has the types for `@kevsoft/migrate-mongo`, which editors and `tsc` use. The module itself only
exists when `migrate-mongo` runs your migrations; it can't be imported from Node. The runtime's globals (`console`, and
`require` for CommonJS migrations) are separate, in `@kevsoft/migrate-mongo/globals`: list that in your migrations'
`tsconfig.json` or `jsconfig.json` `types` (`init` does this), so they don't clash with `@types/node` elsewhere.

The command is also installed as `kevsoft-migrate-mongo`, for projects that have another package's `migrate-mongo`.

## Platforms

Linux (x64 and arm64, glibc and musl), macOS (x64 and arm64) and Windows (x64 and arm64). npm installs the binary for
your machine from one of the `@kevsoft/migrate-mongo-<platform>` packages, so don't install with `--omit=optional`.
To run a binary from somewhere else, set `MIGRATE_MONGO_BINARY_PATH` to its path (a relative path is from the current directory).

## Documentation

- [Getting started with JavaScript and TypeScript](https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/wiki/Getting-Started-JavaScript)
- [Installation](https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/wiki/Installation)
- [Running in CI](https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/wiki/Running-in-CI)
- [The JavaScript API](https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/wiki/JavaScript-API)
