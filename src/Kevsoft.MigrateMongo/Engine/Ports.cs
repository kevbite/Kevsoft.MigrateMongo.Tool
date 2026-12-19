using Kevsoft.MigrateMongo.Protocol;

namespace Kevsoft.MigrateMongo.Engine;

internal static class MigrationStates
{
    public const string Applied = "applied";
    public const string Applying = "applying";
    public const string RollingBack = "rollingBack";
    public const string Failed = "failed";
    public const string Pending = "pending";
}

internal static class HistoryEvents
{
    public const string Applied = "applied";
    public const string RolledBack = "rolledBack";
    public const string Failed = "failed";
    public const string MarkedApplied = "markedApplied";
    public const string MarkedUnapplied = "markedUnapplied";
    public const string Baselined = "baselined";

    /// <summary>A collection's indexes were brought in line with its definition.</summary>
    public const string Reconciled = "reconciled";

    /// <summary>A collection or view that isn't declared was dropped (<c>collections.prune: drop</c>).</summary>
    public const string Dropped = "dropped";

    /// <summary>The <see cref="HistoryRecord.Kind"/> of a collection definition's entries.</summary>
    public const string CollectionKind = "collection";
}

/// <summary>Who/what applied a migration.</summary>
public sealed class Provenance
{
    /// <summary>The name of the machine the run was on (<see cref="Environment.MachineName"/>).</summary>
    public string Host { get; set; } = "";

    /// <summary>The operating system user the run was under (<see cref="Environment.UserName"/>).</summary>
    public string User { get; set; } = "";

    /// <summary>
    /// What started the run: the migrate-mongo tool and its version, e.g. <c>migrate-mongo/0.2.0 (linux-x64; aot)</c>, or
    /// <c>app/</c> and the application's name when an application ran it. Null when a runner ran on its own, without the tool.
    /// </summary>
    public string? Tool { get; set; }

    /// <summary>The version of Kevsoft.MigrateMongo that did the run, e.g. <c>0.2.0</c>.</summary>
    public string Library { get; set; } = "";

    /// <summary>The version of the MongoDB C# driver loaded at runtime, e.g. <c>3.12.0</c>.</summary>
    public string Driver { get; set; } = "";

    /// <summary>The version of the .NET runtime the run was on (<see cref="Environment.Version"/>), e.g. <c>10.0.12</c>.</summary>
    public string Runtime { get; set; } = "";
}

/// <summary>A document in the state collection (one per migration that isn't pending).</summary>
public sealed class StoredMigrationState
{
    /// <summary>The schema version this library writes. Documents with a higher version are refused.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>The migration's id, e.g. <c>20261014164028</c>; the document's <c>_id</c>.</summary>
    public string Id { get; set; } = "";

    /// <summary>
    /// The schema version the document was written with (<see cref="CurrentSchemaVersion"/> by default). Commands that write
    /// refuse to run while any document has a higher one.
    /// </summary>
    public int V { get; set; } = CurrentSchemaVersion;

    /// <summary>The migration's kebab-case name, e.g. <c>add-email-index-to-users</c>.</summary>
    public string Name { get; set; } = "";

    /// <summary>Kind of source: <c>csharp</c> for a C# migration, <c>js</c> for a JavaScript or TypeScript one.</summary>
    public string Source { get; set; } = "";

    /// <summary>Where the migration came from: a C# migration's full class name, or a script's file relative to the scripts folder.</summary>
    public string Origin { get; set; } = "";

    /// <summary>
    /// The migration's checksum when it was applied, e.g. <c>sha256:…</c>. A different checksum in the code means the
    /// migration was changed after it was applied.
    /// </summary>
    public string Checksum { get; set; } = "";

    /// <summary>
    /// <c>applying</c>, <c>applied</c>, <c>rollingBack</c> or <c>failed</c>. A pending migration has no document. Any state
    /// but <c>applied</c> blocks later runs until it's resolved with <c>mark</c>.
    /// </summary>
    public string State { get; set; } = "";

