namespace Kevsoft.MigrateMongo.Hosting;

/// <summary>What to do when an applied migration's code has changed since it was applied.</summary>
public enum ChecksumMismatchBehavior
{
    /// <summary>Stop with an error before applying anything.</summary>
    Fail,
    /// <summary>Report a warning and carry on.</summary>
    Warn,
    /// <summary>Carry on without reporting it.</summary>
    Ignore,
}

/// <summary>What happens to collections and views in the database that no definition declares (<c>collections.prune</c>).</summary>
public enum CollectionPrune
{
    /// <summary>They aren't looked at.</summary>
    Off,

    /// <summary>Each is listed, with a warning, and left alone.</summary>
    Report,

    /// <summary>Views are dropped, and collections that are empty; collections with documents are reported. What's dropped is recorded first.</summary>
    Drop,
}

/// <summary>
/// Settings for running migrations in-app. They mirror the <c>migrate-mongo.yaml</c> settings, so keep them the same as the
/// config the CLI uses for the same database.
/// </summary>
public sealed class MongoMigrationOptions
{
    /// <summary>
    /// Connection string for the migrations. When <c>null</c>, the <c>IMongoClient</c> registered in the service collection is
    /// used instead.
    /// </summary>
    public string? ConnectionString { get; set; }

    /// <summary>The database to migrate. Required.</summary>
    public string DatabaseName { get; set; } = "";

    /// <summary>The state collection (<c>stateCollection</c>); history and the lock use <c>{name}.history</c> and <c>{name}.lock</c>.</summary>
    public string StateCollection { get; set; } = "_migrations";

