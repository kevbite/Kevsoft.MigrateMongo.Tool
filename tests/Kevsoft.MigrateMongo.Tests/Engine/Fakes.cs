using Kevsoft.MigrateMongo.Engine;
using Kevsoft.MigrateMongo.Protocol;

namespace Kevsoft.MigrateMongo.Tests.Engine;

/// <summary>In-memory store that mimics transactional writes (buffered until commit).</summary>
/// <param name="clock">The store's clock, which decides lock expiry as the database server's does (default: UTC now).</param>
internal sealed class FakeStore(Func<DateTime>? clock = null) : IMigrationStore
{
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);

    public Dictionary<string, StoredMigrationState> States { get; } = new(StringComparer.Ordinal);

    public List<HistoryRecord> History { get; } = [];

    public LockInfo? Lock { get; set; }

    public int ReleaseCount { get; private set; }

    public int InitializeCount { get; private set; }

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        InitializeCount++;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StoredMigrationState>> GetStatesAsync(CancellationToken cancellationToken, bool includeOperations = false) =>
        Task.FromResult<IReadOnlyList<StoredMigrationState>>(States.Values.Select(Clone).ToList());

    public Dictionary<string, StoredCollectionState> CollectionStates { get; } = new(StringComparer.Ordinal);

    public Task<IReadOnlyList<StoredCollectionState>> GetCollectionStatesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<StoredCollectionState>>(CollectionStates.Values.ToList());

    // Writes fail on a cancelled token, as the driver's do.
    public Task SaveCollectionStateAsync(StoredCollectionState state, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CollectionStates[state.Name] = state;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Called before each write (<c>SaveState:{state}</c>, <c>AppendHistory:{event}</c>, <c>ReleaseLock</c>); return an
    /// exception to make it fail, as an unreachable database would.
    /// </summary>
    public Func<string, Exception?>? WriteFailure { get; set; }

    public Task SaveStateAsync(StoredMigrationState state, IExecutionScope? scope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (WriteFailure?.Invoke($"SaveState:{state.State}") is { } failure)
        {
            throw failure;
        }

        var copy = Clone(state);
        var insert = scope?.Transactional == true || copy.State == MigrationStates.Applying;
        Write(scope, () =>
        {
            if (insert && States.ContainsKey(copy.Id))
            {
                throw new InvalidOperationException($"Migration state '{copy.Id}' already exists.");
            }

            States[copy.Id] = copy;
        });
        return Task.CompletedTask;
    }

    public Task DeleteStateAsync(string id, IExecutionScope? scope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(scope, () => States.Remove(id));
        return Task.CompletedTask;
    }

    public Task AppendHistoryAsync(HistoryRecord record, IExecutionScope? scope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (WriteFailure?.Invoke($"AppendHistory:{record.Event}") is { } failure)
        {
            throw failure;
        }

        Write(scope, () => History.Add(record));
        return Task.CompletedTask;
    }

    // In time order, as MongoMigrationStore reads it; records at the same time in the order they were appended.
    public Task<IReadOnlyList<HistoryRecord>> GetHistoryAsync(string? migrationId, int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<HistoryRecord>>(History
            .Where(h => migrationId is null || h.MigrationId == migrationId)
            .OrderBy(h => h.At)
            .TakeLast(limit)
            .ToList());

    public Task<IReadOnlyList<string>> GetHistoryIdsAsync(string prefix, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(History.Select(h => h.MigrationId).Where(id => id.StartsWith(prefix, StringComparison.Ordinal)).Distinct().ToList());

    public Task<LockInfo?> TryAcquireLockAsync(string runId, string? host, TimeSpan ttl, CancellationToken cancellationToken)
    {
        var now = _clock();
        if (Lock is not null && Lock.ExpiresAt >= now)
        {
            // The holder asking again gets its lock as it is; anyone else gets nothing.
            return Task.FromResult(Lock.RunId == runId ? Lock : null);
        }

        Lock = new LockInfo { RunId = runId, Host = host, AcquiredAt = now, ExpiresAt = now + ttl };
        return Task.FromResult<LockInfo?>(Lock);
    }

    /// <summary>Called on each renewal; return an exception to make that renewal fail.</summary>
    public Func<Exception?>? RenewFailure { get; set; }

    /// <summary>Answers renewals instead of the store, e.g. with a task that never completes, as a hung connection would.</summary>
    public Func<CancellationToken, Task<bool>>? RenewOverride { get; set; }

    private int _renewals;

    /// <summary>How many renewals were asked for.</summary>
    public int Renewals => Volatile.Read(ref _renewals);

    public Task<bool> RenewLockAsync(string runId, TimeSpan ttl, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _renewals);
        if (RenewOverride is { } renew)
        {
            return renew(cancellationToken);
        }

        if (RenewFailure?.Invoke() is { } failure)
        {
            throw failure;
        }

        if (Lock?.RunId != runId)
        {
            return Task.FromResult(false);
        }

        Lock.ExpiresAt = _clock() + ttl;
        return Task.FromResult(true);
    }

    public Task<bool> FenceLockAsync(string runId, IExecutionScope scope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!scope.Transactional)
        {
            throw new ArgumentException("Lock fencing requires a transactional execution scope.", nameof(scope));
        }

        return Task.FromResult(Lock?.RunId == runId && Lock.ExpiresAt >= _clock());
    }

    public Task ReleaseLockAsync(string runId, CancellationToken cancellationToken)
    {
        if (WriteFailure?.Invoke("ReleaseLock") is { } failure)
        {
            throw failure;
        }

        if (Lock?.RunId == runId)
        {
            Lock = null;
            ReleaseCount++;
        }

        return Task.CompletedTask;
    }

    public Task<LockInfo?> GetLockAsync(CancellationToken cancellationToken)
    {
        if (Lock is not null)
        {
            Lock.Expired = Lock.ExpiresAt < _clock();
        }

        return Task.FromResult(Lock);
    }

    public Task<bool> DeleteLockAsync(bool onlyIfExpired, CancellationToken cancellationToken)
    {
        if (Lock is null || (onlyIfExpired && Lock.ExpiresAt >= _clock()))
        {
            return Task.FromResult(false);
        }

        Lock = null;
        return Task.FromResult(true);
    }

    private static void Write(IExecutionScope? scope, Action write)
    {
        if (scope is FakeScope { Transactional: true } fake)
        {
            fake.Pending.Add(write);
        }
        else
        {
            write();
        }
    }

    private static StoredMigrationState Clone(StoredMigrationState s) => new()
    {
        Id = s.Id,
        V = s.V,
        Name = s.Name,
        Source = s.Source,
        Origin = s.Origin,
        Checksum = s.Checksum,
        State = s.State,
        Direction = s.Direction,
        Batch = s.Batch,
        Transactional = s.Transactional,
        AppliedAt = s.AppliedAt,
        UpdatedAt = s.UpdatedAt,
        DurationMs = s.DurationMs,
        RunId = s.RunId,
        Error = s.Error,
        AppliedBy = s.AppliedBy,
        Output = s.Output,
    };
}