    /// <summary>Direction of the last operation (<c>up</c> or <c>down</c>).</summary>
    public string Direction { get; set; } = "up";

    /// <summary>
    /// The batch the migration was applied in. Each <c>up</c> or <c>baseline</c> that applies migrations numbers its batch one
    /// higher than the highest stored, and <c>down --batch</c> rolls back the highest.
    /// </summary>
    public int Batch { get; set; }

    /// <summary>Whether the migration ran in a transaction. False for one that was baselined, or marked applied without running.</summary>
    public bool Transactional { get; set; }

    /// <summary>
    /// When the migration was applied, baselined or marked applied (UTC). Null while it's being applied and after applying it
    /// failed; rolling it back doesn't change it.
    /// </summary>
    public DateTime? AppliedAt { get; set; }

    /// <summary>When the document was last written (UTC).</summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// How long applying the migration took, in milliseconds, or how long it ran before it failed. <c>0</c> for a baselined
    /// migration; null while it's being applied and when it was marked applied without running.
    /// </summary>
    public long? DurationMs { get; set; }

    /// <summary>The id of the run that last wrote the document, as in its history entries and the lock it held.</summary>
    public string RunId { get; set; } = "";

    /// <summary>
    /// When <see cref="State"/> is <c>failed</c>, why: the exception's type and message, with any connection string's secrets
    /// hidden. Otherwise null.
    /// </summary>
    public string? Error { get; set; }

    /// <summary>The machine, user and versions of the run that applied, baselined or marked the migration.</summary>
    public Provenance AppliedBy { get; set; } = new();

    /// <summary>What the last run recorded (results, notes and operations), if anything.</summary>
    public MigrationOutputInfo? Output { get; set; }
}

/// <summary>A document in the collections state collection: the last declaration <c>up</c> applied for one collection.</summary>
public sealed class StoredCollectionState
{
    /// <summary>The schema version this library writes. Documents with a higher version are refused.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>The collection's name.</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// The schema version the document was written with (<see cref="CurrentSchemaVersion"/> by default). <c>up</c> won't
    /// apply collection definitions while any document has a higher one.
    /// </summary>
    public int V { get; set; } = CurrentSchemaVersion;

    /// <summary>Kind of source: <c>csharp</c> for a definition class, <c>js</c> for one declared in a script.</summary>
    public string Source { get; set; } = "";

    /// <summary>Where the definition came from: the definition class's full name, or a script's file relative to the scripts folder.</summary>
    public string Origin { get; set; } = "";

    /// <summary>A hash of the declaration that was last applied.</summary>
    public string Declaration { get; set; } = "";

    /// <summary>
    /// The declaration that one replaced. A run that brings it back soon after (e.g. an instance of the previous build
    /// starting during a rolling deploy) is skipped unless it's run with <c>--allow-superseded</c>.
    /// </summary>
    public string? PreviousDeclaration { get; set; }

    /// <summary>When <see cref="Declaration"/> was first applied, which later runs that only fix drift don't change.</summary>
    public DateTime? ReplacedAt { get; set; }

    /// <summary>When a run last changed something or applied a new declaration.</summary>
    public DateTime ReconciledAt { get; set; }

    /// <summary>
    /// How long the last run that changed the collection took to change it, in milliseconds. Null if no run has changed it,
    /// only recorded its declaration.
    /// </summary>
    public long? DurationMs { get; set; }

    /// <summary>The id of the run that last changed the collection or applied a new declaration.</summary>
    public string RunId { get; set; } = "";

    /// <summary>The machine, user and versions of the run that last changed the collection or applied a new declaration.</summary>
    public Provenance AppliedBy { get; set; } = new();

    /// <summary>Undeclared indexes this tool hid (with <c>prune: hide</c>), and when.</summary>
    public IReadOnlyDictionary<string, DateTime> Hidden { get; set; } = new Dictionary<string, DateTime>(StringComparer.Ordinal);

