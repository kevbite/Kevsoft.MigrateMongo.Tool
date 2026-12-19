using System.Text.Json;
using System.Text.Json.Serialization;
using Kevsoft.MigrateMongo.Config;

namespace Kevsoft.MigrateMongo.Protocol;

internal static class ExitCodes
{
    public const int Success = 0;
    public const int Failure = 1;
    public const int PendingMigrations = 2;
    public const int LockTimeout = 3;
    public const int ValidationFailed = 4;
    public const int ProtocolMismatch = 5;
    public const int BuildFailed = 6;
}

internal static class ProtocolVersions
{
    public const int Current = 2;

    /// <summary>1: the original protocol. 2: the config may set <c>scripts</c>, which only the migrate-mongo tool, as its own runner, loads; C# runners refuse it.</summary>
    public static readonly int[] Supported = [1, 2];

    public const string HandshakeArgument = "--mm-handshake";
    public const string ProtocolArgument = "--mm-protocol";
}

/// <summary>Printed (as one JSON line) by <c>runner --mm-handshake</c>.</summary>
internal sealed class HandshakeInfo
{
    public int[] Protocol { get; set; } = [];

    public string Library { get; set; } = "";

    public string Driver { get; set; } = "";

    public string Runtime { get; set; } = "";
}

/// <summary>Sent by the tool as the first line of the runner's stdin.</summary>
internal sealed class RunnerRequest
{
    public int Protocol { get; set; } = ProtocolVersions.Current;

    public string Command { get; set; } = "";

    public CommandArguments Arguments { get; set; } = new();

    public ResolvedConfig Config { get; set; } = new();

    public string? Tool { get; set; }
}

/// <summary>Control messages sent by the tool on stdin after the request.</summary>
internal sealed class RunnerControl
{
    public string Type { get; set; } = "";
}

/// <summary>
/// The options of the command a runner is asked to run, as the command line or <c>IMongoMigrationRunner</c> set them.
/// Each command reads only the ones that apply to it; the rest keep their defaults.
/// </summary>
public sealed class CommandArguments
{
    /// <summary>
    /// For <c>up</c>: the last migration id to apply. For <c>down</c>: roll back every migration after this id, not the id
    /// itself. For <c>baseline</c>: record every migration up to and including this id as applied. Null means no limit
    /// (<c>up</c>) or that <see cref="Count"/> or <see cref="Batch"/> decides (<c>down</c>).
    /// </summary>
    public string? To { get; set; }

    /// <summary>For <c>down</c>: how many of the most recently applied migrations to roll back. Null means one.</summary>
    public int? Count { get; set; }

    /// <summary>For <c>down</c>: roll back every migration in the most recent batch.</summary>
    public bool Batch { get; set; }

    /// <summary>
    /// For <c>mark</c>: the migration id. For <c>show</c>: a migration id, a unique prefix of one, or a collection
    /// definition's name. For <c>history</c>: only this migration's (or collection's) entries; null for all of them.
    /// </summary>
    public string? Id { get; set; }

    /// <summary>For <c>mark</c>: true for <c>--applied</c>, false for <c>--unapplied</c>.</summary>
    public bool? Applied { get; set; }

    /// <summary>For <c>unlock</c>: remove the lock even if it hasn't expired. Without it, only an expired lock is removed.</summary>
    public bool Force { get; set; }

    /// <summary>For <c>status</c>: exit with code 2 when there are pending migrations or collection changes.</summary>
    public bool Check { get; set; }

    /// <summary>
    /// For <c>history</c>: the most entries to return (null means 50; it must be at least 1). For <c>show</c>: how many
    /// history entries to include (null means 10; 0 means none).
    /// </summary>
    public int? Limit { get; set; }

    /// <summary>For <c>up</c> and <c>down</c>: report what would run without changing anything.</summary>
    public bool DryRun { get; set; }