internal sealed class FakeScope(bool transactional, Func<Exception?>? commitFailure = null) : IExecutionScope
{
    public bool Transactional { get; } = transactional;

    public List<Action> Pending { get; } = [];

    public bool Aborted { get; private set; }

    public Task CommitAsync(CancellationToken cancellationToken)
    {
        // Like MongoExecutionScope: committing a transaction honours the token; there's nothing to commit otherwise.
        if (Transactional)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (commitFailure?.Invoke() is { } failure)
        {
            throw failure;
        }

        foreach (var write in Pending)
        {
            write();
        }

        Pending.Clear();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Aborted = Pending.Count > 0;
        Pending.Clear();
        return ValueTask.CompletedTask;
    }
}

/// <summary>An error the fake executor classifies by <see cref="Kind"/>, standing in for a labelled MongoDB error.</summary>
internal sealed class FakeTransactionException(TransactionErrorKind kind) : Exception($"Fake {kind} error.")
{
    public TransactionErrorKind Kind { get; } = kind;
}

internal sealed class FakeExecutor(bool supportsTransactions = true) : IMigrationExecutor
{
    public List<string> Calls { get; } = [];

    public List<FakeScope> Scopes { get; } = [];

    /// <summary>How many times the engine asked for the cached listing to be refreshed (command boundaries and after the lock).</summary>
    public int RefreshCount { get; private set; }