    /// <summary>What the last run that changed something recorded.</summary>
    public MigrationOutputInfo? Output { get; set; }
}

/// <summary>Persistence for state, history and the lock.</summary>
public interface IMigrationStore
{
    /// <summary>
    /// Creates what the store needs before it's written to, such as its collections and their indexes, so they exist before a
    /// transaction writes to them. Called before <c>up</c>, <c>down</c>, <c>mark</c> and <c>baseline</c>; safe to call more
    /// than once.
    /// </summary>
    Task InitializeAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reads every migration's state document. The recorded operations in <see cref="StoredMigrationState.Output"/> are left
    /// out unless <paramref name="includeOperations"/> is true, since they can be large.
    /// </summary>
    Task<IReadOnlyList<StoredMigrationState>> GetStatesAsync(CancellationToken cancellationToken, bool includeOperations = false);

    /// <summary>Reads every collection state document: one for each collection whose definition <c>up</c> has applied.</summary>
    Task<IReadOnlyList<StoredCollectionState>> GetCollectionStatesAsync(CancellationToken cancellationToken);

    /// <summary>Inserts or replaces a collection state document.</summary>
    Task SaveCollectionStateAsync(StoredCollectionState state, CancellationToken cancellationToken);

    /// <summary>Inserts or replaces a state document. When <paramref name="scope"/> is transactional the write is part of it.</summary>
    /// <remarks>
    /// An <c>applying</c> state, and any state written in a transaction, is only inserted: if the migration already has a
    /// state document, another run got there first and the write fails.
    /// </remarks>
    Task SaveStateAsync(StoredMigrationState state, IExecutionScope? scope, CancellationToken cancellationToken);

    /// <summary>Checks the lease and writes to the ownership fence within the transaction to prevent a stale owner from committing.</summary>
    /// <returns>False if <paramref name="runId"/> no longer holds an unexpired lock, so the transaction mustn't commit.</returns>
    /// <exception cref="ArgumentException"><paramref name="scope"/> isn't transactional.</exception>
    Task<bool> FenceLockAsync(string runId, IExecutionScope scope, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes a migration's state document, which makes it pending again; does nothing if there isn't one. When
    /// <paramref name="scope"/> is transactional the delete is part of it.
    /// </summary>
    Task DeleteStateAsync(string id, IExecutionScope? scope, CancellationToken cancellationToken);

    /// <summary>Adds an entry to the append-only history. When <paramref name="scope"/> is transactional the write is part of it.</summary>
    Task AppendHistoryAsync(HistoryRecord record, IExecutionScope? scope, CancellationToken cancellationToken);

    /// <summary>
    /// The most recent <paramref name="limit"/> history entries, oldest first, for the migration or collection named by
    /// <paramref name="migrationId"/>, or for everything when it's null. A <paramref name="limit"/> of <c>0</c> means no limit.
    /// </summary>
    Task<IReadOnlyList<HistoryRecord>> GetHistoryAsync(string? migrationId, int limit, CancellationToken cancellationToken);

    /// <summary>The distinct migration ids in the history that start with <paramref name="prefix"/>.</summary>
    Task<IReadOnlyList<string>> GetHistoryIdsAsync(string prefix, CancellationToken cancellationToken);

    // Lock expiry is decided by the store's (database server's) clock, so runs on machines whose clocks disagree still
    // agree on whether a lock has expired.

    /// <summary>
    /// Takes the lock for <paramref name="ttl"/> if nobody holds it or the holder's lock has expired.
    /// Returns the lock as stored, or null if another run holds it.
    /// </summary>
    Task<LockInfo?> TryAcquireLockAsync(string runId, string? host, TimeSpan ttl, CancellationToken cancellationToken);

    /// <summary>Extends the lock to <paramref name="ttl"/> from now; returns false if <paramref name="runId"/> no longer holds it.</summary>
    Task<bool> RenewLockAsync(string runId, TimeSpan ttl, CancellationToken cancellationToken);

    /// <summary>Releases the lock if <paramref name="runId"/> still holds it; otherwise leaves it as it is.</summary>
    Task ReleaseLockAsync(string runId, CancellationToken cancellationToken);

    /// <summary>The current lock, with <see cref="LockInfo.Expired"/> set.</summary>
    Task<LockInfo?> GetLockAsync(CancellationToken cancellationToken);

    /// <summary>Deletes the lock. With <paramref name="onlyIfExpired"/> only deletes it if it has expired.</summary>
    Task<bool> DeleteLockAsync(bool onlyIfExpired, CancellationToken cancellationToken);
}

/// <summary>An open unit of work, optionally transactional.</summary>
public interface IExecutionScope : IAsyncDisposable
{
    /// <summary>
    /// Whether the scope is a transaction, so the migration's changes and the state and history written with the scope
    /// commit or roll back together. When false, each write takes effect as it's made.
    /// </summary>
    bool Transactional { get; }