    /// <summary>For <c>up</c> and <c>down</c>: don't record the statements run through <c>context.Track(...)</c>.</summary>
    public bool NoCaptureStatements { get; set; }

    /// <summary>For <c>show</c>: leave the recorded statements out.</summary>
    public bool NoStatements { get; set; }

    /// <summary>For <c>up</c> and <c>plan</c>: <c>migrations</c> or <c>collections</c> to do only that part (default both).</summary>
    public string? Only { get; set; }

    /// <summary>For <c>up</c> and <c>plan</c>: indexes (<c>collection.index</c>) that may be rebuilt even when <c>onRebuild</c> is <c>fail</c>.</summary>
    public IReadOnlyList<string>? AllowRebuild { get; set; }

    /// <summary>For <c>up</c> and <c>plan</c>: collections that may change even though none of their existing indexes match the declared ones.</summary>
    public IReadOnlyList<string>? AllowUnmatched { get; set; }

    /// <summary>For <c>up</c> and <c>plan</c>: collections that may be converted to capped even when <c>collections.onConvertToCapped</c> is <c>fail</c>.</summary>
    public IReadOnlyList<string>? AllowConvertToCapped { get; set; }

    /// <summary>For <c>up</c> and <c>plan</c>: collections whose options MongoDB can't change in place are left as they are instead of failing.</summary>
    public IReadOnlyList<string>? SkipUnchangeable { get; set; }

    /// <summary>For <c>up</c> and <c>plan</c>: collections whose validator may change even though existing documents fail it.</summary>
    public IReadOnlyList<string>? AllowInvalidDocuments { get; set; }

    /// <summary>For <c>up</c> and <c>plan</c>: apply collection definitions that a newer run has already replaced.</summary>
    public bool AllowSuperseded { get; set; }
}

internal static class OnlyScopes
{
    public const string Migrations = "migrations";
    public const string Collections = "collections";
}

internal static class EventTypes
{
    public const string Log = "log";
    public const string LockWaiting = "lockWaiting";
    public const string LockAcquired = "lockAcquired";
    public const string MigrationStarted = "migrationStarted";
    public const string MigrationCompleted = "migrationCompleted";
    public const string MigrationFailed = "migrationFailed";
    public const string CollectionStarted = "collectionStarted";
    public const string CollectionCompleted = "collectionCompleted";
    public const string CollectionFailed = "collectionFailed";
    public const string CollectionSkipped = "collectionSkipped";
    public const string Result = "result";
}

/// <summary>One NDJSON line written by the runner.</summary>
internal sealed class RunnerEvent
{
    public string Type { get; set; } = "";

    public string? Level { get; set; }

    public string? Message { get; set; }

    public string? MigrationId { get; set; }

    public string? Name { get; set; }

    public string? Direction { get; set; }

    public long? DurationMs { get; set; }

    public bool? Transactional { get; set; }

    public string? Error { get; set; }

    /// <summary>For <c>migrationFailed</c>: the full exception (types, messages and stack traces) behind <see cref="Error"/>.</summary>
    public string? Details { get; set; }

    /// <summary>For <c>migrationFailed</c> in-process (e.g. Hosting's logging): the exception itself. Never serialised.</summary>
    [JsonIgnore]
    public Exception? Exception { get; set; }

    /// <summary>On <c>migrationCompleted</c> and <c>migrationFailed</c>: what the migration recorded.</summary>
    public MigrationOutputInfo? Output { get; set; }

    /// <summary>On the <c>collection*</c> events: the collection.</summary>
    public string? Collection { get; set; }

    /// <summary>On <c>collectionCompleted</c>: the changes that were made.</summary>
    public IReadOnlyList<IndexChangeInfo>? Changes { get; set; }

    public CommandResult? Result { get; set; }
}

