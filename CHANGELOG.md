# Changelog

Notable changes to Kevsoft.MigrateMongo, in the format of [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Versions
follow [Semantic Versioning](https://semver.org/), but until the owner says otherwise the project is treated as unreleased:
breaking changes are made without compatibility shims, and each one is listed here first.

## [Unreleased]

### Breaking changes

- **`migrate-mongo version`** output, as text and as the JSON `message`, now ends with ` MongoDB.Driver/<version>` (#71).
- **The tool and the `dotnet new` template use MongoDB.Driver 3.14.1** instead of 3.13.0. The libraries' minimum stays
  3.9.0 (#71).
- **Docker images run as `app` (UID 1654), not root.** On Linux, a container that writes to a bind-mounted folder (builds
  in the SDK image, `init`, `create`) needs `--user "$(id -u):$(id -g)"` (#75).
- **The `-bundle` Docker image is Ubuntu chiseled:** no shell or package manager, so `--entrypoint sh` and derived images
  that `RUN apt-get` no longer work (#75).
- **The install scripts refuse non-HTTPS URLs and redirects**, except `http://` to 127.0.0.1, localhost or `[::1]` (#75).
- **Changed checksums:** a migration applied from a CR LF checkout with a line break inside a token (a multi-line template
  literal, or a verbatim, raw or multi-line C# string) gets a new checksum. `validate` reports it once; `mark <id>
  --applied` accepts it (#69).
- **Migration ids whose leading numbers have different lengths are rejected** (`9-x` alongside `10-y`). Ids made by
  `migrate-mongo create` are unaffected (#69).
- **Hosting validation:** invalid options throw `OptionsValidationException` at start-up (`ValidateOnStart`) instead of
  `InvalidOperationException`. A `LockTtl` under 3 seconds, and tunnel settings the config file would refuse, are now
  refused (#69).
- **Config errors:** several problems in `migrate-mongo.yaml` are reported together, messages name full keys
  (`'tunnel.password'`), and an empty `stateCollection` is an error (#69).
- **Messages** show `<redacted>` where a connection string's credentials were (#75).
- **`IMigrationSource`:** `GetMigrations()` and `GetCollections()` are replaced by
  `LoadAsync(CancellationToken)`, which returns `MigrationSourceContents` (#68).
- **Collections in the API are read-only types:** the Contracts results (`CommandResult`, `CollectionInfo`,
  `MigrationOutputInfo`, `ShowResult`, `CommandArguments`) use `IReadOnlyList<T>`, and `StoredCollectionState.Hidden` is an
  `IReadOnlyDictionary`. `MigrateMongoRunnerOptions.Assemblies` and `.Sources` are `IList<T>`, and
  `MongoMigrationOptions.CollectionIgnore` has no setter (#66).
- **Exceptions** (`MongoTunnelException`, `MigrationExecutionException`, `ConfigException`) have the three standard
  constructors (#66).
- **Releases** need a strict `v<major>.<minor>.<patch>[-<pre-release>]` tag on a commit on `main`, and queue rather than
  overlap (#71).

For anyone on a preview build of JavaScript and TypeScript migrations, which are new since 1.1.0:

- TypeScript that Node.js also refuses is rejected: `<T>expr` casts (use `expr as T`), parameter modifiers outside a
  constructor implementation, and `module Foo { }` (use `namespace`) (#69).
- A link in the scripts folder that leads outside it is refused, `Atomics.wait` throws, and a regular expression that runs
  for more than 10 seconds fails the migration (#75).
- `import { createDb }` is gone, and `context.results.note(message, 'warn')` throws: use `'warning'` (#68).
- `Kevsoft.MigrateMongo.Scripting` is not a package; it ships only inside the tool (#68).

### Added

- JavaScript and TypeScript migrations and collection definitions, run by the tool itself with no .NET SDK, and the
  `@kevsoft/migrate-mongo` npm package with the API's typings (#45, #63, #64).
- `NO_COLOR` and `FORCE_COLOR` are honoured (#67).
- A security policy (`SECURITY.md`) and a [Verifying Downloads](wiki/getting-started/Verifying-Downloads.md) page (#75).
- The GitHub release carries the NuGet packages as built and attested (#75).
- The packaged libraries' public API is documented (#66, finished in the review's section 8), and Hosting and Aws are
  marked AOT-compatible (#66).

### Changed

- The runner protocol is version 2: the config may set `scripts`, which only the tool loads (#68).
- The engine's lock is held by its own lease: each renewal gets at most a third of the TTL, and the lock counts as lost
  once a third is all that's left (#69).
- The Docker images' base images are pinned by digest (#75).
- Builds use NuGet source mapping, audit every package, and skip packages less than three days old (#66, #67).

### Fixed

- Runaway recursion in a script throws `RangeError: Maximum call stack size exceeded` instead of crashing the runner
  with the lock still held (#69).
- Releasing the lock, or recording a failure, no longer hides the migration's own error when the database is unreachable
  (#69).
- A cancelled SSH tunnel disposes its connection (#69).
- `migrate-mongo version` reports `aot` only for the Native AOT build (#69).
- An `AggregateException` from the driver is classified by all its exceptions, not just the first (#70).
- Credentials no longer reach `ToString()`, messages or history (#75).
- A JavaScript or TypeScript collection definition is recorded in history, and named in collection events, by its file
  path (`collections/orders.js`) instead of its extension (`js`). History already stored keeps the old name (#84).
- YamlDotNet is 18.1.2, which fixes a high-severity advisory
  ([GHSA-r5w3-c3gf-w53h](https://github.com/advisories/GHSA-r5w3-c3gf-w53h)): a config file with a mapping key that
  contains itself crashed the process. Projects that reference `Kevsoft.MigrateMongo.Runner` or `.Cli` no longer get
  NU1903 from it (#91).
- A release publishes the npm packages: npm read the tarballs' relative paths as GitHub repositories and failed (#94).

## Earlier releases

- [1.1.0](https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/releases/tag/v1.1.0) (2026-11-23)
- [1.0.1](https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/releases/tag/v1.0.1) (2026-11-03)
- [1.0.0](https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/releases/tag/v1.0.0) (2026-11-02)
- [1.0.0-rc.1](https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/releases/tag/v1.0.0-rc.1) (2026-10-31)

[Unreleased]: https://github.com/kevbite/Kevsoft.MigrateMongo.Tool/compare/v1.1.0...HEAD