    /// <summary>
    /// Commits the transaction, or does nothing for a scope that isn't transactional. Disposing a transactional scope
    /// without committing it rolls the transaction back.
    /// </summary>
    Task CommitAsync(CancellationToken cancellationToken);
}

/// <summary>How an exception thrown while running or committing a transaction should be handled.</summary>
public enum TransactionErrorKind
{
    /// <summary>Not retryable.</summary>
    None,

    /// <summary>The whole transaction can be retried (MongoDB's <c>TransientTransactionError</c> label).</summary>
    Transient,

    /// <summary>The commit outcome is unknown; the commit can be retried (<c>UnknownTransactionCommitResult</c> label).</summary>
    UnknownCommitResult,
}

/// <summary>Runs migration code against the database.</summary>
public interface IMigrationExecutor
{
    /// <summary>
    /// Whether the deployment supports transactions (a replica set or sharded cluster). Without them, a migration whose
    /// <see cref="TransactionMode"/> is <c>Auto</c> runs outside a transaction and one whose mode is <c>Always</c> fails.
    /// </summary>
    Task<bool> SupportsTransactionsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Opens the scope one migration runs in, with its state and history writes: a transaction when
    /// <paramref name="transactional"/> is true, otherwise a scope whose writes take effect as they're made. A transaction is
    /// only asked for when <see cref="SupportsTransactionsAsync"/> returned true.
    /// </summary>
    Task<IExecutionScope> BeginAsync(bool transactional, CancellationToken cancellationToken);

    /// <summary>
    /// Runs the migration and returns what it recorded (null if nothing). If it fails, throws a
    /// <see cref="MigrationExecutionException"/> carrying what it recorded before failing.
    /// </summary>
    Task<MigrationOutputInfo?> ExecuteAsync(IExecutionScope scope, MigrationDescriptor migration, MigrationRunInfo run, OutputOptions options, CancellationToken cancellationToken);

    /// <summary>
    /// Whether an exception thrown while running or committing a transaction can be retried: the whole transaction, just the
    /// commit, or (<see cref="TransactionErrorKind.None"/>) not at all. Migrations may wrap the database's exception in their
    /// own, so inner exceptions count too.
    /// </summary>
    TransactionErrorKind ClassifyTransactionError(Exception exception);

    /// <summary>
    /// Discards any server state the executor has cached (such as a shared <c>listCollections</c> read), so the next read
    /// reflects the database as it is now. The engine calls this at the start of each command and again after acquiring the
    /// apply lock, so a listing cached by an earlier pass can't hide collections or views another client created or dropped in
    /// the meantime.
    /// </summary>
    void RefreshCollectionCache() { }

    /// <summary>Works out what bringing a collection in line with its definition would change, without changing anything.</summary>
    Task<CollectionPlan> PlanCollectionAsync(CollectionDescriptor collection, CollectionPolicy policy, CancellationToken cancellationToken);