/// <summary>
/// The outcome of one command: the last event a runner writes, and what <c>IMongoMigrationRunner</c> returns. Only the
/// members that apply to the command are set; the others are null.
/// </summary>
public sealed class CommandResult
{
    /// <summary>
    /// The process exit code: 0 success, 1 failure, 2 pending work (<c>plan</c>, <c>status --check</c>), 3 the lock
    /// wasn't acquired in time, 4 validation failed, 5 the tool and runner share no protocol version, 6 the build failed.
    /// </summary>
    public int ExitCode { get; set; }

    /// <summary>A one-line summary for people, such as <c>Applied 3 migration(s).</c> or why the command failed.</summary>
    public string? Message { get; set; }

    /// <summary>
    /// For <c>up</c>, <c>baseline</c> and <c>mark --applied</c>: the batch the migrations were recorded under. For
    /// <c>plan</c> and <c>up --dry-run</c>: the batch <c>up</c> would use. Null when there's nothing to apply.
    /// </summary>
    public int? Batch { get; set; }

    /// <summary>For <c>status</c>: every migration in the code or in the database, ordered by id.</summary>
    public IReadOnlyList<MigrationStatusInfo>? Migrations { get; set; }

    /// <summary>For <c>plan</c> and the dry runs of <c>up</c> and <c>down</c>: the migrations that would run, in order.</summary>
    public IReadOnlyList<PlannedMigration>? Plan { get; set; }

    /// <summary>
    /// For <c>up</c>: the ids of the migrations applied, in order, including when a later one failed. For <c>baseline</c>:
    /// the ids recorded as applied.
    /// </summary>
    public IReadOnlyList<string>? Applied { get; set; }

    /// <summary>For <c>down</c>: the ids of the migrations rolled back, newest first.</summary>
    public IReadOnlyList<string>? RolledBack { get; set; }

    /// <summary>
    /// For <c>status</c>, <c>validate</c>, <c>plan</c> and <c>up</c>: the problems found, such as changed checksums,
    /// migrations missing from the code, blocked collection definitions or a lock another run holds.
    /// </summary>
    public IReadOnlyList<ValidationIssue>? Issues { get; set; }

    /// <summary>For <c>history</c>: the most recent entries, up to the limit, oldest first.</summary>
    public IReadOnlyList<HistoryRecord>? History { get; set; }

    /// <summary>
    /// For <c>unlock</c>: the lock that was found. For <c>plan</c> and the dry runs of <c>up</c> and <c>down</c>: the lock
    /// another run holds, if any.
    /// </summary>
    public LockInfo? Lock { get; set; }

    /// <summary>The <c>show</c> command's result.</summary>
    public ShowResult? Show { get; set; }

    /// <summary>For <c>status</c>, <c>plan</c> and <c>up --dry-run</c>: each collection definition and what it would change.</summary>
    public IReadOnlyList<CollectionInfo>? Collections { get; set; }

    /// <summary>For <c>up</c>: the collections whose indexes were changed.</summary>
    public IReadOnlyList<string>? Reconciled { get; set; }

    /// <summary>The <c>show</c> command's result for a collection.</summary>
    public CollectionInfo? ShowCollection { get; set; }
}

internal static class CollectionStates
{
    /// <summary>The indexes match the definition.</summary>
    public const string InSync = "inSync";

    /// <summary><c>up</c> would change something.</summary>
    public const string Changes = "changes";

    /// <summary>A change isn't allowed (e.g. a rebuild with <c>onRebuild: fail</c>), or the definition is invalid.</summary>
    public const string Blocked = "blocked";

    /// <summary>A newer run has replaced this definition; <c>up</c> skips it.</summary>
    public const string Superseded = "superseded";
}

/// <summary>A collection definition and how the database compares with it.</summary>
public sealed class CollectionInfo
{
    /// <summary>The collection's or view's name.</summary>
    public string Name { get; set; } = "";

    /// <summary>The kind of definition, e.g. <c>csharp</c> or <c>js</c>.</summary>
    public string? Source { get; set; }

