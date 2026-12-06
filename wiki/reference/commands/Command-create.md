Creates a new migration file. Tool only. It only reads `project`, `scripts` and `migrationTemplate` from the config, so
it works without connection variables set.

```
migrate-mongo create <name> [--minimal] [--js | --ts]
```

```
$ migrate-mongo create AddEmailIndexToUsers
Created src/MyApp.Migrations/Migrations/M20261014164028_AddEmailIndexToUsers.cs
```

## Arguments and options

| | Meaning |
|---|---|
| `<name>` | The migration's name in PascalCase, e.g. `AddEmailIndexToUsers`. It becomes the class name, and in kebab-case (`add-email-index-to-users`) the migration's name. |
| `--minimal` | Write bare `UpAsync` and `DownAsync` methods, without the commented results and tracking examples. Ignores `migrationTemplate`. |
| `--js` | Write a JavaScript migration. Only in a project with `scripts`; in a C# project it's an error. |
| `--ts` | Write a TypeScript migration. Only in a project with `scripts`; in a C# project it's an error. |

## What it writes

The file goes in the project's `Migrations` folder, as `M<id>_<Name>.cs`, in the `<project root namespace>.Migrations`
namespace. The id is the current UTC time (`yyyyMMddHHmmss`); if a migration already has that id, it
steps forward a second.

With [`migrationTemplate`](../Configuration.md#migrations) set, that file is used instead of the built-in template.
See [Custom Templates](../../guides/Custom-Templates.md).

A script migration goes in `<scripts>/migrations/` as `<id>-<kebab-name>.js` or `.ts`, e.g.
`migrations/20261014164028-add-email-index-to-users.ts`. Without `--js` or `--ts`, it's in the language of the newest
migration there, or TypeScript if there are none yet and the scripts folder has a `tsconfig.json`. A `.js` or `.ts`
`migrationTemplate` sets the language instead. See
[JavaScript Migrations](../../guides/JavaScript-Migrations.md) and
[TypeScript Migrations](../../guides/TypeScript-Migrations.md).

## See also

- [Writing Migrations](../../guides/Writing-Migrations.md)