    /// <summary>
    /// Plans again and applies the plan, unless it's blocked or invalid (then <see cref="CollectionApplyResult.Applied"/> is
    /// false and nothing changes). If a change fails, throws a <see cref="MigrationExecutionException"/> carrying what was
    /// recorded before it failed.
    /// </summary>
    Task<CollectionApplyResult> ApplyCollectionAsync(CollectionDescriptor collection, CollectionPolicy policy, MigrationRunInfo run, OutputOptions options, TimeProvider timeProvider, CancellationToken cancellationToken);

    /// <summary>
    /// Lists the collections and views in the database that aren't declared and what <see cref="UndeclaredPolicy.Prune"/>
    /// would do with each, without changing anything.
    /// </summary>
    Task<CollectionPlan> PlanUndeclaredAsync(UndeclaredPolicy policy, CancellationToken cancellationToken) =>
        Task.FromResult(new CollectionPlan());

    /// <summary>
    /// Plans again and drops what the plan drops: views, and collections that are still empty. Each namespace's definition and
    /// indexes are captured before it's dropped, and <paramref name="onDropped"/> is awaited for each outcome as it happens, so
    /// a drop that's cancelled part-way through the batch can't erase the record of the drops that already succeeded. A drop
    /// that fails is reported with its error; the rest still run.
    /// </summary>
    Task<UndeclaredApplyResult> ApplyUndeclaredAsync(UndeclaredPolicy policy, MigrationRunInfo run, OutputOptions options, Func<UndeclaredDrop, Task> onDropped, CancellationToken cancellationToken) =>
        Task.FromResult(new UndeclaredApplyResult { Plan = new CollectionPlan() });
}

/// <summary>What happens to collections and views in the database that no definition declares.</summary>
public sealed class UndeclaredPolicy
{
    /// <summary><c>off</c>, <c>report</c> or <c>drop</c>.</summary>
    public string Prune { get; init; } = "off";

    /// <summary>Name patterns (<c>*</c> matches anything) that are never reported or dropped.</summary>
    public IReadOnlyList<string> Ignore { get; init; } = [];

    /// <summary>The declared collections and views, and the sources declared views read from.</summary>
    public IReadOnlySet<string> Declared { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// The declared collection and view definitions, so a view's full dependency chain (its <c>viewOn</c> and the namespaces
    /// its pipeline reads from) can be protected from pruning, not just its immediate <c>viewOn</c>.
    /// </summary>
    public IReadOnlyList<CollectionDescriptor> Declarations { get; init; } = [];
}

/// <summary>What <see cref="IMigrationExecutor.ApplyUndeclaredAsync"/> did.</summary>
public sealed class UndeclaredApplyResult
{
    /// <summary>The plan as it was applied: <c>drop-collection</c> and <c>drop-view</c> for what was dropped, <c>keep</c> for the rest.</summary>
    public required CollectionPlan Plan { get; init; }

    /// <summary>Each collection or view dropped, or that failed to drop.</summary>
    public List<UndeclaredDrop> Drops { get; init; } = [];
}

/// <summary>One undeclared collection or view that was dropped (or failed to be).</summary>
public sealed class UndeclaredDrop
{
    /// <summary>The collection's or view's name.</summary>
    public required string Name { get; init; }

    /// <summary>The planned change: <c>drop-collection</c> or <c>drop-view</c> (see <see cref="IndexActions"/>).</summary>
    public required IndexChangeInfo Change { get; init; }

    /// <summary>How long the drop took, in milliseconds, including reading what it removed.</summary>
    public long DurationMs { get; init; }

    /// <summary>The <c>drop</c>, with the <c>listCollections</c> entry and indexes it removed.</summary>
    public MigrationOutputInfo? Output { get; init; }

    /// <summary>Why the drop failed (the exception's message), or null when it succeeded.</summary>
    public string? Error { get; init; }
}

/// <summary>The settings a collection plan is worked out with.</summary>
public sealed class CollectionPolicy
{
    /// <summary><c>report</c>, <c>hide</c> or <c>drop</c>, unless the definition sets its own.</summary>
    public string Prune { get; init; } = "report";

