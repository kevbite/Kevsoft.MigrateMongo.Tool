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
    public string Host { get; set; } = "";

    public string User { get; set; } = "";

    public string? Tool { get; set; }

    public string Library { get; set; } = "";

    public string Driver { get; set; } = "";

    public string Runtime { get; set; } = "";
}

/// <summary>A document in the state collection (one per migration that isn't pending).</summary>
public sealed class StoredMigrationState
{
    /// <summary>The schema version this library writes. Documents with a higher version are refused.</summary>
    public const int CurrentSchemaVersion = 1;

    public string Id { get; set; } = "";

    public int V { get; set; } = CurrentSchemaVersion;

    public string Name { get; set; } = "";

    public string Source { get; set; } = "";

    public string Origin { get; set; } = "";

    public string Checksum { get; set; } = "";

    public string State { get; set; } = "";

    /// <summary>Direction of the last operation (<c>up</c> or <c>down</c>).</summary>
    public string Direction { get; set; } = "up";

    public int Batch { get; set; }

    public bool Transactional { get; set; }

    public DateTime? AppliedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public long? DurationMs { get; set; }

    public string RunId { get; set; } = "";

    public string? Error { get; set; }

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

    public int V { get; set; } = CurrentSchemaVersion;

    public string Source { get; set; } = "";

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

    public long? DurationMs { get; set; }

    public string RunId { get; set; } = "";

    public Provenance AppliedBy { get; set; } = new();

    /// <summary>Undeclared indexes this tool hid (with <c>prune: hide</c>), and when.</summary>
    public IReadOnlyDictionary<string, DateTime> Hidden { get; set; } = new Dictionary<string, DateTime>(StringComparer.Ordinal);

    /// <summary>What the last run that changed something recorded.</summary>
    public MigrationOutputInfo? Output { get; set; }
}

/// <summary>Persistence for state, history and the lock.</summary>
public interface IMigrationStore
{
    Task InitializeAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<StoredMigrationState>> GetStatesAsync(CancellationToken cancellationToken, bool includeOperations = false);

    Task<IReadOnlyList<StoredCollectionState>> GetCollectionStatesAsync(CancellationToken cancellationToken);

    /// <summary>Inserts or replaces a collection state document.</summary>
    Task SaveCollectionStateAsync(StoredCollectionState state, CancellationToken cancellationToken);

    /// <summary>Inserts or replaces a state document. When <paramref name="scope"/> is transactional the write is part of it.</summary>
    Task SaveStateAsync(StoredMigrationState state, IExecutionScope? scope, CancellationToken cancellationToken);

    /// <summary>Checks the lease and writes to the ownership fence within the transaction to prevent a stale owner from committing.</summary>
    Task<bool> FenceLockAsync(string runId, IExecutionScope scope, CancellationToken cancellationToken);

    Task DeleteStateAsync(string id, IExecutionScope? scope, CancellationToken cancellationToken);

    Task AppendHistoryAsync(HistoryRecord record, IExecutionScope? scope, CancellationToken cancellationToken);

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

    Task ReleaseLockAsync(string runId, CancellationToken cancellationToken);

    /// <summary>The current lock, with <see cref="LockInfo.Expired"/> set.</summary>
    Task<LockInfo?> GetLockAsync(CancellationToken cancellationToken);

    /// <summary>Deletes the lock. With <paramref name="onlyIfExpired"/> only deletes it if it has expired.</summary>
    Task<bool> DeleteLockAsync(bool onlyIfExpired, CancellationToken cancellationToken);
}

/// <summary>An open unit of work, optionally transactional.</summary>
public interface IExecutionScope : IAsyncDisposable
{
    bool Transactional { get; }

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
    Task<bool> SupportsTransactionsAsync(CancellationToken cancellationToken);

    Task<IExecutionScope> BeginAsync(bool transactional, CancellationToken cancellationToken);

    /// <summary>
    /// Runs the migration and returns what it recorded (null if nothing). If it fails, throws a
    /// <see cref="MigrationExecutionException"/> carrying what it recorded before failing.
    /// </summary>
    Task<MigrationOutputInfo?> ExecuteAsync(IExecutionScope scope, MigrationDescriptor migration, MigrationRunInfo run, OutputOptions options, CancellationToken cancellationToken);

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
    public required string Name { get; init; }

    public required IndexChangeInfo Change { get; init; }

    public long DurationMs { get; init; }

    /// <summary>The <c>drop</c>, with the <c>listCollections</c> entry and indexes it removed.</summary>
    public MigrationOutputInfo? Output { get; init; }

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

    public bool HasChanges => Changes.Any(c => c.Action is not (IndexActions.Keep or IndexActions.Skip));
}

public sealed class CollectionApplyResult
{
    /// <summary>The plan that was applied, or that blocked applying.</summary>
    public required CollectionPlan Plan { get; init; }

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
    public MigrationExecutionException()
    {
    }

    public MigrationExecutionException(string message)
        : base(message)
    {
    }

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
