Publishes the migrations project as a self-contained, single-file executable that runs without .NET. Tool only.

```
migrate-mongo bundle [--runtime <rid>] [--output <dir>]
```

```
$ migrate-mongo bundle -r linux-x64 -o out
Created out/MyApp.Migrations (linux-x64, 78.3 MB) and out/migrate-mongo.yaml
```

## Options

| Option | Default | Meaning |
|---|---|---|
| `-r`, `--runtime` | This machine's | Runtime identifier, e.g. `linux-x64`, `linux-musl-x64`, `win-x64`, `osx-arm64`. Any platform can be built from any OS. |
| `-o`, `--output` | `bundle` | Output directory. |

The bundle is named after the project, and `migrate-mongo.yaml` is copied next to it. When the bundle is for the
current platform, `bundle` checks it starts.

See [Bundles](../../guides/Bundles.md) for running them and using them in pipelines.

A config with only `scripts` (no `project`) has nothing to bundle: the tool runs
[JavaScript migrations](../../guides/JavaScript-Migrations.md) itself, including in the `-bundle` Docker image. A
[mixed project](../../guides/Mixed-CSharp-and-JavaScript-Projects.md)'s bundle also gets a copy of its `scripts`
folder (without `node_modules`, `bin` and `obj`) at the same path relative to `migrate-mongo.yaml`, so it runs both
kinds of migration. Every environment's `scripts` folder is copied, since the bundled config keeps them all, and each
copy replaces the one from the last bundle, so deleted scripts don't linger. `bundle` stops before publishing if a
`scripts` setting is an absolute path, is the config file's own folder or outside it, or overlaps the output folder
(including where one environment's copy would land on another's `scripts` folder).