    /// <summary>Where the definition came from, e.g. a C# type name or a script file.</summary>
    public string? Origin { get; set; }

    /// <summary>
    /// <c>view</c> for a view definition, <c>undeclared</c> for the entry listing collections and views that aren't declared
    /// (<c>collections.prune</c>); null for a collection.
    /// </summary>
    public string? Kind { get; set; }

    /// <summary>For a view, the collection or view it reads from.</summary>
    public string? ViewOn { get; set; }

    /// <summary>
    /// <c>inSync</c>, <c>changes</c>, <c>blocked</c> or <c>superseded</c>; for <c>show</c>, <c>removed</c> when the
    /// definition is no longer in the code but its state is still stored.
    /// </summary>
    public string State { get; set; } = "";

    /// <summary>
    /// What <c>up</c> would do (or, in an event, did). <c>keep</c> entries are undeclared indexes left alone; they aren't changes.
    /// </summary>
    public IReadOnlyList<IndexChangeInfo> Changes { get; set; } = [];

    /// <summary>Why the definition is blocked, if it is.</summary>
    public IReadOnlyList<string>? Problems { get; set; }

    /// <summary>A hash of what the definition declares.</summary>
    public string? Declaration { get; set; }

    /// <summary>When <c>up</c> last changed the collection or recorded a new declaration.</summary>
    public DateTime? ReconciledAt { get; set; }

    /// <summary>The run that last changed the collection or recorded a new declaration; null if none has.</summary>
    public string? RunId { get; set; }

    /// <summary>The machine that run was on.</summary>
    public string? Host { get; set; }

    /// <summary>The operating system user that ran it.</summary>
    public string? User { get; set; }

    /// <summary>How long that run took to change the collection, in milliseconds.</summary>
    public long? DurationMs { get; set; }

    /// <summary>For <c>show</c>: the indexes on the server and how each relates to the definition.</summary>
    public IReadOnlyList<IndexInfo>? Indexes { get; set; }

    /// <summary>For <c>show</c>: the collection's options on the server, as <c>listCollections</c> reports them (Extended JSON).</summary>
    public JsonElement? Options { get; set; }

    /// <summary>For <c>show</c>: what the last run that changed something recorded.</summary>
    public MigrationOutputInfo? Output { get; set; }

    /// <summary>For <c>show</c>: the most recent history entries, oldest first.</summary>
    public IReadOnlyList<HistoryRecord>? History { get; set; }
}

/// <summary>The values of <see cref="IndexChangeInfo.Action"/>: what <c>up</c> does to bring a collection in line with its definition.</summary>
public static class IndexActions
{
    /// <summary>A declared index that's not on the server, created with <c>createIndexes</c>.</summary>
    public const string Create = "create";

    /// <summary>Changed in place with <c>collMod</c>.</summary>
    public const string Modify = "modify";

    /// <summary>Dropped, then created again.</summary>
    public const string Rebuild = "rebuild";

    /// <summary>An index that's not declared, hidden with <c>collMod</c> per <c>indexes.prune: hide</c>.</summary>
    public const string Hide = "hide";

    /// <summary>An index that's not declared, dropped per <c>indexes.prune: drop</c>.</summary>
    public const string Drop = "drop";

    /// <summary>A search index that's declared but not on the server.</summary>
    public const string CreateSearch = "create-search";

    /// <summary>A search index whose definition changed; updated online with <c>updateSearchIndex</c>.</summary>
    public const string UpdateSearch = "update-search";

    /// <summary>A search index that's on the server but not declared, dropped per <c>searchIndexes.prune</c>.</summary>
    public const string DropSearch = "drop-search";

    /// <summary>Not declared, and left alone.</summary>
    public const string Keep = "keep";

    /// <summary>The collection doesn't exist, so it's created with <c>create</c> and every declared option.</summary>
    public const string CreateCollection = "create-collection";

    /// <summary>A collection option changed in place with <c>collMod</c>; <c>Index</c> names the option.</summary>
    public const string ModifyCollection = "modify-collection";

