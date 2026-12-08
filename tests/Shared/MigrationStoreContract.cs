using Kevsoft.MigrateMongo.Engine;
using Kevsoft.MigrateMongo.Protocol;
using Shouldly;

namespace Kevsoft.MigrateMongo.Testing;

/// <summary>
/// What every <see cref="IMigrationStore"/> does, written once and run against each: the in-memory store the engine's
/// unit tests use (in Kevsoft.MigrateMongo.Tests) and <c>MongoMigrationStore</c> on a real server (in
/// Kevsoft.MigrateMongo.IntegrationTests), so the engine's tests can't pass against behaviour MongoDB doesn't have.
/// </summary>
/// <remarks>
/// A lock's lease runs on the store's clock (the database server's), which a test can't move. A lease that has already
/// run out is taken with a negative time to live instead, so no test waits.
/// </remarks>
public abstract class MigrationStoreContract : IAsyncLifetime
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    /// <summary>A lease that ran out a second ago.</summary>
    private static readonly TimeSpan RunOut = TimeSpan.FromSeconds(-1);

    private static readonly DateTime Monday = new(2026, 12, 7, 9, 30, 15, 250, DateTimeKind.Utc);

    protected IMigrationStore Store { get; private set; } = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A new, empty store.</summary>
    protected abstract Task<IMigrationStore> CreateStoreAsync();

    /// <summary>Begins a unit of work the store can write in, as the engine's executor does.</summary>
    protected abstract Task<IExecutionScope> BeginAsync(bool transactional);

    public async ValueTask InitializeAsync()
    {
        Store = await CreateStoreAsync();
        await Store.InitializeAsync(Token);
        // Initializing again changes nothing.
        await Store.InitializeAsync(Token);
    }

    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    // The lock.

    [Fact]
    public async Task A_free_lock_is_taken()
    {
        var taken = (await Store.TryAcquireLockAsync("run-a", "host-a", Minute, Token)).ShouldNotBeNull();

        (taken.RunId, taken.Host, taken.Expired).ShouldBe(("run-a", "host-a", false));
        (taken.ExpiresAt - taken.AcquiredAt).ShouldBe(Minute);
        var stored = (await Store.GetLockAsync(Token)).ShouldNotBeNull();
        (stored.RunId, stored.Host, stored.AcquiredAt, stored.ExpiresAt, stored.Expired)
            .ShouldBe(("run-a", "host-a", taken.AcquiredAt, taken.ExpiresAt, false));
    }

    [Fact]
    public async Task A_lock_without_a_host_has_none()
    {
        await Store.TryAcquireLockAsync("run-a", null, Minute, Token);

        (await Store.GetLockAsync(Token)).ShouldNotBeNull().Host.ShouldBeNull();
    }

    [Fact]
    public async Task There_is_no_lock_until_one_is_taken() =>
        (await Store.GetLockAsync(Token)).ShouldBeNull();

    [Fact]
    public async Task A_held_lock_isnt_taken_by_another_run()
    {
        await Store.TryAcquireLockAsync("run-a", "host-a", Minute, Token);

        (await Store.TryAcquireLockAsync("run-b", "host-b", Minute, Token)).ShouldBeNull();

        (await Store.GetLockAsync(Token)).ShouldNotBeNull().RunId.ShouldBe("run-a");
    }

    [Fact]
    public async Task The_holder_asking_again_gets_its_lock_as_it_is()
    {
        var first = (await Store.TryAcquireLockAsync("run-a", "host-a", Minute, Token)).ShouldNotBeNull();

        var again = (await Store.TryAcquireLockAsync("run-a", "host-a", Minute * 2, Token)).ShouldNotBeNull();

        (again.RunId, again.AcquiredAt, again.ExpiresAt).ShouldBe(("run-a", first.AcquiredAt, first.ExpiresAt));
    }

    [Fact]
    public async Task A_lock_whose_lease_ran_out_is_expired()
    {
        await Store.TryAcquireLockAsync("run-a", "host-a", RunOut, Token);

        (await Store.GetLockAsync(Token)).ShouldNotBeNull().Expired.ShouldBeTrue();
    }

    [Fact]
    public async Task A_lock_whose_lease_ran_out_is_taken_over()
    {
        await Store.TryAcquireLockAsync("run-a", "host-a", RunOut, Token);

        var taken = (await Store.TryAcquireLockAsync("run-b", "host-b", Minute, Token)).ShouldNotBeNull();

        (taken.RunId, taken.Host).ShouldBe(("run-b", "host-b"));
        var stored = (await Store.GetLockAsync(Token)).ShouldNotBeNull();
        (stored.RunId, stored.Expired).ShouldBe(("run-b", false));

        // The run that lost it can't renew or release it.
        (await Store.RenewLockAsync("run-a", Minute, Token)).ShouldBeFalse();
        await Store.ReleaseLockAsync("run-a", Token);
        (await Store.GetLockAsync(Token)).ShouldNotBeNull().RunId.ShouldBe("run-b");
    }

    [Fact]
    public async Task Renewing_extends_the_lease_from_now()
    {
        var taken = (await Store.TryAcquireLockAsync("run-a", "host-a", RunOut, Token)).ShouldNotBeNull();

        (await Store.RenewLockAsync("run-a", Minute, Token)).ShouldBeTrue();

        var renewed = (await Store.GetLockAsync(Token)).ShouldNotBeNull();
        (renewed.RunId, renewed.AcquiredAt, renewed.Expired).ShouldBe(("run-a", taken.AcquiredAt, false));
        renewed.ExpiresAt.ShouldBeGreaterThanOrEqualTo(taken.AcquiredAt + Minute);
        (await Store.TryAcquireLockAsync("run-b", "host-b", Minute, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task Only_the_holder_renews()
    {
        (await Store.RenewLockAsync("run-a", Minute, Token)).ShouldBeFalse();
        (await Store.GetLockAsync(Token)).ShouldBeNull();

        var taken = (await Store.TryAcquireLockAsync("run-a", "host-a", Minute, Token)).ShouldNotBeNull();
        (await Store.RenewLockAsync("run-b", Minute * 2, Token)).ShouldBeFalse();

        var stored = (await Store.GetLockAsync(Token)).ShouldNotBeNull();
        (stored.RunId, stored.ExpiresAt).ShouldBe(("run-a", taken.ExpiresAt));
    }

    [Fact]
    public async Task Releasing_frees_the_lock()
    {
        await Store.TryAcquireLockAsync("run-a", "host-a", Minute, Token);

        await Store.ReleaseLockAsync("run-a", Token);

        (await Store.GetLockAsync(Token)).ShouldBeNull();
        (await Store.TryAcquireLockAsync("run-b", "host-b", Minute, Token)).ShouldNotBeNull().RunId.ShouldBe("run-b");
    }

    [Fact]
    public async Task Only_the_holder_releases()
    {
        await Store.TryAcquireLockAsync("run-a", "host-a", Minute, Token);

        await Store.ReleaseLockAsync("run-b", Token);

        (await Store.GetLockAsync(Token)).ShouldNotBeNull().RunId.ShouldBe("run-a");
    }

    [Fact]
    public async Task Releasing_a_free_lock_changes_nothing()
    {
        await Store.ReleaseLockAsync("run-a", Token);

        (await Store.GetLockAsync(Token)).ShouldBeNull();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task Unlocking_removes_a_lock_whose_lease_ran_out(bool runOut, bool force, bool removed)
    {
        await Store.TryAcquireLockAsync("run-a", "host-a", runOut ? RunOut : Minute, Token);

        (await Store.DeleteLockAsync(onlyIfExpired: !force, Token)).ShouldBe(removed || force);

        if (removed || force)
        {
            (await Store.GetLockAsync(Token)).ShouldBeNull();
            (await Store.TryAcquireLockAsync("run-b", "host-b", Minute, Token)).ShouldNotBeNull().RunId.ShouldBe("run-b");
        }
        else
        {
            (await Store.GetLockAsync(Token)).ShouldNotBeNull().RunId.ShouldBe("run-a");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unlocking_with_no_lock_removes_nothing(bool onlyIfExpired) =>
        (await Store.DeleteLockAsync(onlyIfExpired, Token)).ShouldBeFalse();

    // Fencing: a transaction checks that its run still holds the lock before it commits.

    [Fact]
    public async Task The_holder_fences_its_transaction()
    {
        await Store.TryAcquireLockAsync("run-a", "host-a", Minute, Token);
        await using var scope = await BeginAsync(transactional: true);

        (await Store.FenceLockAsync("run-a", scope, Token)).ShouldBeTrue();
    }

    [Fact]
    public async Task Another_run_cant_fence()
    {
        await Store.TryAcquireLockAsync("run-a", "host-a", Minute, Token);
        await using var scope = await BeginAsync(transactional: true);

        (await Store.FenceLockAsync("run-b", scope, Token)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_run_whose_lease_ran_out_cant_fence()
    {
        await Store.TryAcquireLockAsync("run-a", "host-a", RunOut, Token);
        await using var scope = await BeginAsync(transactional: true);

        (await Store.FenceLockAsync("run-a", scope, Token)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_run_that_lost_the_lock_cant_fence()
    {
        await Store.TryAcquireLockAsync("run-a", "host-a", RunOut, Token);
        await Store.TryAcquireLockAsync("run-b", "host-b", Minute, Token);
        await using var scope = await BeginAsync(transactional: true);

        (await Store.FenceLockAsync("run-a", scope, Token)).ShouldBeFalse();
        (await Store.FenceLockAsync("run-b", scope, Token)).ShouldBeTrue();
    }

    [Fact]
    public async Task Fencing_needs_a_transaction()
    {
        await Store.TryAcquireLockAsync("run-a", "host-a", Minute, Token);
        await using var scope = await BeginAsync(transactional: false);

        await Should.ThrowAsync<ArgumentException>(() => Store.FenceLockAsync("run-a", scope, Token));
    }

    // Migration states.

    [Fact]
    public async Task There_are_no_states_until_one_is_saved() =>
        (await Store.GetStatesAsync(Token)).ShouldBeEmpty();

    [Fact]
    public async Task A_state_reads_back_as_it_was_saved()
    {
        var state = State("20260101000001", MigrationStates.Applied);

        await Store.SaveStateAsync(state, scope: null, Token);

        (await Store.GetStatesAsync(Token)).ShouldHaveSingleItem().ShouldBeEquivalentTo(state);
    }

    [Fact]
    public async Task A_state_without_its_optional_parts_reads_back_without_them()
    {
        var state = new StoredMigrationState { Id = "20260101000001", Name = "AddIndex", State = MigrationStates.Applied, Batch = 1, UpdatedAt = Monday };

        await Store.SaveStateAsync(state, scope: null, Token);

        var stored = (await Store.GetStatesAsync(Token)).ShouldHaveSingleItem();
        stored.ShouldBeEquivalentTo(state);
        (stored.AppliedAt, stored.DurationMs, stored.Error, stored.Output).ShouldBe((null, null, null, null));
    }

    [Fact]
    public async Task Applying_a_migration_that_already_has_a_state_is_refused()
    {
        // Two runs mustn't both start the same migration.
        await Store.SaveStateAsync(State("20260101000001", MigrationStates.Applying), scope: null, Token);

        await Should.ThrowAsync<Exception>(() => Store.SaveStateAsync(State("20260101000001", MigrationStates.Applying, runId: "run-b"), scope: null, Token));

        (await Store.GetStatesAsync(Token)).ShouldHaveSingleItem().RunId.ShouldBe("run-a");
    }

    [Theory]
    [InlineData(MigrationStates.Applied)]
    [InlineData(MigrationStates.Failed)]
    [InlineData(MigrationStates.RollingBack)]
    public async Task Later_states_replace_the_one_before(string next)
    {
        await Store.SaveStateAsync(State("20260101000001", MigrationStates.Applying), scope: null, Token);
        var replacement = State("20260101000001", next, error: next == MigrationStates.Failed ? "E11000 duplicate key" : null);

        await Store.SaveStateAsync(replacement, scope: null, Token);

        (await Store.GetStatesAsync(Token)).ShouldHaveSingleItem().ShouldBeEquivalentTo(replacement);
    }

    [Fact]
    public async Task Rolling_back_ends_by_deleting_the_state()
    {
        await Store.SaveStateAsync(State("20260101000001", MigrationStates.Applied), scope: null, Token);
        await Store.SaveStateAsync(State("20260101000002", MigrationStates.Applied), scope: null, Token);
        await Store.SaveStateAsync(State("20260101000002", MigrationStates.RollingBack), scope: null, Token);

        await Store.DeleteStateAsync("20260101000002", scope: null, Token);

        (await Store.GetStatesAsync(Token)).ShouldHaveSingleItem().Id.ShouldBe("20260101000001");
    }

    [Fact]
    public async Task Deleting_a_missing_state_changes_nothing()
    {
        await Store.SaveStateAsync(State("20260101000001", MigrationStates.Applied), scope: null, Token);

        await Store.DeleteStateAsync("20260101000002", scope: null, Token);

        (await Store.GetStatesAsync(Token)).ShouldHaveSingleItem().Id.ShouldBe("20260101000001");
    }

    [Fact]
    public async Task Writes_in_a_transaction_are_seen_once_it_commits()
    {
        await Store.SaveStateAsync(State("20260101000001", MigrationStates.Applied), scope: null, Token);
        await using var scope = await BeginAsync(transactional: true);

        await Store.SaveStateAsync(State("20260101000002", MigrationStates.Applied), scope, Token);
        await Store.DeleteStateAsync("20260101000001", scope, Token);
        await Store.AppendHistoryAsync(History("20260101000002", Monday), scope, Token);

        (await Store.GetStatesAsync(Token)).ShouldHaveSingleItem().Id.ShouldBe("20260101000001");
        (await Store.GetHistoryAsync(null, 10, Token)).ShouldBeEmpty();

        await scope.CommitAsync(Token);

        (await Store.GetStatesAsync(Token)).ShouldHaveSingleItem().Id.ShouldBe("20260101000002");
        (await Store.GetHistoryAsync(null, 10, Token)).ShouldHaveSingleItem().MigrationId.ShouldBe("20260101000002");
    }

    [Fact]
    public async Task Writes_in_a_transaction_that_isnt_committed_are_discarded()
    {
        await Store.SaveStateAsync(State("20260101000001", MigrationStates.Applied), scope: null, Token);

        await using (var scope = await BeginAsync(transactional: true))
        {
            await Store.SaveStateAsync(State("20260101000002", MigrationStates.Applied), scope, Token);
            await Store.DeleteStateAsync("20260101000001", scope, Token);
            await Store.AppendHistoryAsync(History("20260101000002", Monday), scope, Token);
        }

        (await Store.GetStatesAsync(Token)).ShouldHaveSingleItem().Id.ShouldBe("20260101000001");
        (await Store.GetHistoryAsync(null, 10, Token)).ShouldBeEmpty();
    }

    [Fact]
    public async Task In_a_transaction_a_migration_that_already_has_a_state_is_refused()
    {
        // A transactional migration's state is written with its changes; one already there means another run got there first.
        await Store.SaveStateAsync(State("20260101000001", MigrationStates.Applied), scope: null, Token);

        await Should.ThrowAsync<Exception>(async () =>
        {
            await using var scope = await BeginAsync(transactional: true);
            await Store.SaveStateAsync(State("20260101000001", MigrationStates.Applied, runId: "run-b"), scope, Token);
            await scope.CommitAsync(Token);
        });

        (await Store.GetStatesAsync(Token)).ShouldHaveSingleItem().RunId.ShouldBe("run-a");
    }

    [Fact]
    public async Task Writes_in_a_scope_that_isnt_a_transaction_are_made_at_once()
    {
        await using var scope = await BeginAsync(transactional: false);

        await Store.SaveStateAsync(State("20260101000001", MigrationStates.Applying), scope, Token);
        await Store.AppendHistoryAsync(History("20260101000001", Monday), scope, Token);

        (await Store.GetStatesAsync(Token)).ShouldHaveSingleItem();
        (await Store.GetHistoryAsync(null, 10, Token)).ShouldHaveSingleItem();
    }

    // History.

    [Fact]
    public async Task A_history_record_reads_back_as_it_was_appended()
    {
        var record = new HistoryRecord
        {
            MigrationId = "20260101000001",
            Name = "AddIndex",
            Kind = null,
            Event = HistoryEvents.Applied,
            Direction = "up",
            RunId = "run-a",
            Batch = 3,
            At = Monday,
            DurationMs = 1250,
            Checksum = "sha256:abc",
            Error = null,
            Host = "host-a",
        };
        var collection = new HistoryRecord
        {
            MigrationId = "orders",
            Name = "orders",
            Kind = "collection",
            Event = HistoryEvents.Failed,
            Direction = "up",
            RunId = "run-a",
            At = Monday.AddSeconds(1),
            Error = "Index build failed",
        };

        await Store.AppendHistoryAsync(record, scope: null, Token);
        await Store.AppendHistoryAsync(collection, scope: null, Token);

        var history = await Store.GetHistoryAsync(null, 10, Token);
        history.Count.ShouldBe(2);
        history[0].ShouldBeEquivalentTo(record);
        history[1].ShouldBeEquivalentTo(collection);
    }

    [Fact]
    public async Task History_reads_oldest_first_and_a_limit_keeps_the_newest()
    {
        for (var i = 1; i <= 5; i++)
        {
            await Store.AppendHistoryAsync(History($"2026010100000{i}", Monday.AddMinutes(i)), scope: null, Token);
        }

        (await Store.GetHistoryAsync(null, 3, Token)).Select(h => h.MigrationId)
            .ShouldBe(["20260101000003", "20260101000004", "20260101000005"]);
        (await Store.GetHistoryAsync(null, 10, Token)).Count.ShouldBe(5);
    }

    [Fact]
    public async Task History_at_the_same_time_reads_in_the_order_it_was_appended()
    {
        foreach (var id in new[] { "20260101000003", "20260101000001", "20260101000002" })
        {
            await Store.AppendHistoryAsync(History(id, Monday), scope: null, Token);
        }

        (await Store.GetHistoryAsync(null, 10, Token)).Select(h => h.MigrationId)
            .ShouldBe(["20260101000003", "20260101000001", "20260101000002"]);
        (await Store.GetHistoryAsync(null, 2, Token)).Select(h => h.MigrationId)
            .ShouldBe(["20260101000001", "20260101000002"]);
    }

    [Fact]
    public async Task History_reads_in_time_order_whatever_order_it_was_appended_in()
    {
        // Runs on machines whose clocks disagree append out of time order.
        await Store.AppendHistoryAsync(History("20260101000002", Monday.AddMinutes(2)), scope: null, Token);
        await Store.AppendHistoryAsync(History("20260101000001", Monday.AddMinutes(1)), scope: null, Token);
        await Store.AppendHistoryAsync(History("20260101000003", Monday.AddMinutes(3)), scope: null, Token);

        (await Store.GetHistoryAsync(null, 10, Token)).Select(h => h.MigrationId)
            .ShouldBe(["20260101000001", "20260101000002", "20260101000003"]);
        (await Store.GetHistoryAsync(null, 1, Token)).ShouldHaveSingleItem().MigrationId.ShouldBe("20260101000003");
    }

    [Fact]
    public async Task History_can_be_read_for_one_migration()
    {
        await Store.AppendHistoryAsync(History("20260101000001", Monday.AddMinutes(1), HistoryEvents.Applied), scope: null, Token);
        await Store.AppendHistoryAsync(History("20260101000002", Monday.AddMinutes(2), HistoryEvents.Applied), scope: null, Token);
        await Store.AppendHistoryAsync(History("20260101000001", Monday.AddMinutes(3), HistoryEvents.RolledBack), scope: null, Token);
        await Store.AppendHistoryAsync(History("20260101000001", Monday.AddMinutes(4), HistoryEvents.Applied), scope: null, Token);

        (await Store.GetHistoryAsync("20260101000001", 10, Token)).Select(h => h.Event)
            .ShouldBe([HistoryEvents.Applied, HistoryEvents.RolledBack, HistoryEvents.Applied]);
        (await Store.GetHistoryAsync("20260101000001", 1, Token)).ShouldHaveSingleItem().At.ShouldBe(Monday.AddMinutes(4));
        (await Store.GetHistoryAsync("20260101000009", 10, Token)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_ids_in_the_history_are_found_by_prefix()
    {
        foreach (var id in new[] { "20260101000001", "20260101000001", "20260102000001", "20260201000001", "2026.1", "orders" })
        {
            await Store.AppendHistoryAsync(History(id, Monday), scope: null, Token);
        }

        (await Store.GetHistoryIdsAsync("202601", Token)).ShouldBe(["20260101000001", "20260102000001"], ignoreOrder: true);
        (await Store.GetHistoryIdsAsync("2026.", Token)).ShouldBe(["2026.1"]);
        (await Store.GetHistoryIdsAsync("20260201000001", Token)).ShouldBe(["20260201000001"]);
        (await Store.GetHistoryIdsAsync("2027", Token)).ShouldBeEmpty();
    }

    // Collection definition states.

    [Fact]
    public async Task A_collection_state_reads_back_and_is_replaced()
    {
        (await Store.GetCollectionStatesAsync(Token)).ShouldBeEmpty();
        var first = new StoredCollectionState
        {
            Name = "orders",
            Source = "collections/orders.ts",
            Origin = "Shop.Migrations",
            Declaration = "sha256:one",
            ReconciledAt = Monday,
            RunId = "run-a",
            AppliedBy = new Provenance { Host = "host-a", User = "kevin", Library = "1.2.3", Driver = "3.5.0", Runtime = "10.0.1" },
        };
        await Store.SaveCollectionStateAsync(first, Token);
        (await Store.GetCollectionStatesAsync(Token)).ShouldHaveSingleItem().ShouldBeEquivalentTo(first);

        var second = new StoredCollectionState
        {
            Name = "orders",
            Source = "collections/orders.ts",
            Origin = "Shop.Migrations",
            Declaration = "sha256:two",
            PreviousDeclaration = "sha256:one",
            ReplacedAt = Monday.AddDays(1),
            ReconciledAt = Monday.AddDays(1),
            DurationMs = 420,
            RunId = "run-b",
            AppliedBy = new Provenance { Host = "host-b", User = "ci", Tool = "migrate-mongo/1.2.3", Library = "1.2.3", Driver = "3.5.0", Runtime = "10.0.1" },
            Hidden = new Dictionary<string, DateTime>(StringComparer.Ordinal) { ["status_1"] = Monday.AddHours(1) },
        };
        await Store.SaveCollectionStateAsync(second, Token);
        await Store.SaveCollectionStateAsync(new StoredCollectionState { Name = "users", Declaration = "sha256:users", ReconciledAt = Monday }, Token);

        var states = (await Store.GetCollectionStatesAsync(Token)).OrderBy(s => s.Name, StringComparer.Ordinal).ToList();
        states.Select(s => s.Name).ShouldBe(["orders", "users"]);
        states[0].ShouldBeEquivalentTo(second);
    }

    private static StoredMigrationState State(string id, string state, string runId = "run-a", string? error = null) => new()
    {
        Id = id,
        Name = "AddIndex",
        Source = "Migrations/20260101000001_AddIndex.cs",
        Origin = "Shop.Migrations",
        Checksum = "sha256:abc",
        State = state,
        Direction = state == MigrationStates.RollingBack ? "down" : "up",
        Batch = 2,
        Transactional = true,
        AppliedAt = state == MigrationStates.Applied ? Monday : null,
        UpdatedAt = Monday.AddSeconds(2),
        DurationMs = state == MigrationStates.Applying ? null : 1250,
        RunId = runId,
        Error = error,
        AppliedBy = new Provenance { Host = "host-a", User = "kevin", Tool = "migrate-mongo/1.2.3", Library = "1.2.3", Driver = "3.5.0", Runtime = "10.0.1" },
    };

    private static HistoryRecord History(string id, DateTime at, string historyEvent = HistoryEvents.Applied) => new()
    {
        MigrationId = id,
        Name = "AddIndex",
        Event = historyEvent,
        Direction = historyEvent == HistoryEvents.RolledBack ? "down" : "up",
        RunId = "run-a",
        Batch = 1,
        At = at,
    };
}