    /// <summary><c>report</c> or <c>drop</c>: what happens to search indexes the definition doesn't declare, unless it sets its own.</summary>
    public string SearchPrune { get; init; } = "report";

    /// <summary>
    /// Wait for created, updated or still-building declared search indexes to become queryable, and dropped ones to be gone,
    /// before the plan is counted as applied.
    /// </summary>
    public bool SearchWaitForReady { get; init; }

    /// <summary>When waiting for search indexes, how long before giving up.</summary>
    public TimeSpan SearchWaitTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary><c>allow</c> or <c>fail</c>. A definition can make it stricter, not looser.</summary>
    public string OnRebuild { get; init; } = "allow";

    /// <summary>With <c>prune: hide</c>, how long an undeclared index stays hidden before it's dropped (7 days by default).</summary>
    public TimeSpan DropHiddenAfter { get; init; } = TimeSpan.FromDays(7);

    /// <summary>Index names that may be rebuilt even when <see cref="OnRebuild"/> is <c>fail</c>.</summary>
    public IReadOnlySet<string> AllowRebuild { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Change the collection even though none of its existing indexes match the declared ones.</summary>
    public bool AllowUnmatched { get; init; }

    /// <summary><c>fail</c> or <c>allow</c>: whether the collection may be converted to capped. A definition can make it stricter.</summary>
    public string OnConvertToCapped { get; init; } = "fail";

    /// <summary>Convert the collection to capped even when <see cref="OnConvertToCapped"/> is <c>fail</c>.</summary>
    public bool AllowConvertToCapped { get; init; }

    /// <summary><c>fail</c> or <c>skip</c>: what happens to an option MongoDB can't change in place, unless the definition sets its own.</summary>
    public string OnUnchangeable { get; init; } = "fail";

    /// <summary>Skip options MongoDB can't change in place, whatever the definition and config say.</summary>
    public bool SkipUnchangeable { get; init; }

    /// <summary><c>report</c> or <c>remove</c>: what happens to a validator on the server that isn't declared.</summary>
    public string ValidatorPrune { get; init; } = "report";

    /// <summary><c>warn</c> or <c>fail</c>: what happens when existing documents fail a new or changed validator.</summary>
    public string OnInvalidDocuments { get; init; } = "warn";

    /// <summary>Count existing documents that fail a new or changed validator.</summary>
    public bool CountInvalidDocuments { get; init; } = true;

    /// <summary>Change the validator even though existing documents fail it and <see cref="OnInvalidDocuments"/> is <c>fail</c>.</summary>
    public bool AllowInvalidDocuments { get; init; }

    /// <summary>Undeclared indexes this tool hid earlier, and when.</summary>
    public IReadOnlyDictionary<string, DateTime> Hidden { get; init; } = new Dictionary<string, DateTime>(StringComparer.Ordinal);

    /// <summary>
    /// The current time (UTC). An index the plan hides is recorded as hidden at this time, and one hidden earlier is dropped
    /// once <see cref="DropHiddenAfter"/> has passed since then. It has no default: unset, it's <see cref="DateTime.MinValue"/>.
    /// </summary>
    public DateTime Now { get; init; }
}

/// <summary>What bringing a collection in line with its definition would change.</summary>
public sealed class CollectionPlan
{
    /// <summary>A hash of what the definition declares (empty when <see cref="Invalid"/>).</summary>
    public string Declaration { get; init; } = "";

    /// <summary>The changes in the order they'd be made, plus <c>keep</c> entries for undeclared indexes left alone.</summary>
    public List<IndexChangeInfo> Changes { get; init; } = [];

    /// <summary>Why the plan can't be applied: an invalid definition, a blocked rebuild, or no existing index matching.</summary>
    public List<string> Problems { get; init; } = [];

