Creates `migrate-mongo.yaml` and a migrations project, or with `--js` or `--ts` a folder for
[JavaScript](../../guides/JavaScript-Migrations.md) or [TypeScript](../../guides/TypeScript-Migrations.md) migrations.
Tool only.

```
migrate-mongo init [--project <path>] [--js | --ts] [--auth aws] [--file <path>]
```

```
$ migrate-mongo init --project src/MyApp.Migrations
Created migrate-mongo.yaml
Created src/MyApp.Migrations/MyApp.Migrations.csproj
Created src/MyApp.Migrations/Program.cs
Created src/MyApp.Migrations/.editorconfig
Next: set MONGODB_URL, then run `migrate-mongo create <Name>` and `migrate-mongo status`.
```

## Options

| Option | Default | Meaning |
|---|---|---|
| `-p`, `--project` | `Migrations` | Where to create the project. If it already has a `.csproj`, that project is used instead and only the config is written. With `--js` or `--ts`, the scripts folder (default: the config file's directory). |
| `--js` | | Set up JavaScript migrations instead of a C# project. No .NET needed. |
| `--ts` | | Set up TypeScript migrations instead of a C# project. No .NET needed. |
| `--auth aws` | | Also reference `Kevsoft.MigrateMongo.Aws` for [AWS IAM authentication](../../guides/AWS-IAM-Authentication.md). Not with `--js` or `--ts`. |
| `-f`, `--file` | `migrate-mongo.yaml` | Where to write the config file. |

## What it creates

- **`<project>.csproj`**: targets your SDK's .NET version and references `Kevsoft.MigrateMongo.Runner` and
  `MongoDB.Driver` (and, with `--auth aws`, `Kevsoft.MigrateMongo.Aws` and `MongoDB.Driver.Authentication.AWS` at the
  same version as the driver).
- **`Program.cs`**: `return await MigrateMongoRunner.RunAsync(args);`
- **`.editorconfig`**: makes CA2016 a warning, so calls that don't pass the migration's `CancellationToken` are flagged.
- **`migrate-mongo.yaml`**: `project:` pointing at the project, `mongodb.url: ${MONGODB_URL}`, `databaseName` (the
  first part of the project name, lower-cased) and the main settings with their defaults. With `--auth aws`, a comment
  shows an AWS IAM connection string.

With `--js` or `--ts`, it creates:

- **`migrations/`** and **`collections/`** in the scripts folder.
- **`jsconfig.json`** (`--js`) or **`tsconfig.json`** (`--ts`), if it doesn't exist, to type check the scripts against
  the types in the `@kevsoft/migrate-mongo` npm package. See
  [Type checking](../JavaScript-API.md#type-checking).
- **`package.json`**, or adds to the existing one without changing anything already in it: the dev dependencies
  `@kevsoft/migrate-mongo` (at the tool's version) and `typescript`, and the scripts `typecheck` and, when the config
  file is in the same folder, `migrate:status`, `migrate:up` and `migrate:down` (they pass `--file` for a config
  that isn't `migrate-mongo.yaml`, and are left out if its name has `"`, `$`, `` ` ``, `\`, `%` or `!`, which can't be
  passed safely to both sh and cmd). A new one is `"private": true` and
  `"type": "module"`.
- **`migrate-mongo.yaml`** with `scripts:` instead of `project:`.

```
$ npx @kevsoft/migrate-mongo init --ts
Created migrate-mongo.yaml
Created tsconfig.json
Updated package.json
Next: run `npm install`, set MONGODB_URL, then run `npx migrate-mongo create <name>` and `npx migrate-mongo status`. `npm run typecheck` checks the migrations' types.
```

See [Getting Started with JavaScript](../../getting-started/Getting-Started-JavaScript.md) and
[Mixed C# and JavaScript Projects](../../guides/Mixed-CSharp-and-JavaScript-Projects.md).

## See also

- [Project Setup](../../getting-started/Project-Setup.md), including the `dotnet new` templates
- [Configuration](../Configuration.md)
