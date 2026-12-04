A C# migrations project can also have [JavaScript or TypeScript migrations](./JavaScript-Migrations.md) and collection
definitions. That's useful when some of the team would rather write a data fix in JavaScript, or a front-end team
wants to own its collections' indexes.

## Setting it up

Add `scripts` next to `project` in `migrate-mongo.yaml`, relative to the config file:

```yaml
project: src/MyApp.Migrations
scripts: scripts   # holds migrations/ and collections/
mongodb:
  url: ${MONGODB_URL}
  databaseName: myapp
```

To get the folders and editor types too, point `init --js` (or `--ts`) at the scripts folder with a throw-away config
file, then delete it:

```
$ migrate-mongo init --js --project scripts --file scratch.yaml
Created scratch.yaml
Created scripts/jsconfig.json
Created scripts/package.json
$ rm scratch.yaml
$ cd scripts && npm install
```

That creates `scripts/migrations/` and `scripts/collections/` as well. `package.json` brings the types (in the
`@kevsoft/migrate-mongo` npm package, at the tool's version) and TypeScript, for `npm run typecheck`. Keep the
package's version in step with the tool when you update it. See
[Type checking](../reference/JavaScript-API.md#type-checking).

## One timeline

The C# and JavaScript migrations form one timeline, ordered by id, and run in one batch. `status`, `plan`, `up`,
`down`, `show` and every other command treat them the same; `show` gives each migration's `Source`.

- `create` makes a C# migration, and `create --js` or `create --ts` a script one. Each picks an id that no migration
  has used.
- An id defined in both C# and JavaScript is an error, and so is a collection or view defined in both.
- JavaScript collection definitions are applied with the C# ones, after the migrations.

## Where the scripts run

The scripts run in your migrations project's runner, next to the C# migrations, with your project's `MongoDB.Driver`
version. The runner has to be new enough to run them: a `Kevsoft.MigrateMongo.Runner` from before JavaScript
migrations stops the run with [exit code `5`](../reference/Exit-Codes.md) rather than leaving the scripts out. Update
the package to the tool's version.

The project still has to build, so run a mixed project where there's a .NET SDK, e.g. the main
[Docker image](./Docker.md), not `-bundle`.

## Bundles and running from your application

- A [bundle](./Bundles.md) runs both: `bundle` copies the `scripts` folder next to the bundled `migrate-mongo.yaml`.
  Keep that folder (and any environment's) as a relative path to a subfolder of the config file's folder so it can.
- [Running from your application](./Running-from-Your-Application.md) only runs C# migrations. If you deploy that way,
  keep every migration in C#, or run the tool against the project (`migrate-mongo up`) so the scripts run as well.

## Moving a migration between languages

A migration's checksum depends on its source, and C# and JavaScript are different sources. Don't rewrite an applied
migration in the other language: write a new one. See [Safety](../concepts/Safety.md#checksums).

## See also

- [JavaScript Migrations](./JavaScript-Migrations.md)
- [The JavaScript Runtime](../concepts/JavaScript-Runtime.md#where-scripts-run)
- [Configuration](../reference/Configuration.md#project-and-connection)
