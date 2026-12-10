## What and why

<!-- One concern per pull request. If this is part of a stack, say which part and what it's based on. -->

## Breaking changes

<!-- Every change that would make someone's existing migrations, config, scripts or code need changing, or "None". -->

## Checklist

- [ ] Tests cover the change (a new script database operation has a `DatabaseOperationsTests` test named after it).
- [ ] A script API change updates `npm/migrate-mongo/index.d.ts`, and the handler, `runtime/migrate-mongo.js` and `ScriptApi` where it needs them, with a test that a new option reaches the driver.
- [ ] A `TypeScriptEraser` change adds cases to `TypeScriptEraserNodeTests` (`Corpus`, `MustReject` or `Differences`).
- [ ] The wiki is updated for any change in behaviour.
- [ ] `CHANGELOG.md` has an entry under Unreleased, with breaking changes listed under Breaking changes.
- [ ] No new `NoWarn`, `#pragma warning disable` or `[SuppressMessage]`, no lowered coverage floor, no skipped tests.

See [CONTRIBUTING.md](../CONTRIBUTING.md) and [AGENTS.md](../AGENTS.md).