    /// <summary>The collection is converted to capped with <c>convertToCapped</c>.</summary>
    public const string ConvertToCapped = "convert-to-capped";

    /// <summary>The validator, <c>validationLevel</c> or <c>validationAction</c> is set with <c>collMod</c>.</summary>
    public const string SetValidator = "set-validator";

    /// <summary>A validator that's on the server but not declared, removed per <c>validators.prune</c>.</summary>
    public const string RemoveValidator = "remove-validator";

    /// <summary>A change MongoDB can't make on an existing collection, skipped per <c>onUnchangeable: skip</c>. Not a change.</summary>
    public const string Skip = "skip";

    /// <summary>The view doesn't exist, so it's created with <c>create</c>, <c>viewOn</c> and <c>pipeline</c>.</summary>
    public const string CreateView = "create-view";

    /// <summary>The view's pipeline or source changed, so it's changed in place with <c>collMod</c>.</summary>
    public const string ModifyView = "modify-view";

    /// <summary>The view's collation changed, which MongoDB can't change in place, so it's dropped and created again.</summary>
    public const string RecreateView = "recreate-view";

    /// <summary>An empty collection that isn't declared, dropped per <c>collections.prune: drop</c>.</summary>
    public const string DropCollection = "drop-collection";

    /// <summary>A view that isn't declared, dropped per <c>collections.prune: drop</c>.</summary>
    public const string DropView = "drop-view";
}

/// <summary>One change to a collection's indexes.</summary>
public sealed class IndexChangeInfo
{
    /// <summary>One of the <see cref="IndexActions"/>, e.g. <c>create</c>, <c>modify</c>, <c>drop</c>, <c>create-collection</c> or <c>keep</c>.</summary>
    public string Action { get; set; } = "";

    /// <summary>The index's name: the server's for an existing index, otherwise the declared or default one.</summary>
    public string Index { get; set; } = "";

    /// <summary>The index keys, as Extended JSON.</summary>
    public JsonElement? Keys { get; set; }

    /// <summary>What changes, e.g. <c>expireAfterSeconds 2592000 → 604800</c> or <c>not declared</c>.</summary>
    public string? Detail { get; set; }

    /// <summary>True when the change isn't allowed; see <see cref="Reason"/>.</summary>
    public bool? Blocked { get; set; }

    /// <summary>Why the change isn't allowed and how to allow it, when <see cref="Blocked"/> is true; otherwise null.</summary>
    public string? Reason { get; set; }

    /// <summary>For a collection option or validator: the server's value, as Extended JSON.</summary>
    public JsonElement? Before { get; set; }

    /// <summary>For a collection option or validator: the declared value, as Extended JSON.</summary>
    public JsonElement? After { get; set; }

    /// <summary>Something to know before applying the change, e.g. how many existing documents fail a new validator.</summary>
    public string? Warning { get; set; }
}

/// <summary>An index on the server (the <c>show</c> command).</summary>
public sealed class IndexInfo
{
    /// <summary>The index's name on the server.</summary>
    public string Name { get; set; } = "";

    /// <summary>The index keys, as Extended JSON, e.g. <c>{ "email": 1 }</c>.</summary>
    public JsonElement? Keys { get; set; }

    /// <summary>The options that matter, e.g. <c>{ unique: true }</c>, as Extended JSON.</summary>
    public JsonElement? Options { get; set; }

    /// <summary><c>declared</c>, <c>undeclared</c>, <c>ignored</c> or <c>default</c> (the <c>_id_</c> index).</summary>
    public string Status { get; set; } = "";

    /// <summary>For a declared index: the name it was declared with, when the server's differs.</summary>
    public string? DeclaredName { get; set; }

    /// <summary>For an undeclared index this tool hid: when it was hidden.</summary>
    public DateTime? HiddenAt { get; set; }
}