    /// <summary>How long the lock is held before it must be renewed (<c>lockTtl</c>).</summary>
    public TimeSpan LockTtl { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long to wait for another instance (or the CLI) to release the lock (<c>lockWaitTimeout</c>).</summary>
    public TimeSpan LockWaitTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>What happens when an applied migration's code has changed since it was applied (<c>onChecksumMismatch</c>).</summary>
    public ChecksumMismatchBehavior OnChecksumMismatch { get; set; } = ChecksumMismatchBehavior.Fail;

    /// <summary>The project-wide default for migrations whose <c>[Migration]</c> uses <see cref="TransactionMode.Auto"/>.</summary>
    public TransactionMode Transaction { get; set; } = TransactionMode.Auto;

    /// <summary>Apply pending migrations older than the newest applied one, e.g. from a merged branch (<c>allowOutOfOrder</c>).</summary>
    public bool AllowOutOfOrder { get; set; }

    /// <summary>How long a transactional migration keeps retrying transient transaction errors (<see cref="TimeSpan.Zero"/> disables retries).</summary>
    public TimeSpan TransactionRetryTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>Recorded with each run, e.g. the hosting environment name.</summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Record the statements (filters, updates, index keys, …) run through <c>context.Track(...)</c>, like
    /// <c>results.captureStatements</c>. Counts and durations are always recorded.
    /// </summary>
    public bool CaptureStatements { get; set; } = true;

    /// <summary>The largest a migration's named results may be, in BSON bytes (<c>results.maxBytes</c>); more fails the migration.</summary>
    public int ResultsMaxBytes { get; set; } = 64 * 1024;

    /// <summary>What happens to indexes a collection definition doesn't declare (<c>indexes.prune</c>).</summary>
    public IndexPrune IndexPrune { get; set; } = IndexPrune.Report;

    /// <summary>Whether an index may be dropped and created again (<c>indexes.onRebuild</c>).</summary>
    public IndexRebuild IndexRebuild { get; set; } = IndexRebuild.Allow;

    /// <summary>With <see cref="IndexPrune.Hide"/>, how long an undeclared index stays hidden before it's dropped (<c>indexes.dropHiddenAfter</c>).</summary>
    public TimeSpan DropHiddenIndexesAfter { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How long after a collection definition is replaced an instance bringing back the previous one skips it as an older
    /// build (<c>indexes.supersededWindow</c>). <see cref="TimeSpan.Zero"/> turns the check off.
    /// </summary>
    public TimeSpan SupersededDefinitionWindow { get; set; } = TimeSpan.FromHours(1);

    /// <summary>What happens to Atlas search indexes a collection definition doesn't declare (<c>searchIndexes.prune</c>).</summary>
    public SearchIndexPrune SearchIndexPrune { get; set; } = SearchIndexPrune.Report;

    /// <summary>Whether a run waits for created or updated search indexes to become queryable (<c>searchIndexes.waitForReady</c>).</summary>
    public bool WaitForSearchIndexes { get; set; }

    /// <summary>When waiting for search indexes, how long before giving up (<c>searchIndexes.waitTimeout</c>).</summary>
    public TimeSpan SearchIndexWaitTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether an existing collection declared capped may be converted with <c>convertToCapped</c>, which holds an exclusive
    /// database lock while it copies the data (<c>collections.onConvertToCapped</c>).
    /// </summary>
    public ConvertToCapped ConvertToCapped { get; set; } = ConvertToCapped.Fail;

    /// <summary>What happens to a declared option MongoDB can't change on an existing collection (<c>collections.onUnchangeable</c>).</summary>
    public UnchangeableOption OnUnchangeable { get; set; } = UnchangeableOption.Fail;

    /// <summary>What happens to collections and views no definition declares (<c>collections.prune</c>).</summary>
    public CollectionPrune CollectionPrune { get; set; } = CollectionPrune.Off;

    /// <summary>Name patterns (<c>*</c> matches anything) <see cref="CollectionPrune"/> leaves alone (<c>collections.ignore</c>).</summary>
    public IList<string> CollectionIgnore { get; } = [];

    /// <summary>What happens to a validator on the server that a collection definition doesn't declare (<c>validators.prune</c>).</summary>
    public ValidatorPrune ValidatorPrune { get; set; } = ValidatorPrune.Report;

    /// <summary>What happens when existing documents fail a new or changed validator (<c>validators.onInvalidDocuments</c>).</summary>
    public InvalidDocuments OnInvalidDocuments { get; set; } = InvalidDocuments.Warn;

    /// <summary>Whether existing documents are counted against a new or changed validator (<c>validators.countInvalidDocuments</c>).</summary>
    public bool CountInvalidDocuments { get; set; } = true;
    /// <summary>
    /// An SSH tunnel to connect through, like the <c>tunnel</c> config section. Needs <see cref="ConnectionString"/> and a
    /// <see cref="TunnelProvider"/>. The tunnel is open only while migrations run.
    /// </summary>
    public Config.TunnelConfig? Tunnel { get; set; }

    /// <summary>Opens <see cref="Tunnel"/>: reference <c>Kevsoft.MigrateMongo.Tunnel</c> and use <c>new SshTunnelProvider()</c>.</summary>
    public Config.IMongoTunnelProvider? TunnelProvider { get; set; }

    internal void Validate()
    {
        var errors = new List<string>();
        if (Tunnel is not null && ConnectionString is null)
        {
            errors.Add($"{nameof(Tunnel)} needs {nameof(ConnectionString)}; a registered IMongoClient can't be tunnelled.");
        }

        if (Tunnel is not null && TunnelProvider is null)
        {
            errors.Add($"{nameof(Tunnel)} needs a {nameof(TunnelProvider)}: add the Kevsoft.MigrateMongo.Tunnel package and set `TunnelProvider = new SshTunnelProvider()`.");
        }

        if (string.IsNullOrWhiteSpace(DatabaseName))
        {
            errors.Add($"{nameof(DatabaseName)} is required.");
        }

        if (string.IsNullOrWhiteSpace(StateCollection))
        {
            errors.Add($"{nameof(StateCollection)} is required.");
        }

        if (LockTtl <= TimeSpan.Zero)
        {
            errors.Add($"{nameof(LockTtl)} must be positive.");
        }

        if (LockWaitTimeout < TimeSpan.Zero)
        {
            errors.Add($"{nameof(LockWaitTimeout)} can't be negative.");
        }

        if (TransactionRetryTimeout < TimeSpan.Zero)
        {
            errors.Add($"{nameof(TransactionRetryTimeout)} can't be negative.");
        }

        if (ResultsMaxBytes < 1)
        {
            errors.Add($"{nameof(ResultsMaxBytes)} must be positive.");
        }

        if (DropHiddenIndexesAfter < TimeSpan.Zero)
        {
            errors.Add($"{nameof(DropHiddenIndexesAfter)} can't be negative.");
        }

        if (SupersededDefinitionWindow < TimeSpan.Zero)
        {
            errors.Add($"{nameof(SupersededDefinitionWindow)} can't be negative.");
        }

        if (SearchIndexWaitTimeout < TimeSpan.Zero)
        {
            errors.Add($"{nameof(SearchIndexWaitTimeout)} can't be negative.");
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid Kevsoft.MigrateMongo options: " + string.Join(" ", errors));
        }
    }
}
