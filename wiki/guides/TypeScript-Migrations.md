Migrations, collection definitions and their helpers can be written in TypeScript. There's no build step and no
compiler to set up: the tool removes the types and runs the JavaScript that's left, like Node.js does with `.ts` files.
Everything in [JavaScript Migrations](./JavaScript-Migrations.md) applies, including its
[trust model](../concepts/JavaScript-Runtime.md#trust-model): a TypeScript file runs in the same sandbox, with the
connection's full database rights. This page covers what's different.

## Setting up

```
$ npx @kevsoft/migrate-mongo init --ts
Created migrate-mongo.yaml
Created tsconfig.json
Created package.json
$ npm install
```

That's the same as [`init --js`](../reference/commands/Command-init.md), with a `tsconfig.json` in place of
`jsconfig.json`. `create` then writes `.ts` files:

```
$ npx migrate-mongo create AddEmailIndexToUsers
Created migrations/20261014164028-add-email-index-to-users.ts
```

`create` writes the same language as the newest migration, so a JavaScript project can switch to TypeScript by adding
one `.ts` migration (or a `tsconfig.json`, before there are any). Pass `--js` or `--ts` to choose. JavaScript and
TypeScript migrations can sit side by side, and both run in id order.

## Writing one

```ts
import { defineMigration, type Db, type MigrationContext } from '@kevsoft/migrate-mongo';
import { normalise, type Email } from '../lib/emails.ts';

interface User {
  _id: string;
  email?: Email;
}

export default defineMigration({
  async up(db: Db, context: MigrationContext): Promise<void> {
    const users = db.collection('users');
    let updated = 0;
    for await (const user of users.find({ email: { $exists: true } }) as AsyncIterable<User>) {
      await users.updateOne({ _id: user._id }, { $set: { email: normalise(user.email!) } });
      updated++;
    }
    context.results.set('normalised', updated);
  },
});
```

- **Types come from the package.** `Db`, `Collection`, `MigrationContext` and the rest are exported from
  `@kevsoft/migrate-mongo`. Import them with `type` (or `import type`), as `verbatimModuleSyntax` requires. See the
  [JavaScript API](../reference/JavaScript-API.md).
- **Import helpers with their `.ts` extension**, e.g. `'../lib/emails.ts'`, as Node.js requires. The tool doesn't
  guess extensions.
- **`defineMigration`** types `db` and `context` for you, so the annotations above are optional.

## What's supported

Anything that's only types is removed before the file runs:

- type annotations on variables, parameters, return types and class fields, and optional `?` parameters and fields;
- `interface`, `type` aliases, `declare` statements, function overloads and `abstract` members;
- generics on functions, classes, methods and calls, e.g. `new Map<string, number>()`;
- `as`, `satisfies` and the non-null `!`;
- `public`, `private`, `protected`, `readonly` and `override` on class fields, and `implements`;
- `import type`, `export type` and `type` on individual imports and exports.

Types are replaced with spaces, so every line and column stays where it was: errors and stack traces point at the right
place in your `.ts` file without source maps.

## What isn't supported

TypeScript that generates code can't just be removed, so it's an error with the file, line and column. It's the same
set that TypeScript's `erasableSyntaxOnly` option (on in the `tsconfig.json` from `init --ts`) flags in your editor, so
you'll usually see it there first.

| Not supported | Instead |
|---|---|
| `enum Status { Active, Closed }` | `const Status = { Active: 'active', Closed: 'closed' } as const;` and `type Status = typeof Status[keyof typeof Status];` |
| `namespace Helpers { ... }` | A module: put it in its own file and import it. (`declare namespace` is fine.) |
| Parameter properties, `constructor(private db: Db) {}` | Declare the field and assign it in the constructor. |
| `import x = require('...')`, `export =` | `import` and `export` |
| Decorators, `@sealed class ...` | Plain functions. |
| Angle-bracket casts, `<User>doc` | `doc as User` |
| `module Helpers { ... }` (a namespace declared with `module`) | `namespace Helpers { ... }` if it only holds types, otherwise a module of its own. (`declare module 'x' { ... }` is fine.) |

Angle-bracket casts are rejected even though they're only types, as Node.js rejects them: removing one can change what
the code means. `docs.map(d => <User>{ name: d.name })` would become an arrow function whose body is a block, returning
nothing, and `return <string>` with the value on the next line would return `undefined`. Generic arrow functions,
`<T>(value: T) => value`, are fine.

`public`, `private`, `protected`, `readonly` and `override` on a parameter outside a constructor are an error too, as
they are in TypeScript.

## Type checking

The tool doesn't type check: it removes the types and runs the code. Check them with TypeScript, in your editor and with
`npm run typecheck` (worth adding to CI):

```json
{
  "compilerOptions": {
    "allowJs": true,
    "checkJs": true,
    "noEmit": true,
    "strict": true,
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

`erasableSyntaxOnly`, `verbatimModuleSyntax` and `allowImportingTsExtensions` make TypeScript accept only what the tool
runs. `"types": ["@kevsoft/migrate-mongo/globals"]` and `"lib": ["es2022"]` give you the runtime's globals (such as
`console`) and keep Node.js and browser types out, as scripts can't use them. `allowJs` and `checkJs` check any
JavaScript migrations alongside the TypeScript ones. Add your helper folders to `include` to check them too. `erasableSyntaxOnly` needs TypeScript 5.8 or later.

## Checksums

A TypeScript migration's checksum is taken from the JavaScript left after its types are removed. Changing only types in
an applied migration (adding an annotation, renaming an interface) doesn't trip
[`onChecksumMismatch`](../reference/Configuration.md#migrations), and nor does renaming an applied `.js` migration to
`.ts` and adding types to it. Changing what it does still does. As for JavaScript, only the migration's own file is
covered, not the helpers it imports: see [Safety](../concepts/Safety.md#what-a-checksum-covers) and
[The JavaScript Runtime](../concepts/JavaScript-Runtime.md#checksums).

## Running in Docker

TypeScript migrations run in the `-bundle` image the same as JavaScript ones, with no Node.js or compile step:

```bash
docker run --rm -v "$PWD:/src" -e PROD_MONGODB_URL ghcr.io/kevbite/migrate-mongo:0.2.0-bundle up --env prod
```

See [Docker](./Docker.md#javascript-and-typescript-projects).

## See also

- [JavaScript Migrations](./JavaScript-Migrations.md)
- [JavaScript API](../reference/JavaScript-API.md)
- [The JavaScript Runtime](../concepts/JavaScript-Runtime.md)