    public void RefreshCollectionCache() => RefreshCount++;

    /// <summary>Called on each commit; return an exception to make that commit fail.</summary>
    public Func<Exception?>? CommitFailure { get; set; }

    public Task<bool> SupportsTransactionsAsync(CancellationToken cancellationToken) => Task.FromResult(supportsTransactions);

    public Task<IExecutionScope> BeginAsync(bool transactional, CancellationToken cancellationToken)
    {
        var scope = new FakeScope(transactional, CommitFailure);
        Scopes.Add(scope);
        return Task.FromResult<IExecutionScope>(scope);
    }

    public TransactionErrorKind ClassifyTransactionError(Exception exception) => exception switch
    {
        FakeTransactionException fake => fake.Kind,
        MigrationExecutionException { InnerException: { } inner } => ClassifyTransactionError(inner),
        _ => TransactionErrorKind.None,
    };

    /// <summary>What each run records (called once per attempt); a failing migration carries it in a <see cref="MigrationExecutionException"/>.</summary>
    public Func<MigrationDescriptor, MigrationRunInfo, MigrationOutputInfo?>? Output { get; set; }

    public List<OutputOptions> OutputOptions { get; } = [];

    public async Task<MigrationOutputInfo?> ExecuteAsync(IExecutionScope scope, MigrationDescriptor migration, MigrationRunInfo run, OutputOptions options, CancellationToken cancellationToken)
    {
        Calls.Add($"{run.Direction}:{migration.Id}:{(run.Transactional ? "tx" : "notx")}");
        OutputOptions.Add(options);
        var output = Output?.Invoke(migration, run);
        var instance = migration.Create(new EmptyServices());
        var context = new MigrationContext(null!, null, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, new EmptyServices(), run);
        try
        {
            if (run.Direction == MigrationDirection.Up)
            {
                await instance.UpAsync(context, cancellationToken);
            }
            else
            {
                await instance.DownAsync(context, cancellationToken);
            }
        }
        catch (Exception e) when (output is not null)
        {
            throw new MigrationExecutionException(output, e);
        }

        return output;
    }

    /// <summary>The plan for each collection (default: in sync); called for every plan and apply.</summary>
    public Func<CollectionDescriptor, CollectionPolicy, CollectionPlan>? CollectionPlans { get; set; }

    /// <summary>Called when a collection is applied; return an exception to make it fail.</summary>
    public Func<CollectionDescriptor, Exception?>? ApplyFailure { get; set; }

    public List<CollectionPolicy> Policies { get; } = [];

    public TimeProvider? CollectionTimeProvider { get; private set; }

    public Task<CollectionPlan> PlanCollectionAsync(CollectionDescriptor collection, CollectionPolicy policy, CancellationToken cancellationToken)
    {
        Policies.Add(policy);
        return Task.FromResult(CollectionPlans?.Invoke(collection, policy) ?? new CollectionPlan { Declaration = "sha256:in-sync" });
    }

    public Task<CollectionApplyResult> ApplyCollectionAsync(CollectionDescriptor collection, CollectionPolicy policy, MigrationRunInfo run, OutputOptions options, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        CollectionTimeProvider = timeProvider;
        Calls.Add($"Apply:{collection.Name}");
        var plan = CollectionPlans?.Invoke(collection, policy) ?? new CollectionPlan { Declaration = "sha256:in-sync" };
        if (plan.Invalid || plan.Problems.Count > 0)
        {
            return Task.FromResult(new CollectionApplyResult { Plan = plan, Applied = false });
        }

        if (ApplyFailure?.Invoke(collection) is { } failure)
        {
            throw new MigrationExecutionException(new MigrationOutputInfo { Operations = [new OperationRecord { Kind = "createIndex", Collection = collection.Name }] }, failure);
        }

        return Task.FromResult(new CollectionApplyResult
        {
            Plan = plan,
            Applied = true,
            Output = plan.HasChanges ? new MigrationOutputInfo { Operations = [new OperationRecord { Kind = "createIndex", Collection = collection.Name }] } : null,
        });
    }

