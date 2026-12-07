How `migrate-mongo` keeps concurrent runs, edited code, crashes and cancellations from corrupting your database or its
record of what ran.

None of this protects you from the migrations themselves: they run with the connection's full database rights, and the
tool runs a JavaScript migration's top-level code for every command, `status` included. Review migrations like
application code. [Trust model](./JavaScript-Runtime.md#trust-model) says what a script can and can't reach, and what
that means for C# migrations.

## Locking

Every command that changes something (`up`, `down`, `mark`, `baseline`) first takes a lock: a document in
`_migrations.lock`. Only one run, from the tool or any [app instance](../guides/Running-from-Your-Application.md), can
hold it.

- **Waiting:** a run that finds the lock held waits up to [`lockWaitTimeout`](../reference/Configuration.md#migrations)
  (60 seconds), showing who holds it, then fails with exit code `3`.
- **Renewal:** the lock lasts `lockTtl` seconds (300) and is renewed every third of that while the run is in
  progress, so long migrations keep it. A renewal that fails is retried sooner.
- **Crashes:** if a run dies, its lock expires `lockTtl` seconds later, so nothing is stuck for good. The expiry is
  checked by the database server's clock, so agents whose clocks disagree still agree on when it has expired.
- **Losing it:** if a run can't renew its lock (e.g. it lost its connection for too long), it cancels the running
  migration and stops, rather than carry on alongside another run. It gives up while a third of `lockTtl` is still
  left, whether renewals failed or never answered: that third is a safety margin for the migration to stop in before
  another run could take the lock. Cancellation is cooperative, though, so it can't guarantee that: a migration outside
  a transaction that ignores its `CancellationToken`, or takes longer than that to stop, can keep writing after another
  run has taken over. Observe the token promptly (see [Cancellation](#cancellation)). Transactional migrations are
  safe either way, as their commit is fenced against the lock.
- **Releasing it:** when a run ends, it releases the lock. If that fails (the database is unreachable, say), it's
  logged as a warning and the run's own result stands: the lock expires on its own.
- **Removing one:** [`unlock`](../reference/commands/Command-unlock.md) removes an expired lock, and `unlock --force`
  any lock, but only use that if you're sure its run has stopped.

Many app instances starting at once is safe: one applies the migrations, the others wait and then find nothing to do.

On replica sets and sharded clusters, transactional migrations also fence their commit against a separate ownership
document. A takeover or unlock changes that document atomically with the lease, without conflicting with routine
heartbeats.

## Checksums

Each migration's checksum is taken from its source code, ignoring whitespace, comments and line endings (LF or CR LF),
and stored when it's applied. If an applied migration's code changes, [`validate`](../reference/commands/Command-validate.md),
`plan` and `up` report it, because the database no longer matches what the code says happened.

| [`onChecksumMismatch`](../reference/Configuration.md#migrations) | |
|---|---|
| `fail` (default) | Stop with exit code `4`. |
| `warn` | Warn and carry on. |
| `ignore` | Say nothing. |

To accept a deliberate edit, run [`mark <id> --applied`](../reference/commands/Command-mark.md), which stores the new
checksum. Otherwise revert it and write a new migration.

### What a checksum covers

A checksum covers the migration itself and nothing else:

- a JavaScript or TypeScript migration's own file, not the helpers it imports;
- a C# migration's `[Migration]` class (the declaration with the attribute, if it's `partial`), not the classes and
  methods it calls.

That's deliberate. Helpers are shared: if a checksum covered them, one edit to a helper would flag every applied
migration that uses it, including the many whose result the edit doesn't change, and you'd have to accept each one with
`mark --applied`. The cost is that editing a helper changes what an applied migration would do if it ran again (on a new
environment, or after `down`) without anything reporting it.

So once a migration that uses a helper has been applied, treat the helper as frozen:

- Fix or extend behaviour in a copy, and use the copy from new migrations. Leave the original for the applied ones.
- Or copy what the migration needs into the migration itself, so its checksum covers it.

For example, `20261014164027-normalise-emails.js` imports `normalise` from `lib/emails.js` and has been applied. To
lower-case the domain too, don't change `lib/emails.js`:

```
scripts/
  lib/emails.js        ← used by 20261014164027-normalise-emails.js: leave as it is
  lib/emails-v2.js     ← a copy with the change
  migrations/
    20261014164027-normalise-emails.js
    20261201090000-lowercase-email-domains.js   ← imports from '../lib/emails-v2.js'
```

C# works the same way: add `EmailRulesV2` (or a new method) next to the `EmailRules` class an applied migration
calls, rather than changing `EmailRules`.

## Ordering

Migrations run in id order, comparing ids as text. That's number order only while every id's number has the same
number of digits, as the timestamps `create` makes do, so ids whose leading numbers differ in length (`9-add-y` and
`10-add-x`) are an error that names the two ids, for C# and script migrations alike. A pending migration older than the newest applied one (e.g. from a branch merged late) is
reported by `validate` and stops `up`, because it would run after migrations that were written later. Set
[`allowOutOfOrder: true`](../reference/Configuration.md#migrations) to run it anyway. An applied migration whose code
has gone is reported too.

## Transactions

Where the deployment supports them, each migration runs in its own transaction, together with the write of its state.
A failure leaves nothing half-applied: the migration is still pending and can simply run again. Transient errors are
retried. See [Transactions](../guides/Transactions.md).

Without a transaction, a migration's state is set to `applying` before it runs. If it fails, or the process dies, the
state says so (`failed` or `applying`) and later runs stop until someone checks the data and resolves it with
[`mark`](../reference/commands/Command-mark.md). Nothing guesses. See [Troubleshooting](../guides/Troubleshooting.md).

## Cancellation

Ctrl+C and `SIGTERM` cancel the running migration through its `CancellationToken`, so pass it to every driver call.

- The lock is kept until the migration's code returns, even if it ignores the token, and is then released. When the
  run cancels because it's losing the lock, though, the lock can expire and be taken by another run before code that
  ignores the token (or is slow to stop) returns.
- A transactional migration is rolled back.
- One outside a transaction that ran to the end is recorded as applied, so a cancel doesn't leave a finished migration
  marked `failed`.

Collection changes are cancelled safely too: if creating the replacement in an index rebuild is cancelled, the dropped
index is restored.

## Consistent state

The state, history and lock collections are always read from and written to the primary with majority read and write
concerns, whatever the connection string (or your app's `IMongoClient`) asks for, so a lagging secondary can't hide an
applied migration. See [What Gets Stored](../reference/What-Gets-Stored.md).

## Seeing before doing

- [`plan`](../reference/commands/Command-plan.md) shows what `up` would do and exits `2` if there's anything.
- [`up --dry-run`](../reference/commands/Command-up.md#dry-runs) goes through `up` without changing anything.
- Collection changes that would lose something (rebuilding an index, converting to capped, a validator existing
  documents fail) can be made to stop and ask for an explicit `--allow-*` flag. See
  [Troubleshooting](../guides/Troubleshooting.md#a-collection-change-is-blocked).
