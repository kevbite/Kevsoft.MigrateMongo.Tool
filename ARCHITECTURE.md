# Architecture

How Kevsoft.MigrateMongo is put together, and the decisions behind it, for people changing it. What users see
(commands, configuration, the JavaScript API, what's stored) is on the [wiki](wiki/README.md), and this page links there
rather than repeat it. [AGENTS.md](AGENTS.md) has the commands and the rules; [CONTRIBUTING.md](CONTRIBUTING.md) how
to make a change.

## The projects

| Project (`src/`) | What it is | Ships as |
|---|---|---|
| `Kevsoft.MigrateMongo.Contracts` | The runner protocol, the resolved configuration and the tunnel contracts. No dependencies. | NuGet |
| `Kevsoft.MigrateMongo.Abstractions` | What C# migrations are written against: `IMigration`, `[Migration]`, `MigrationContext`, collection definitions, `IMigrationSource`. | NuGet, with the source generator as its analyzer |
| `Kevsoft.MigrateMongo` | The engine: planning, the lock, state, checksums and history. Reaches MongoDB only through `IMigrationStore` and `IMigrationExecutor` (`Engine/Ports.cs`). | NuGet |
| `Kevsoft.MigrateMongo.MongoDriver` | Those two ports, implemented with the MongoDB driver. | NuGet |
| `Kevsoft.MigrateMongo.Cli` | The command line, `migrate-mongo.yaml` loading and console output, shared by the tool and the runner. | NuGet |
| `Kevsoft.MigrateMongo.Runner` | Makes a user's console project a runner: `return await MigrateMongoRunner.RunAsync(args);`. | NuGet |
| `Kevsoft.MigrateMongo.Hosting` | Runs migrations inside a user's own app, with no tool and no protocol. | NuGet |
| `Kevsoft.MigrateMongo.Aws` | MONGODB-AWS authentication. | NuGet |
| `Kevsoft.MigrateMongo.Tunnel` | SSH tunnels, with SSH.NET. | NuGet |
| `Kevsoft.MigrateMongo.Scripting` | JavaScript and TypeScript migrations, run with Jint. | Inside the tool only |
| `Kevsoft.MigrateMongo.Tool` | The `migrate-mongo` command: Native AOT, targeting `net10.0`. | NuGet tool, release archives, npm, Docker |
| `Kevsoft.MigrateMongo.SourceGenerator` | Finds `[Migration]` classes and collection definitions at compile time, and works out each migration's checksum. | Inside Abstractions |
| `Kevsoft.MigrateMongo.Templates` | The `dotnet new` templates. | NuGet |

Everything builds with the .NET 11 SDK that `global.json` pins. The libraries target `net10.0` and `net11.0`, and the
source generator and templates `netstandard2.0`. The tool targets `net10.0` only, so its Native AOT binaries are linked
by the .NET 10 ILCompiler with the .NET 10 runtime, although the SDK is 11 (see Decisions).

`ArchitectureTests` (in `tests/Kevsoft.MigrateMongo.Tests/Architecture`) holds the boundaries: Contracts depends on
nothing; the engine depends only on Abstractions and Contracts and calls no driver member; each third-party package
(Jint, SSH.NET, YamlDotNet, System.CommandLine, the driver) is referenced only by the project that wraps it; only the
tool references Scripting and Tunnel; Hosting and the runner don't pull in scripting or tunnels; and the list of
packable projects is fixed.

## The tool and the runner

C# migrations are compiled into the user's own project, against the .NET runtime and MongoDB driver that project
chooses. The tool never loads that code. For every command that works on the database (`status`, `up`, `down`, ...),
`RunnerCommand` (in the tool):

1. builds the project with `dotnet build` (skipped with `--no-build`) and asks MSBuild for its output, or takes the
   executable given with `--runner`, such as a [bundle](wiki/guides/Bundles.md);
2. runs it with `--mm-handshake`, and the runner prints one JSON line (`HandshakeInfo`): the protocol versions it
   speaks and its library, driver and .NET versions;
3. picks the highest protocol version both sides support, or stops with exit code 5 and says which side to update;
4. opens the SSH tunnel, if the config has one;
5. runs it again with `--mm-protocol`, writes a `RunnerRequest` (the command, its arguments and the resolved config) as
   the first line of its stdin, and reads `RunnerEvent`s back from its stdout, one JSON object per line, including a
   `result` event with the command's outcome. The first Ctrl+C sends a `cancel` line on stdin, so the runner cancels the
   command and releases its lock; a later one lets the tool die (`CancelRequests`).

The exit code in that `result` becomes the tool's (`ExitCodes` in `Contracts/Protocol/Protocol.cs`, and the wiki's [Exit
Codes](wiki/reference/Exit-Codes.md)); a runner that exits without reporting one is a failure (1).
`ProtocolVersions.Supported` is `[1, 2]`: version 2 lets the config set `scripts`, which C# runners refuse. The
handshake is what lets a tool and a runner built from different releases work together, so a change to the request or
the events that an older runner or tool couldn't read needs a new version.

