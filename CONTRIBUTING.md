# Contributing

Thanks for helping. Three files share the work, and none of them repeats another:

- [AGENTS.md](AGENTS.md) has the commands and the rules, with the check behind each. It's written for coding agents, but
  it's the same list for people: read it before your first change.
- [ARCHITECTURE.md](ARCHITECTURE.md) explains how the pieces fit and why.
- This file covers setup, how to shape a change, and releases.

User documentation lives in [wiki/](wiki/README.md), next to the code it describes.

## Setup

You need:

- the .NET 11 SDK ([global.json](global.json) pins the version) and the .NET 10 runtime, since everything is tested on both;
- Docker, for the integration tests (they start MongoDB Atlas Local with [Testcontainers](https://dotnet.testcontainers.org/));
- Node.js 22.15+ or 24+, for the tests that compare the TypeScript eraser with Node.js's own type stripping (they're
  skipped without it locally, but CI runs them) and for the npm package's own tests.

Then build and test with the commands in [AGENTS.md](AGENTS.md#commands).

The integration tests pack the repository into a local NuGet feed and install the tool from it. To use your own MongoDB
instead of a container, set `MIGRATE_MONGO_TEST_MONGODB_URL` (a replica set, so transactions work). To test packages
you've already packed, set `MIGRATE_MONGO_PACKAGE_VERSION` and `MIGRATE_MONGO_PACKAGE_FEED`.

## Adding a migration feature, end to end

Say you're adding an option to a database operation that migrations can use.

1. **Find where it lives.** JavaScript and TypeScript migrations reach the driver only through
   `src/Kevsoft.MigrateMongo.Scripting`: each operation's handler (in `ReadOperations`, `WriteOperations` or
   `CommandOperations`) calls the driver through the `MigrationContext`. So a script-only option changes that handler and
   nothing in the other projects. Something C# migrations get too, such as a builder method, starts in
   `src/Kevsoft.MigrateMongo.Abstractions` (what migrations are written against) and `src/Kevsoft.MigrateMongo.MongoDriver`
   (what talks to MongoDB).
2. **Change the script API's files together.** The typings in `npm/migrate-mongo/index.d.ts` always change. The runtime,
   `runtime/migrate-mongo.js`, changes only for a new method or one that reshapes its arguments; most pass options
   straight through. `ScriptApi` changes only for an option with a fixed set of values. `ScriptApiParityTests` catches
   the runtime, `ScriptApi` and the typings disagreeing about methods and values, but not about an operation's options.
3. **Test it.** Handlers ignore options they don't read, so a missing one fails silently: test that the option reaches
   the driver, in `DatabaseOperationsTests` (in a test named after the operation) for scripts, or in the folder for the
   project you changed under `tests/Kevsoft.MigrateMongo.Tests`. What needs a real server goes in
   `tests/Kevsoft.MigrateMongo.IntegrationTests` (`ScriptMigrationTests` for scripts).
4. **Update the docs.** Update the wiki pages that describe the behaviour: for scripts,
   [JavaScript API](wiki/reference/JavaScript-API.md) and the [guide](wiki/guides/JavaScript-Migrations.md); for C#,
   the guide for the feature (such as [Indexes](wiki/guides/Indexes.md)); for the command line or config,
   [Commands](wiki/reference/Commands.md) and [Configuration](wiki/reference/Configuration.md).
5. **Add to the changelog.** Add a line under Unreleased in [CHANGELOG.md](CHANGELOG.md), with the pull request's number
   once it has one: under Breaking changes if anyone's existing migrations, config, scripts or code would have to change.

## Shaping a pull request

- **One concern per pull request.** A fix, a feature or a refactoring, not all three. Moving code and changing it go in
  separate commits, or separate pull requests, so the move can be reviewed as a move.
- **Stack a large change.** Split it into pull requests that each build, pass and make sense on their own, each based on
  the branch before it, and say in each description where it sits in the stack.
- **A test for every new script API member**, in `DatabaseOperationsTests` for a database operation, and in the typings
  for `ScriptApiParityTests` to check.
- **Lean on Node.js for eraser changes.** When `TypeScriptEraser` changes, add cases to `TypeScriptEraserNodeTests`:
  `Corpus` for what both must erase the same way, `MustReject` for what both must refuse, and `Differences`, with the
  reason, for anything we deliberately do differently. CI runs them against Node.js.
- **Say what breaks.** List every breaking change in the description and in the changelog. The project is treated as
  unreleased, so a better design is welcome even when it breaks something ([Decisions](ARCHITECTURE.md#decisions)), but it
  must never be a surprise.
- Fill in the [pull request template](.github/pull_request_template.md). `.github/CODEOWNERS` asks the owner to review.

## Releases

Releases are made by the owner, never by contributors or agents. In outline: the Unreleased section of the changelog
becomes the new version, a `v<major>.<minor>.<patch>` tag (with `-<pre-release>` for a preview) is pushed on a commit on
`main`, and [release.yml](.github/workflows/release.yml) checks the tag, runs CI and publishes to NuGet, npm, a GitHub
release and ghcr.io. [ARCHITECTURE.md](ARCHITECTURE.md#distribution) lists what each destination gets.