    /// <summary>What's undeclared in the database (default: nothing); dropped entries are dropped when applied.</summary>
    public List<IndexChangeInfo> Undeclared { get; set; } = [];

    public List<UndeclaredPolicy> UndeclaredPolicies { get; } = [];

    public Task<CollectionPlan> PlanUndeclaredAsync(UndeclaredPolicy policy, CancellationToken cancellationToken)
    {
        UndeclaredPolicies.Add(policy);
        return Task.FromResult(new CollectionPlan { Changes = [.. Undeclared] });
    }

    public async Task<UndeclaredApplyResult> ApplyUndeclaredAsync(UndeclaredPolicy policy, MigrationRunInfo run, OutputOptions options, Func<UndeclaredDrop, Task> onDropped, CancellationToken cancellationToken)
    {
        Calls.Add("ApplyUndeclared");
        UndeclaredPolicies.Add(policy);
        var drops = Undeclared.Where(c => c.Action != IndexActions.Keep).Select(c => new UndeclaredDrop
        {
            Name = c.Index,
            Change = c,
            Output = new MigrationOutputInfo { Operations = [new OperationRecord { Kind = "runCommand", Collection = c.Index }] },
        }).ToList();
        foreach (var drop in drops)
        {
            await onDropped(drop);
        }

        return new UndeclaredApplyResult
        {
            Plan = new CollectionPlan { Changes = [.. Undeclared] },
            Drops = drops,
        };
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}

/// <summary>A clock that always says <paramref name="now"/>, e.g. a machine whose clock differs from the database server's.</summary>
internal sealed class FixedTime(DateTime now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => new(now);
}

internal static class Collections
{
    public static CollectionDescriptor Create(string name) =>
        new(name, "csharp", $"Test.{char.ToUpperInvariant(name[0])}{name[1..]}", (_, _) => new CollectionDeclaration { Name = name, Indexes = [] });

    public static CollectionPlan Plan(string declaration, params IndexChangeInfo[] changes) => new() { Declaration = declaration, Changes = [.. changes] };

    public static IndexChangeInfo Change(string action, string index, string? detail = null) => new() { Action = action, Index = index, Detail = detail };
}

internal sealed class RecordingSink : IMigrationEventSink
{
    private readonly Lock _gate = new();
    private readonly List<RunnerEvent> _events = [];

    /// <summary>The events so far (a copy: the heartbeat adds to them from another thread).</summary>
    public List<RunnerEvent> Events
    {
        get
        {
            lock (_gate)
            {
                return [.. _events];
            }
        }
    }

    public void OnEvent(RunnerEvent runnerEvent)
    {
        lock (_gate)
        {
            _events.Add(runnerEvent);
        }
    }
}

internal sealed class TestMigration(Func<CancellationToken, Task>? up = null, Func<Task>? down = null) : IMigration
{
    public Task UpAsync(MigrationContext context, CancellationToken cancellationToken) => up?.Invoke(cancellationToken) ?? Task.CompletedTask;

    public Task DownAsync(MigrationContext context, CancellationToken cancellationToken) => down?.Invoke() ?? Task.CompletedTask;
}

internal static class Migrations
{
    public static MigrationDescriptor Create(
        string id,
        string name,
        string checksum = "sha256:aaaa",
        TransactionMode transaction = TransactionMode.Auto,
        Func<Task>? up = null,
        Func<Task>? down = null,
        Func<CancellationToken, Task>? upWithToken = null) =>
        new(id, name, "csharp", $"Test.{name}", checksum, transaction, _ => new TestMigration(upWithToken ?? (up is null ? null : _ => up()), down));
}