The runner also runs on its own (a bundle, or `dotnet run`), reading `migrate-mongo.yaml` itself through Cli; Hosting
calls the engine in-process. The wiki's [How It Works](wiki/concepts/How-It-Works.md) shows the same from a user's side.

## Migration sources

The engine runs whatever an `IMigrationSource` (Abstractions) gives it: migrations, each with an id, a name and a
checksum, and collection definitions, each named after its collection. Both carry the `Source` and `Origin` recorded in
history.

- **C#.** The source generator emits a registry of the project's `[Migration]` classes, with their checksums, and its
  collection definitions. `CompiledMigrationSource` (Runner) reads the registries of the entry assembly and the
  assemblies it references, or of the assemblies the runner's options name.
- **JavaScript and TypeScript.** `ScriptMigrationSource` (Scripting) reads `migrations/` and `collections/` under the
  config's `scripts` folder. Only the tool loads it: when the config sets `scripts`, the tool runs *itself* as the
  runner (`Program.cs` checks for `--mm-handshake` and `--mm-protocol` before anything else and passes
  `ScriptRunSourceResolver`). So a scripts project needs no .NET SDK, and C# runners never carry Jint:
  `CompiledRunSourceResolver`, a C# runner's default, refuses a config with `scripts`.

A checksum covers the migration itself, not what it imports or calls: see Decisions, and the wiki's
[What a checksum covers](wiki/concepts/Safety.md#what-a-checksum-covers).

## The scripting pipeline

One script file, from disk to the database. Everything here is in `src/Kevsoft.MigrateMongo.Scripting`.

1. `ScriptFiles` knows a scripts folder's layout; `ScriptSource` reads a file and works out its checksum.
2. `TypeScriptEraser` turns TypeScript into JavaScript by blanking out the types with spaces, keeping every line and
   column where it was, as Node.js's type stripping does. TypeScript that generates code (enums, namespaces with values,
   parameter properties, decorators, ...) is rejected with a suggested fix. `TypeScriptEraserNodeTests` compare its
   output with Node.js's.
3. `ScriptHost` puts one file's engine together: `ScriptEngine` (the only place a Jint `Engine` is created: .NET interop
   off, modules only from under the scripts folder through `SnapshotModuleLoader`, the run's cancellation, a stack guard
   and a regular expression timeout), `EventLoop`, `BsonMarshaller`, `ScriptConsole` and, given a `MigrationContext`,
   `MongoBridge`.
4. Script code runs on a `ScriptThread` with a 16 MB stack, so how deep a script can recurse doesn't depend on the
   thread that called it.
5. Scripts import `@kevsoft/migrate-mongo` (`ScriptModule`, written in `runtime/migrate-mongo.js`). Its database
   methods call the host's `run` native with an operation's name; `MongoBridge` passes it to that operation's
   `DatabaseOperations` handler (in `WriteOperations`, `ReadOperations` or `CommandOperations`), which calls the driver
   with `BsonDocument`s only, through the `MigrationContext`, so every call is tracked and shows up in `show`.
6. `ScriptApi` defines once, from the C# enums, what the API's string options accept. The runtime checks scripts against
   it. `ScriptApiParityTests` compare the runtime's exports and the members of its objects, the index options and
   `ScriptApi`'s values with the npm package's typings (`npm/migrate-mongo/index.d.ts`). They don't check an operation's
   other options: most handlers ignore an option they don't read, so a test has to show that a new one reaches the
   driver.

So a change to the script API touches the typings, the tests and the wiki's [JavaScript
API](wiki/reference/JavaScript-API.md), and whichever of the handler, the runtime (for a new method, or one that
reshapes its arguments) and `ScriptApi` (for an option with a fixed set of values) it needs. An option the runtime
passes through needs only the handler. The wiki's [JavaScript Runtime](wiki/concepts/JavaScript-Runtime.md) describes
the sandbox and its trust model.

## State