/// <summary>One migration's state, from the code and the state collection (the <c>status</c> and <c>show</c> commands).</summary>
public sealed class MigrationStatusInfo
{
    /// <summary>The migration's id, e.g. <c>20261014164028</c>.</summary>
    public string Id { get; set; } = "";

    /// <summary>The migration's kebab-case name: from the code, or from the database when it's no longer in the code.</summary>
    public string Name { get; set; } = "";

    /// <summary><c>pending</c>, <c>applied</c>, <c>applying</c>, <c>rollingBack</c> or <c>failed</c>.</summary>
    public string State { get; set; } = "";

    /// <summary>Whether the migration is in the code. False for one that's recorded in the database but has been deleted.</summary>
    public bool InCode { get; set; }

    /// <summary>The batch it was applied in; null while it's pending.</summary>
    public int? Batch { get; set; }

    /// <summary>When it was applied, in UTC; null while it's pending.</summary>
    public DateTime? AppliedAt { get; set; }

    /// <summary>The stored checksum (<c>sha256:</c> and 64 hex digits), or the code's while the migration is pending.</summary>
    public string? Checksum { get; set; }

    /// <summary>True when the migration is applied and its code has changed since: the code's checksum differs from the stored one.</summary>
    public bool ChecksumMismatch { get; set; }

    /// <summary>Whether its last run was in a transaction; null while it's pending.</summary>
    public bool? Transactional { get; set; }

    /// <summary>For a <c>failed</c> migration: the error, as <c>ExceptionType: message</c>. Otherwise null.</summary>
    public string? Error { get; set; }

    /// <summary>The run that last changed its state; null while it's pending.</summary>
    public string? RunId { get; set; }

    /// <summary>The machine that run was on; null while it's pending.</summary>
    public string? Host { get; set; }

    /// <summary>What the last run recorded. <c>status</c> leaves out the operations; <c>show</c> includes them.</summary>
    public MigrationOutputInfo? Output { get; set; }
}

/// <summary>A migration that <c>up</c> or <c>down</c> would run (the <c>plan</c> command and dry runs).</summary>
public sealed class PlannedMigration
{
    /// <summary>The migration's id.</summary>
    public string Id { get; set; } = "";

    /// <summary>The migration's kebab-case name.</summary>
    public string Name { get; set; } = "";

    /// <summary><c>up</c> to apply it, <c>down</c> to roll it back.</summary>
    public string Direction { get; set; } = "";

    /// <summary>Whether it would run in a transaction, given its transaction mode and what the server supports.</summary>
    public bool Transactional { get; set; }
}

/// <summary>A problem found by <c>validate</c>, <c>status</c>, <c>plan</c> or <c>up</c>. Errors fail <c>validate</c> and stop <c>up</c>.</summary>
public sealed class ValidationIssue
{
    /// <summary><c>error</c> or <c>warning</c>.</summary>
    public string Severity { get; set; } = "error";

    /// <summary>e.g. <c>checksumMismatch</c>, <c>missing</c>, <c>outOfOrder</c>, <c>blocked</c>, <c>unsupportedState</c>.</summary>
    public string Kind { get; set; } = "";

    /// <summary>
    /// The migration id, or the collection or view name, the issue is about; null for one about the whole run, such as
    /// a lock another run holds.
    /// </summary>
    public string? MigrationId { get; set; }

    /// <summary>What's wrong and how to resolve it, for people.</summary>
    public string Message { get; set; } = "";
}

/// <summary>An entry in the append-only history collection: something a run did to a migration or a collection.</summary>
public sealed class HistoryRecord
{
    /// <summary>The migration id, or for a collection definition (<see cref="Kind"/> <c>collection</c>) the collection name.</summary>
    public string MigrationId { get; set; } = "";

    /// <summary>
    /// The migration's kebab-case name. For a collection definition, the end of its origin after the last <c>.</c>: a C#
    /// type's name without its namespace.
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary><c>collection</c> for a collection definition; null for a migration.</summary>
    public string? Kind { get; set; }

