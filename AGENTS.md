# AGENTS.md

Kevsoft.MigrateMongo is a MongoDB migrations tool for .NET: a Native AOT command line, `migrate-mongo`, and the NuGet
libraries it and users' projects build on. This file has the commands and the rules for coding agents, and works as a
quick reference for people too. [ARCHITECTURE.md](ARCHITECTURE.md) explains the design and the decisions behind it;
[CONTRIBUTING.md](CONTRIBUTING.md) covers setup, how to shape a change, and releases. The user docs are in [wiki/](wiki/README.md).

## Commands

Run these from the repository root. You need the .NET 11 SDK (`global.json` pins it) and the .NET 10 runtime; the
integration tests also need Docker. Warnings are errors.

```bash
dotnet build Kevsoft.MigrateMongo.slnx -c Release
dotnet format Kevsoft.MigrateMongo.slnx --verify-no-changes --severity warn --no-restore
dotnet test --project tests/Kevsoft.MigrateMongo.Tests -c Release --no-build
dotnet test --project tests/Kevsoft.MigrateMongo.IntegrationTests -c Release --framework net10.0 --filter-class Kevsoft.MigrateMongo.IntegrationTests.DryRunTests
node --test npm/test/npm.test.mjs
docker run --rm -v "$PWD:/repo" -w /repo lycheeverse/lychee --offline --include-fragments --no-progress 'wiki/**/*.md' '*.md' .github/pull_request_template.md
```

- The unit tests take under a minute, on `net10.0` and `net11.0`; add `--framework net10.0` for one. To run fewer, pass a
  full name: `--filter-class Kevsoft.MigrateMongo.Tests.Scripting.ScriptApiParityTests`, or `--filter-method` with
  `Namespace.Class.Method`.
- The integration tests pack the repository into a local feed, install the tool from it and start MongoDB with
  Testcontainers, so even one class takes a minute or more. `DryRunTests` above is just a quick example: run the classes
  your change affects, which are named after what they cover (`ScriptMigrationTests` for JavaScript and TypeScript,
  the classes in `Collections/` for collection definitions, `HostingTests`, `BundleTests`, ...). CI runs them all. Set
  `MIGRATE_MONGO_TEST_MONGODB_URL` to use your own replica set instead of a container.
- Without `--verify-no-changes`, `dotnet format` fixes what it reports.
- `node --test` runs the npm package's own tests. The `lychee` line runs CI's link check (`wiki.yml`) in Docker,
  offline: run it when you change Markdown. A new wiki page needs a name no other page has, which
  `python3 .github/scripts/flatten-wiki.py wiki <new folder>` checks.
- CI fails if the unit tests' line coverage falls below the floor in `.github/workflows/ci.yml` (81%).

## Layout

- `src/`: one project per package (ARCHITECTURE.md lists them). The engine, `Kevsoft.MigrateMongo`, reaches MongoDB only
  through the ports in `Engine/Ports.cs`, which `Kevsoft.MigrateMongo.MongoDriver` implements. `Kevsoft.MigrateMongo.Tool`
  is the command line; `Kevsoft.MigrateMongo.Scripting` runs JavaScript and TypeScript migrations inside it.
- `tests/Kevsoft.MigrateMongo.Tests`: unit tests, in folders mostly named after the project they test. `Architecture/`
  holds the repository's rules.
- `tests/Kevsoft.MigrateMongo.IntegrationTests`: the tool, runners, templates and Docker images against a real MongoDB.
- `npm/migrate-mongo`: the npm package, including the script API's typings (`index.d.ts`).
- `wiki/`: the user docs, which `.github/workflows/wiki.yml` publishes to the GitHub wiki.

`tests/Kevsoft.MigrateMongo.Tests/Architecture/ArchitectureTests.cs` holds the boundaries: Contracts depends on nothing;
the engine depends only on Abstractions and Contracts and calls no driver member; each third-party package is referenced
only by the project that wraps it; only the tool references Scripting and Tunnel; Hosting and the runner don't pull in
scripting or tunnels. If a change doesn't fit a boundary, change the design or raise it in the pull request; don't
loosen the test.

## Rules, and what checks them

| Rule | Checked by |
|---|---|
| A script API change updates `npm/migrate-mongo/index.d.ts` and `wiki/reference/JavaScript-API.md`, and whichever it needs of the operation's handler (in `ReadOperations`, `WriteOperations` or `CommandOperations`), `runtime/migrate-mongo.js` (a new method, or one that reshapes its arguments) and `ScriptApi` (an option with a fixed set of values). | Partly: `ScriptApiParityTests` (exports, objects' members, index options, option values) and `DatabaseOperationsTests.Every_operation_the_runtime_calls_has_a_handler_and_every_handler_is_called`. Nothing checks an operation's other options, and most handlers ignore one they don't read, so test that a new option reaches the driver. |
| Every script database operation has a test in `DatabaseOperationsTests` named after it (`insertOne`: `InsertOne_...`). | `DatabaseOperationsTests.Every_operation_has_a_test_named_after_it` |
| Only `ScriptEngine` creates a Jint `Engine`, so the sandbox's options apply to every script. | `RepositoryRulesTests.Only_ScriptEngine_creates_a_Jint_engine` |
| Library code awaits with `.ConfigureAwait(false)`. The tool, Scripting and tests don't. | CA2007, a build error (`.editorconfig` has the exceptions) |
| Tests pass `TestContext.Current.CancellationToken` to whatever takes a cancellation token. | xUnit1051, a build error |
| The packaged libraries' public members have XML docs. | CS1591, a build error |
| A `TypeScriptEraser` change gets cases in the corpus that compares it with Node.js's own type stripping. | `TypeScriptEraserNodeTests` (skipped locally without Node.js 22.15+ or 24+; fails in CI without it) |
| Text files have LF line endings. | `.gitattributes` (`eol=lf`) converts them on commit |
| A change in behaviour updates the wiki in the same pull request. | Review only (`ScriptApiParityTests` checks the JavaScript API page's import list) |
| A change gets a `CHANGELOG.md` entry under Unreleased, with breaking changes listed first. | Review only |

## Don't

- Switch a warning off to get a build green: no new `NoWarn`, `#pragma warning disable` or `[SuppressMessage]`. Fix the
  code, or argue for the exception in the pull request, with its reason beside it. `RepositoryRulesTests` pins the
  existing ones; `.editorconfig`'s exceptions are reviewed by hand.
- Lower the coverage floor, or skip, delete or weaken a test to get CI green. (Review only.)
- Make `Kevsoft.MigrateMongo.Scripting` packable or add it to `.github/nuget-packages.txt` (`ArchitectureTests`,
  `RepositoryRulesTests`).
- Change what a checksum covers (the checksum tests in `ScriptMigrationSourceTests` and `MigrationGeneratorTests`).
- Add NuGet lock files (`RepositoryRulesTests.No_project_restores_with_a_lock_file`).
- Push tags, run or dispatch `release.yml`, or publish anything: releases are the owner's. (No check stops this.)

## The owner's standing decisions

Reasons, and the other decisions, are in [ARCHITECTURE.md](ARCHITECTURE.md#decisions).

- **2026-12-06:** treat the project as unreleased. Make the better change, with no compatibility shims, but list every
  breaking change in the pull request and in `CHANGELOG.md`.
- **2026-12-06:** `Kevsoft.MigrateMongo.Scripting` ships only inside the tool and is never published to NuGet on its own.
- **2026-12-06:** a migration's checksum covers the migration only: a script's own file or a C# migration's class, not
  the files it imports or the code it calls.