    /// <summary>
    /// The subset of <see cref="Problems"/> that no migration can fix (e.g. the server is too old for a declared option).
    /// These stay errors even when migrations are pending, rather than being reported as drift a migration might repair.
    /// </summary>
    public List<string> CapabilityProblems { get; init; } = [];

    /// <summary>True when the definition itself couldn't be rendered or is inconsistent.</summary>
    public bool Invalid { get; init; }

    /// <summary>The indexes on the server and how each relates to the definition.</summary>
    public List<IndexInfo> Indexes { get; init; } = [];

    /// <summary>The collection's options on the server, as <c>listCollections</c> reports them, for <c>show</c>.</summary>
    public System.Text.Json.JsonElement? Options { get; init; }

    /// <summary>The undeclared indexes this tool will have hidden once the plan is applied, and when each was hidden.</summary>
    public Dictionary<string, DateTime> Hidden { get; init; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Indexes that need nothing changed but that applying still waits for, e.g. a search index that's still building when
    /// <see cref="CollectionPolicy.SearchWaitForReady"/> is on. Applying isn't skipped while there are any.
    /// </summary>
    public List<string> Pending { get; init; } = [];

    /// <summary>True when applying the plan would change something: it has a change other than <c>keep</c> or <c>skip</c>.</summary>
    public bool HasChanges => Changes.Any(c => c.Action is not (IndexActions.Keep or IndexActions.Skip));
}

/// <summary>What <see cref="IMigrationExecutor.ApplyCollectionAsync"/> did.</summary>
public sealed class CollectionApplyResult
{
    /// <summary>The plan that was applied, or that blocked applying.</summary>
    public required CollectionPlan Plan { get; init; }

    /// <summary>
    /// True when the plan was applied. False when it was invalid or blocked; then nothing changed and
    /// <see cref="CollectionPlan.Problems"/> says why.
    /// </summary>
    public bool Applied { get; init; }

    /// <summary>What the changes recorded (null if nothing ran).</summary>
    public MigrationOutputInfo? Output { get; init; }
}

/// <summary>How a migration's results are recorded.</summary>
/// <param name="CaptureStatements">Record the statements run through <c>context.Track(...)</c>.</param>
/// <param name="MaxResultsBytes">The largest the named results may be, in BSON bytes.</param>
public sealed record OutputOptions(bool CaptureStatements, int MaxResultsBytes);

/// <summary>A migration failed; <see cref="Output"/> is what it recorded before failing.</summary>
public sealed class MigrationExecutionException : Exception
{
    /// <summary>Creates the exception with a default message and no <see cref="Output"/>.</summary>
    public MigrationExecutionException()
    {
    }

    /// <summary>Creates the exception with a message and no <see cref="Output"/>.</summary>
    public MigrationExecutionException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message, the error that caused it and no <see cref="Output"/>.</summary>
    public MigrationExecutionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Wraps the migration's exception, keeping its message.</summary>
    public MigrationExecutionException(MigrationOutputInfo? output, Exception innerException)
        : base(innerException.Message, innerException)
    {
        Output = output;
    }

    /// <summary>What the migration recorded before it failed, if anything.</summary>
    public MigrationOutputInfo? Output { get; }
}

internal interface IMigrationEventSink
{
    void OnEvent(RunnerEvent runnerEvent);
}

internal sealed class EngineOptions
{
    public string? InvalidPolicyMessage()
    {
        var errors = new List<string>();
        if (IndexesOnRebuild is not (IndexRebuild.Allow or IndexRebuild.Fail))
        {
            errors.Add("indexes.onRebuild must be allow or fail.");
        }

        if (ValidatorsOnInvalidDocuments is not (InvalidDocuments.Warn or InvalidDocuments.Fail))
        {
            errors.Add("validators.onInvalidDocuments must be warn or fail.");
        }

        return errors.Count == 0 ? null : "Invalid migration configuration: " + string.Join(" ", errors);
    }