    /// <summary>
    /// <c>applied</c>, <c>rolledBack</c>, <c>failed</c>, <c>markedApplied</c>, <c>markedUnapplied</c> or <c>baselined</c>;
    /// <c>reconciled</c> or <c>failed</c> for a collection definition.
    /// </summary>
    public string Event { get; set; } = "";

    /// <summary><c>up</c> or <c>down</c>.</summary>
    public string Direction { get; set; } = "";

    /// <summary>The run that wrote the entry.</summary>
    public string RunId { get; set; } = "";

    /// <summary>The migration's batch; null for a collection definition.</summary>
    public int? Batch { get; set; }

    /// <summary>When it happened, in UTC.</summary>
    public DateTime At { get; set; }

    /// <summary>How long the migration or the collection change took, in milliseconds; null when nothing ran (e.g. <c>mark</c>).</summary>
    public long? DurationMs { get; set; }

    /// <summary>The migration's checksum at the time; for a collection definition, the hash of its declaration.</summary>
    public string? Checksum { get; set; }

    /// <summary>For a <c>failed</c> entry: the error, as <c>ExceptionType: message</c>. Otherwise null.</summary>
    public string? Error { get; set; }

    /// <summary>The machine the run was on.</summary>
    public string? Host { get; set; }

    /// <summary>What the migration recorded during this run, if anything.</summary>
    public MigrationOutputInfo? Output { get; set; }
}

/// <summary>
/// What a migration recorded with <c>context.Results</c> and <c>context.Track(...)</c>. Values are MongoDB Extended
/// JSON: canonical in-process, relaxed (plain numbers, ISO dates) on the runner's JSON output.
/// </summary>
public sealed class MigrationOutputInfo
{
    /// <summary>The named results, as an Extended JSON document (keys in the order they were first set).</summary>
    public JsonElement? Results { get; set; }

    /// <summary>The notes added with <c>context.Results.Note(...)</c>, in order; null when there are none.</summary>
    public IReadOnlyList<ResultNoteInfo>? Notes { get; set; }

    /// <summary>How many notes were dropped after the limit was reached.</summary>
    public int? NotesTruncated { get; set; }

    /// <summary>The operations run through <c>context.Track(...)</c>, in order; null when there are none or they're left out.</summary>
    public IReadOnlyList<OperationRecord>? Operations { get; set; }

    /// <summary>How many operations weren't recorded after the limit was reached.</summary>
    public int? OperationsTruncated { get; set; }

    /// <summary>
    /// Whether the migration's changes were persisted: true on success and when a migration without a transaction fails,
    /// false when its transaction was rolled back, and null when the commit's outcome is unknown (it failed with
    /// <c>UnknownTransactionCommitResult</c> until the retries ran out, so it may have been applied).
    /// </summary>
    public bool? Committed { get; set; }
}

/// <summary>A note a migration added with <c>context.Results.Note(...)</c>.</summary>
public sealed class ResultNoteInfo
{
    /// <summary>When the note was added, in UTC.</summary>
    public DateTime At { get; set; }

    /// <summary><c>info</c> or <c>warning</c>.</summary>
    public string Level { get; set; } = "info";

    /// <summary>The note's text.</summary>
    public string Message { get; set; } = "";
}

/// <summary>An operation run through <c>context.Track(...)</c>.</summary>
public sealed class OperationRecord
{
    /// <summary>e.g. <c>updateMany</c>, <c>deleteOne</c>, <c>insertMany</c>, <c>bulkWrite</c>, <c>createIndex</c>, <c>dropIndex</c>, <c>runCommand</c>.</summary>
    public string Kind { get; set; } = "";

    /// <summary>The collection it ran on, or null for a database command.</summary>
    public string? Collection { get; set; }

    /// <summary>The label the collection was tracked with, which its counts are added to the results under; null for none.</summary>
    public string? Label { get; set; }