`MongoMigrationStore` (MongoDriver) keeps four collections, named after the config's `stateCollection`: `_migrations`
(one document per migration), `_migrations.history` (append-only), `_migrations.lock` and `_migrations.collections` (one
document per collection definition). The wiki's [What Gets Stored](wiki/reference/What-Gets-Stored.md) has their
documents.

One run holds the lock at a time. `LockLease` (engine) takes it, renews it every third of its TTL, and counts it lost,
cancelling the run, once a third of the TTL is all that's left; the store sets the expiry, so agents' clocks don't
matter. Where the deployment supports transactions, a transactional migration commits only if a separate fence document
still names its run (`IMigrationStore.FenceLockAsync`), and taking over or removing the lock changes that document, so a
run that lost its lock can't commit afterwards. Cancellation is cooperative, though: a migration outside a transaction
that ignores its cancellation token, or is slow to stop, can still be writing after another run takes over. The wiki's
[Safety](wiki/concepts/Safety.md) covers what users see.

## Two MongoDB driver versions

`Directory.Build.props` sets both.

- `MongoDriverVersion` (3.9.0) is the lowest supported driver. The libraries compile against it and declare it as their
  minimum, so a user's project can use any later 3.x release; that's why MongoDriver sticks to long-standing,
  non-obsolete driver APIs. CI's `driver-compat` job builds and tests the libraries with the floor and with the newest
  release (`-p:MongoDriverVersion=`).
- `ToolMongoDriverVersion` (3.14.1) is the driver the tool ships with, for the scripts it runs itself; `migrate-mongo
  init` and the template put it in new projects. It's kept on the newest stable release that's at least three days old,
  and the nightly workflow opens an issue when there's a newer one.

## Distribution

`release.yml` runs when a `v*.*.*` tag is pushed on a commit that's on `main` (`check-release-tag.sh`). MinVer turns
the tag into the version. After CI passes, it publishes:

- **NuGet:** the packable projects, and the tool as a pointer package with a Native AOT package per runtime identifier
  and a framework-dependent `any` fallback (`ToolPackageRuntimeIdentifiers` in the tool's project file).
  `.github/nuget-packages.txt` lists every package ID, and `check-packages.sh` checks the packed set against it.
- **A GitHub release:** the Native AOT binaries as archives, `install.sh` and `install.ps1`, the `.nupkg` and `.snupkg`
  files, and `SHA256SUMS`.
- **npm:** `@kevsoft/migrate-mongo` and one `@kevsoft/migrate-mongo-<platform>` package per binary (`npm/build.mjs`).
- **Docker:** `ghcr.io/kevbite/migrate-mongo`, the tool with the .NET SDK, and its `-bundle` tags, with no .NET at all,
  both built from the same Native AOT binaries (`docker/Dockerfile`).

Releases are the owner's to make: see [CONTRIBUTING.md](CONTRIBUTING.md#releases).

## Decisions

Add a decision here, with its date and reason, in the pull request that makes it.

| Date | Decision | Why |
|---|---|---|
| 2026-12-06 | **The owner's:** treat the project as unreleased. Make the better change, with no compatibility shims, although 1.0.x and 1.1.0 are published. List every breaking change in the pull request and in [CHANGELOG.md](CHANGELOG.md). | The cleaner design is worth more than stability at this stage. |
| 2026-12-06 | **The owner's:** `Kevsoft.MigrateMongo.Scripting` ships only inside the tool and is never published to NuGet on its own. | JavaScript and TypeScript support is a feature of the tool, not a library for C# apps; users get it through the tool's packages, binaries and images. |
| 2026-12-06 | **The owner's:** a migration's checksum covers the migration (a script's own file, a C# migration's class), not the files it imports or the code it calls. | If it covered shared helpers, one edit to a helper would flag every applied migration that uses it ([Safety](wiki/concepts/Safety.md#what-a-checksum-covers)). |
| 2026-12-07 | No NuGet lock files (#66). | They fail restore under CI's `-p:MongoDriverVersion=` override and under RID-specific restores, and they pin SDK-implicit packages that change with every SDK patch. `nuget.config`'s source mapping covers what they'd protect against. |
| 2026-12-07 | The tool stays on `net10.0` for now, so its Native AOT binaries are .NET 10 builds, made with the .NET 11 SDK (#67). | Measured against targeting `net11.0`: no gain worth having (0.6 ms faster start, 0.8% bigger binary), the build needs changes only `net11.0` would use, the RID packages and the `any` fallback would need different target frameworks, and .NET 11 raises the x64 baseline, so older CPUs would get a binary that doesn't start. |