    public TimeSpan LockTtl { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan LockWaitTimeout { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan LockPollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary><c>fail</c>, <c>warn</c> or <c>ignore</c>.</summary>
    public string OnChecksumMismatch { get; set; } = "fail";

    /// <summary><c>auto</c>, <c>always</c> or <c>never</c>.</summary>
    public string Transaction { get; set; } = "auto";

    public bool AllowOutOfOrder { get; set; }

    /// <summary>How long a transactional migration keeps retrying transient transaction errors (the driver's default is 120s).</summary>
    public TimeSpan TransactionRetryTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>Delay before the first retry; doubles on each attempt up to 5 seconds.</summary>
    public TimeSpan TransactionRetryDelay { get; set; } = TimeSpan.FromMilliseconds(100);

    public string? Environment { get; set; }

    /// <summary>Record the statements run through <c>context.Track(...)</c> (can be turned off per run).</summary>
    public bool CaptureStatements { get; set; } = true;

    /// <summary>The largest a migration's named results may be, in BSON bytes.</summary>
    public int ResultsMaxBytes { get; set; } = 64 * 1024;

    /// <summary><c>report</c>, <c>hide</c> or <c>drop</c>: what happens to indexes a collection definition doesn't declare.</summary>
    public string IndexesPrune { get; set; } = "report";

    /// <summary><c>report</c> or <c>drop</c>: what happens to Atlas search indexes a collection definition doesn't declare.</summary>
    public string SearchIndexesPrune { get; set; } = "report";

    /// <summary>
    /// Wait for created, updated or still-building declared search indexes to become queryable, and dropped ones to be gone,
    /// before a run is counted as applied.
    /// </summary>
    public bool SearchIndexesWaitForReady { get; set; }

    /// <summary>When waiting for search indexes, how long before giving up.</summary>
    public TimeSpan SearchIndexesWaitTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary><c>allow</c> or <c>fail</c>: whether an index may be dropped and created again.</summary>
    public IndexRebuild IndexesOnRebuild { get; set; } = IndexRebuild.Allow;

    /// <summary>With <c>prune: hide</c>, how long an undeclared index stays hidden before it's dropped.</summary>
    public TimeSpan IndexesDropHiddenAfter { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How long after a collection definition is replaced a run that brings back the previous one is skipped as an older
    /// build (e.g. during a rolling deploy). <see cref="TimeSpan.Zero"/> turns the check off.
    /// </summary>
    public TimeSpan IndexesSupersededWindow { get; set; } = TimeSpan.FromHours(1);

    /// <summary><c>fail</c> or <c>allow</c>: whether an existing collection may be converted to capped.</summary>
    public string CollectionsOnConvertToCapped { get; set; } = "fail";

    /// <summary><c>fail</c> or <c>skip</c>: what happens to an option MongoDB can't change on an existing collection.</summary>
    public string CollectionsOnUnchangeable { get; set; } = "fail";

    /// <summary><c>report</c> or <c>remove</c>: what happens to a validator on the server that isn't declared.</summary>
    public string ValidatorsPrune { get; set; } = "report";

    /// <summary><c>warn</c> or <c>fail</c>: what happens when existing documents fail a new or changed validator.</summary>
    public InvalidDocuments ValidatorsOnInvalidDocuments { get; set; } = InvalidDocuments.Warn;

    /// <summary>Count existing documents that fail a new or changed validator before it's applied.</summary>
    public bool ValidatorsCountInvalidDocuments { get; set; } = true;

    /// <summary><c>off</c>, <c>report</c> or <c>drop</c>: what happens to collections and views no definition declares (<c>collections.prune</c>).</summary>
    public string CollectionsPrune { get; set; } = "off";

    /// <summary>Name patterns (<c>*</c> matches anything) <see cref="CollectionsPrune"/> leaves alone (<c>collections.ignore</c>).</summary>
    public List<string> CollectionsIgnore { get; set; } = [];

    public Provenance Provenance { get; set; } = new();
}