    /// <summary>
    /// The statement as an Extended JSON document with any of <c>filter</c>, <c>update</c>, <c>replacement</c>,
    /// <c>pipeline</c>, <c>keys</c>, <c>index</c>, <c>indexes</c>, <c>requests</c>, <c>command</c> and <c>options</c>.
    /// Null when statements aren't captured.
    /// </summary>
    public JsonElement? Statement { get; set; }

    /// <summary>True when the statement was too large to keep.</summary>
    public bool? StatementTruncated { get; set; }

    /// <summary>
    /// e.g. <c>matched</c>, <c>modified</c>, <c>upserted</c>, <c>deleted</c>, <c>inserted</c>, <c>created</c>,
    /// <c>dropped</c>. For a failed operation, only what was applied before the error.
    /// </summary>
    public IReadOnlyDictionary<string, long>? Counts { get; set; }

    /// <summary>Why the operation failed, or null when it succeeded.</summary>
    public string? Error { get; set; }

    /// <summary>How long the operation took, in milliseconds.</summary>
    public long DurationMs { get; set; }

    /// <summary>When the operation started, in UTC.</summary>
    public DateTime At { get; set; }
}

/// <summary>Everything known about one migration (the <c>show</c> command).</summary>
public sealed class ShowResult
{
    /// <summary>The migration's state; <see cref="MigrationStatusInfo.Output"/> includes the operations.</summary>
    public MigrationStatusInfo Migration { get; set; } = new();

    /// <summary>The kind of migration, e.g. <c>csharp</c> or <c>js</c>.</summary>
    public string? Source { get; set; }

    /// <summary>Where the migration came from, e.g. a C# type name or a script file.</summary>
    public string? Origin { get; set; }

    /// <summary>Direction of the last operation (<c>up</c> or <c>down</c>).</summary>
    public string? Direction { get; set; }

    /// <summary>How long its last run took, in milliseconds; null while it's pending.</summary>
    public long? DurationMs { get; set; }

    /// <summary>The checksum of the migration in the code, when it's still there.</summary>
    public string? CodeChecksum { get; set; }

    /// <summary>The operating system user that last changed its state.</summary>
    public string? User { get; set; }

    /// <summary>
    /// What ran it: the tool (e.g. <c>migrate-mongo/1.2.0 (linux-x64; aot)</c>) or, with Kevsoft.MigrateMongo.Hosting, the
    /// app (<c>app/</c> and its name). Null when nothing was recorded.
    /// </summary>
    public string? Tool { get; set; }

    /// <summary>The version of the Kevsoft.MigrateMongo libraries that ran it, e.g. <c>1.2.0</c>.</summary>
    public string? Library { get; set; }

    /// <summary>The MongoDB.Driver version it ran with.</summary>
    public string? Driver { get; set; }

    /// <summary>The most recent history entries for the migration, oldest first.</summary>
    public IReadOnlyList<HistoryRecord> History { get; set; } = [];
}

/// <summary>The migration lock, as stored in the lock collection.</summary>
public sealed class LockInfo
{
    /// <summary>The run that holds the lock.</summary>
    public string RunId { get; set; } = "";

    /// <summary>The machine that run is on.</summary>
    public string? Host { get; set; }

    /// <summary>When the run took the lock, in UTC.</summary>
    public DateTime AcquiredAt { get; set; }

    /// <summary>When the lock expires unless the run renews it, in UTC by the database server's clock.</summary>
    public DateTime ExpiresAt { get; set; }

    /// <summary>Whether the lock had expired when it was read, by the database server's clock.</summary>
    public bool Expired { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(HandshakeInfo))]
[JsonSerializable(typeof(RunnerRequest))]
[JsonSerializable(typeof(RunnerControl))]
[JsonSerializable(typeof(RunnerEvent))]
internal sealed partial class ProtocolJsonContext : JsonSerializerContext;
