using Kevsoft.MigrateMongo.Engine;
using Kevsoft.MigrateMongo.Protocol;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Engine;

public sealed class MigrationEngineTests
{
    private readonly FakeStore _store = new();
    private readonly RecordingSink _sink = new();

    private MigrationEngine Engine(
        IEnumerable<MigrationDescriptor> migrations,
        FakeExecutor? executor = null,
        Action<EngineOptions>? configure = null)
    {
        var options = new EngineOptions
        {
            LockWaitTimeout = TimeSpan.Zero,
            Provenance = new Provenance { Host = "test-host", User = "tester", Library = "1.0.0", Driver = "3.5.0", Runtime = "10.0.0" },
        };
        configure?.Invoke(options);
        return new MigrationEngine(_store, executor ?? new FakeExecutor(), migrations, options, _sink);
    }

    /// <summary>
    /// What a long-running migration on a manual clock does: moves the clock on 100ms at a time, each time the lock's
    /// heartbeat is waiting on it, until <paramref name="until"/> is cancelled.
    /// </summary>
    private static async Task AdvanceUntilAsync(ManualTime time, CancellationToken until)
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = until.Register(cancelled.SetResult);
        while (await time.WaitForTimersAsync(unless: cancelled.Task))
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
        }
    }

    [Fact]
    public async Task Up_applies_pending_migrations_in_id_order_as_one_batch()
    {
        var executor = new FakeExecutor();
        var engine = Engine([Migrations.Create("20260101000002", "second"), Migrations.Create("20260101000001", "first")], executor);

        var result = await engine.UpAsync(null, CancellationToken.None);

        result.ExitCode.ShouldBe(0);
        result.Applied.ShouldBe(["20260101000001", "20260101000002"]);
        result.Batch.ShouldBe(1);
        executor.Calls.ShouldBe(["Up:20260101000001:tx", "Up:20260101000002:tx"]);
        _store.States.Keys.Order().ShouldBe(["20260101000001", "20260101000002"]);
        _store.States["20260101000001"].State.ShouldBe("applied");
        _store.States["20260101000001"].Batch.ShouldBe(1);
        _store.States["20260101000001"].Transactional.ShouldBeTrue();
        _store.States["20260101000001"].Checksum.ShouldBe("sha256:aaaa");
        _store.States["20260101000001"].AppliedBy.Host.ShouldBe("test-host");
        _store.History.Select(h => (h.MigrationId, h.Event)).ShouldBe([("20260101000001", "applied"), ("20260101000002", "applied")]);
        _store.Lock.ShouldBeNull();
        _store.ReleaseCount.ShouldBe(1);
    }

    [Fact]
    public async Task Up_uses_next_batch_number_for_later_runs()
    {
        await Engine([Migrations.Create("20260101000001", "first")]).UpAsync(null, CancellationToken.None);

        var result = await Engine([Migrations.Create("20260101000001", "first"), Migrations.Create("20260101000002", "second")])
            .UpAsync(null, CancellationToken.None);

        result.Applied.ShouldBe(["20260101000002"]);
        _store.States["20260101000002"].Batch.ShouldBe(2);
    }

    [Fact]
    public async Task Up_with_to_stops_after_the_given_migration()
    {
        var result = await Engine([
            Migrations.Create("20260101000001", "a"),
            Migrations.Create("20260101000002", "b"),
            Migrations.Create("20260101000003", "c"),
        ]).UpAsync("20260101000002", CancellationToken.None);

        result.Applied.ShouldBe(["20260101000001", "20260101000002"]);
        _store.States.ContainsKey("20260101000003").ShouldBeFalse();
    }

    [Fact]
    public async Task Up_with_nothing_pending_succeeds()
    {
        var result = await Engine([]).UpAsync(null, CancellationToken.None);

        result.ExitCode.ShouldBe(0);
        result.Applied.ShouldBeEmpty();
    }

    [Fact]
    public async Task Failing_non_transactional_migration_is_recorded_as_failed_and_blocks_later_runs()
    {
        var migrations = new[]
        {
            Migrations.Create("20260101000001", "ok", transaction: TransactionMode.Never),
            Migrations.Create("20260101000002", "boom", transaction: TransactionMode.Never, up: () => throw new InvalidOperationException("kaboom")),
            Migrations.Create("20260101000003", "never-run", transaction: TransactionMode.Never),
        };

        var result = await Engine(migrations).UpAsync(null, CancellationToken.None);

        result.ExitCode.ShouldBe(1);
        result.Applied.ShouldBe(["20260101000001"]);
        result.Message!.ShouldContain("kaboom");
        _store.States["20260101000002"].State.ShouldBe("failed");
        _store.States["20260101000002"].Error.ShouldBe("InvalidOperationException: kaboom");
        _store.States.ContainsKey("20260101000003").ShouldBeFalse();
        _store.History.Last().Event.ShouldBe("failed");
        _sink.Events.ShouldContain(e => e.Type == "migrationFailed" && e.MigrationId == "20260101000002");

        var again = await Engine(migrations).UpAsync(null, CancellationToken.None);
        again.ExitCode.ShouldBe(1);
        again.Issues!.ShouldContain(i => i.Kind == "blocked" && i.MigrationId == "20260101000002");
    }

    [Fact]
    public async Task Failing_transactional_migration_leaves_no_state()
    {
        var result = await Engine([Migrations.Create("20260101000001", "boom", up: () => throw new InvalidOperationException("kaboom"))])
            .UpAsync(null, CancellationToken.None);

        result.ExitCode.ShouldBe(1);
        _store.States.ShouldBeEmpty();
        _store.History.Single().Event.ShouldBe("failed");
        _store.History.Single().Error.ShouldBe("InvalidOperationException: kaboom");
    }

    [Fact]
    public async Task A_connection_string_in_a_migrations_error_is_shown_and_stored_without_its_password()
    {
        var result = await Engine([Migrations.Create("20260101000001", "boom", transaction: TransactionMode.Never,
                up: () => throw new InvalidOperationException("Couldn't copy to mongodb://deploy:s3cret@archive.internal/app."))])
            .UpAsync(null, CancellationToken.None);

        const string error = "InvalidOperationException: Couldn't copy to mongodb://<redacted>@archive.internal/app.";
        result.Message.ShouldBe($"Migration 20260101000001 boom failed: {error}");
        _store.States["20260101000001"].Error.ShouldBe(error);
        _store.History.Single().Error.ShouldBe(error);
        var failed = _sink.Events.Single(e => e.Type == "migrationFailed");
        failed.Error.ShouldBe(error);
        var details = failed.Details.ShouldNotBeNull();
        details.ShouldNotContain("s3cret");
        details.ShouldContain("mongodb://<redacted>@archive.internal/app.");
    }

    [Fact]
    public async Task Transactional_migration_is_not_committed_after_lock_loss()
    {
        var migration = Migrations.Create("20260101000001", "stale", up: () =>
        {
            _store.Lock = new LockInfo
            {
                RunId = "new-owner",
                AcquiredAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddMinutes(5),
            };
            return Task.CompletedTask;
        });

        var result = await Engine([migration]).UpAsync(null, CancellationToken.None);

        result.ExitCode.ShouldBe(ExitCodes.Failure);
        result.Message!.ShouldContain("The migration lock was lost");
        _store.States.ShouldBeEmpty();
        _store.History.Single().Event.ShouldBe("failed");
        _store.Lock!.RunId.ShouldBe("new-owner");
    }

    [Fact]
    public async Task Applying_a_migration_does_not_overwrite_state_created_by_another_run()
    {
        const string migrationId = "20260101000001";
        var migration = Migrations.Create(migrationId, "race", up: () =>
        {
            _store.States[migrationId] = new StoredMigrationState
            {
                Id = migrationId,
                State = MigrationStates.Applied,
                RunId = "new-owner",
                Batch = 7,
            };
            return Task.CompletedTask;
        });

        var result = await Engine([migration]).UpAsync(null, CancellationToken.None);

        result.ExitCode.ShouldBe(ExitCodes.Failure);
        _store.States[migrationId].RunId.ShouldBe("new-owner");
        _store.States[migrationId].Batch.ShouldBe(7);
    }

    [Fact]
    public async Task Non_transactional_migration_is_written_as_applying_before_it_runs()
    {
        string? stateDuringRun = null;
        var migration = Migrations.Create("20260101000001", "observe", transaction: TransactionMode.Never, up: () =>
        {
            stateDuringRun = _store.States["20260101000001"].State;
            return Task.CompletedTask;
        });

        await Engine([migration]).UpAsync(null, CancellationToken.None);

        stateDuringRun.ShouldBe("applying");
        _store.States["20260101000001"].State.ShouldBe("applied");
        _store.States["20260101000001"].Transactional.ShouldBeFalse();
    }

    [Fact]
    public async Task Transaction_auto_falls_back_to_no_transaction_when_unsupported()
    {
        var executor = new FakeExecutor(supportsTransactions: false);

        await Engine([Migrations.Create("20260101000001", "a")], executor).UpAsync(null, CancellationToken.None);

        executor.Calls.ShouldBe(["Up:20260101000001:notx"]);
    }

    [Fact]
    public async Task Transaction_always_fails_when_unsupported()
    {
        var executor = new FakeExecutor(supportsTransactions: false);

        var result = await Engine([Migrations.Create("20260101000001", "a", transaction: TransactionMode.Always)], executor)
            .UpAsync(null, CancellationToken.None);

        result.ExitCode.ShouldBe(1);
        executor.Calls.ShouldBeEmpty();
        result.Message!.ShouldContain("requires a transaction");
    }

    [Fact]
    public async Task Project_transaction_never_disables_transactions()
    {
        var executor = new FakeExecutor();

        await Engine([Migrations.Create("20260101000001", "a")], executor, o => o.Transaction = "never").UpAsync(null, CancellationToken.None);

        executor.Calls.ShouldBe(["Up:20260101000001:notx"]);
    }

    [Fact]
    public async Task Checksum_mismatch_fails_up_with_validation_exit_code()
    {
        await Engine([Migrations.Create("20260101000001", "a", checksum: "sha256:old")]).UpAsync(null, CancellationToken.None);

        var result = await Engine([Migrations.Create("20260101000001", "a", checksum: "sha256:new"), Migrations.Create("20260101000002", "b")])
            .UpAsync(null, CancellationToken.None);

        result.ExitCode.ShouldBe(4);
        result.Issues!.ShouldContain(i => i.Kind == "checksumMismatch" && i.MigrationId == "20260101000001");
        _store.States.ContainsKey("20260101000002").ShouldBeFalse();
    }

    [Fact]
    public async Task Checksum_mismatch_only_warns_when_configured()
    {
        await Engine([Migrations.Create("20260101000001", "a", checksum: "sha256:old")]).UpAsync(null, CancellationToken.None);

        var result = await Engine(
                [Migrations.Create("20260101000001", "a", checksum: "sha256:new"), Migrations.Create("20260101000002", "b")],
                configure: o => o.OnChecksumMismatch = "warn")
            .UpAsync(null, CancellationToken.None);

        result.ExitCode.ShouldBe(0);
        result.Applied.ShouldBe(["20260101000002"]);
        result.Issues!.Single().Severity.ShouldBe("warning");
    }

    [Fact]
    public async Task Out_of_order_pending_migration_fails_unless_allowed()
    {
        await Engine([Migrations.Create("20260101000002", "b")]).UpAsync(null, CancellationToken.None);
        var migrations = new[] { Migrations.Create("20260101000001", "a"), Migrations.Create("20260101000002", "b") };

        var refused = await Engine(migrations).UpAsync(null, CancellationToken.None);
        refused.ExitCode.ShouldBe(4);
        refused.Issues!.Single().Kind.ShouldBe("outOfOrder");

        var allowed = await Engine(migrations, configure: o => o.AllowOutOfOrder = true).UpAsync(null, CancellationToken.None);
        allowed.ExitCode.ShouldBe(0);
        allowed.Applied.ShouldBe(["20260101000001"]);
    }

    [Fact]
    public async Task State_written_by_a_newer_schema_version_is_refused()
    {
        _store.States["20260101000001"] = new StoredMigrationState { Id = "20260101000001", V = 2, State = "applied", Batch = 1 };

        var result = await Engine([Migrations.Create("20260101000001", "a")]).UpAsync(null, CancellationToken.None);

        result.ExitCode.ShouldBe(1);
        result.Issues!.ShouldContain(i => i.Kind == "unsupportedState");
    }

    [Theory]
    [InlineData("mark", "20260101000001", true)]
    [InlineData("mark", "20260101000001", false)]
    [InlineData("mark", "20260101000002", true)]
    [InlineData("baseline", "20260101000002", null)]
    public async Task Mark_and_baseline_refuse_to_write_while_state_from_a_newer_schema_version_exists(string command, string id, bool? applied)
    {
        _store.States["20260101000001"] = new StoredMigrationState { Id = "20260101000001", V = 2, State = "applied", Batch = 1 };
        var engine = Engine([Migrations.Create("20260101000001", "a"), Migrations.Create("20260101000002", "b")]);
        var arguments = command == "mark" ? new CommandArguments { Id = id, Applied = applied } : new CommandArguments { To = id };

        var result = await engine.ExecuteAsync(command, arguments, CancellationToken.None);

        result.ExitCode.ShouldBe(ExitCodes.Failure);
        result.Issues!.ShouldContain(i => i.Kind == "unsupportedState" && i.MigrationId == "20260101000001");
        _store.States.Values.Select(s => (s.Id, s.V)).ShouldBe([("20260101000001", 2)]);
        _store.History.ShouldBeEmpty();
        _store.Lock.ShouldBeNull();
    }

    [Fact]
    public async Task Up_times_out_when_another_run_holds_the_lock()
    {
        _store.Lock = new LockInfo { RunId = "other", Host = "other-host", AcquiredAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddMinutes(5) };

        var result = await Engine([Migrations.Create("20260101000001", "a")]).UpAsync(null, CancellationToken.None);

        result.ExitCode.ShouldBe(3);
        result.Lock!.RunId.ShouldBe("other");
        _store.States.ShouldBeEmpty();
        _store.Lock!.RunId.ShouldBe("other");
    }

    [Fact]
    public async Task History_rejects_a_limit_below_one()
    {
        var result = await Engine([]).HistoryAsync(null, 0, CancellationToken.None);

        result.ExitCode.ShouldBe(ExitCodes.Failure);
        result.Message.ShouldBe("--limit must be at least 1.");
    }

    [Fact]
    public async Task Cancelling_keeps_the_lock_until_a_running_migration_returns_and_records_what_it_did()
    {
        // On a manual clock: on a real one, a heartbeat timer held up by a busy machine could make the lock count as lost.
        var time = new ManualTime();
        var store = new FakeStore(() => time.GetUtcNow().UtcDateTime);
        using var cancellation = new CancellationTokenSource();
        var renewalsWhenCancelled = 0;
        var migrations = new[]
        {
            // Outside a transaction and ignoring its token: it keeps changing the database for 5 seconds after the cancel.
            Migrations.Create("20260101000001", "slow", transaction: TransactionMode.Never, up: async () =>
            {
                await cancellation.CancelAsync();
                renewalsWhenCancelled = store.Renewals;
                for (var i = 0; i < 50; i++)
                {
                    await time.WaitForTimersAsync();
                    time.Advance(TimeSpan.FromMilliseconds(100));
                }
            }),
            Migrations.Create("20260101000002", "next"),
        };
        var options = new EngineOptions { LockWaitTimeout = TimeSpan.Zero, LockTtl = TimeSpan.FromSeconds(3) };

        var result = await new MigrationEngine(store, new FakeExecutor(), migrations, options, _sink, time).UpAsync(null, cancellation.Token);

        result.ExitCode.ShouldBe(ExitCodes.Failure);
        result.Message.ShouldBe("Cancelled.");
        // The lock was renewed every second while the migration carried on, and released once the run stopped.
        (store.Renewals - renewalsWhenCancelled).ShouldBe(5);
        store.ReleaseCount.ShouldBe(1);
        // It finished, so it's recorded as applied rather than failed; the next one never started.
        store.States.Values.Select(s => (s.Id, s.State)).ShouldBe([("20260101000001", "applied")]);
        store.History.Select(h => (h.MigrationId, h.Event)).ShouldBe([("20260101000001", "applied")]);
    }

    [Fact]
    public async Task Cancelling_a_transactional_migration_before_it_commits_rolls_it_back()
    {
        using var cancellation = new CancellationTokenSource();
        var engine = Engine([Migrations.Create("20260101000001", "tx", up: () => cancellation.CancelAsync())]);

        var result = await engine.UpAsync(null, cancellation.Token);

        result.ExitCode.ShouldBe(ExitCodes.Failure);
        _store.States.ShouldBeEmpty();
        _store.History.Select(h => (h.MigrationId, h.Event, h.Error)).ShouldBe([("20260101000001", "failed", "The operation was cancelled.")]);
        _store.ReleaseCount.ShouldBe(1);
    }

    [Fact]
    public async Task Up_returns_a_failure_result_when_cancelled_before_initialization()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var result = await Engine([]).UpAsync(null, cancellation.Token);

        result.ExitCode.ShouldBe(ExitCodes.Failure);
        result.Message.ShouldBe("Cancelled.");
    }

    [Fact]
    public async Task A_failed_migration_reports_its_exception_with_the_stack_trace()
    {
        var failing = Migrations.Create("20260101000001", "broken", up: () => throw new InvalidOperationException("boom"));

        await Engine([failing]).UpAsync(null, CancellationToken.None);

        var failed = _sink.Events.Single(e => e.Type == EventTypes.MigrationFailed);
        failed.Error.ShouldBe("InvalidOperationException: boom");
        failed.Exception.ShouldBeOfType<InvalidOperationException>();
        failed.Details!.ShouldStartWith("System.InvalidOperationException: boom");
        failed.Details.ShouldContain(" at ");
        // The database keeps the short message.
        _store.History.Single().Error.ShouldBe("InvalidOperationException: boom");
    }

    [Theory]
    [InlineData("status")]
    [InlineData("validate")]
    [InlineData("history")]
    [InlineData("unlock")]
    public async Task Reading_commands_dont_create_indexes(string command)
    {
        var result = await Engine([Migrations.Create("20260101000001", "a")]).ExecuteAsync(command, new CommandArguments(), CancellationToken.None);

        result.ExitCode.ShouldBe(ExitCodes.Success);
        _store.InitializeCount.ShouldBe(0);
    }

    [Fact]
    public async Task Up_creates_the_indexes_before_writing()
    {
        await Engine([Migrations.Create("20260101000001", "a")]).UpAsync(null, CancellationToken.None);

        _store.InitializeCount.ShouldBe(1);
    }

    [Fact]
    public async Task Lock_expiry_follows_the_store_clock_not_this_machines()
    {
        var storeNow = new DateTime(2026, 10, 30, 12, 0, 0, DateTimeKind.Utc);
        var store = new FakeStore(() => storeNow);
        store.Lock = new LockInfo { RunId = "other", AcquiredAt = storeNow.AddMinutes(-1), ExpiresAt = storeNow.AddMinutes(4) };
        MigrationDescriptor[] migrations = [Migrations.Create("20260101000001", "a")];
        var options = new EngineOptions { LockWaitTimeout = TimeSpan.Zero };

        // This machine's clock is an hour ahead, but the lock hasn't expired as far as the store is concerned.
        var ahead = new MigrationEngine(store, new FakeExecutor(), migrations, options, _sink, new FixedTime(storeNow.AddHours(1)));
        (await ahead.UpAsync(null, CancellationToken.None)).ExitCode.ShouldBe(ExitCodes.LockTimeout);
        (await ahead.UnlockAsync(force: false, CancellationToken.None)).ExitCode.ShouldBe(ExitCodes.Failure);
        store.Lock!.RunId.ShouldBe("other");

        // Once it has expired by the store's clock, a machine whose clock is an hour behind takes it over.
        storeNow = storeNow.AddMinutes(5);
        var behind = new MigrationEngine(store, new FakeExecutor(), migrations, options, _sink, new FixedTime(storeNow.AddHours(-1)));
        (await behind.UpAsync(null, CancellationToken.None)).ExitCode.ShouldBe(ExitCodes.Success);
        store.States.Keys.ShouldBe(["20260101000001"]);
        store.Lock.ShouldBeNull();
    }

    [Fact]
    public async Task Up_takes_over_an_expired_lock()
    {
        _store.Lock = new LockInfo { RunId = "dead", AcquiredAt = DateTime.UtcNow.AddHours(-1), ExpiresAt = DateTime.UtcNow.AddMinutes(-1) };

        var result = await Engine([Migrations.Create("20260101000001", "a")]).UpAsync(null, CancellationToken.None);

        result.ExitCode.ShouldBe(0);
        _store.Lock.ShouldBeNull();
    }

    [Fact]
    public async Task Mark_without_applied_or_unapplied_fails_and_changes_nothing()
    {
        await Engine([Migrations.Create("20260101000001", "a")]).UpAsync(null, CancellationToken.None);

        var result = await Engine([Migrations.Create("20260101000001", "a")])
            .ExecuteAsync("mark", new CommandArguments { Id = "20260101000001" }, CancellationToken.None);

        result.ExitCode.ShouldBe(ExitCodes.Failure);
        _store.States["20260101000001"].State.ShouldBe("applied");
    }

    [Fact]
    public async Task Up_retries_a_failed_lock_renewal_and_still_releases_the_lock()
    {
        var time = new ManualTime();
        var store = new FakeStore(() => time.GetUtcNow().UtcDateTime);
        var renewals = 0;
        store.RenewFailure = () => Interlocked.Increment(ref renewals) == 1 ? new TimeoutException("blip") : null;
        var migrations = new[]
        {
            Migrations.Create("20260101000001", "slow", up: async () =>
            {
                // Three seconds pass while it runs.
                for (var i = 0; i < 30; i++)
                {
                    await time.WaitForTimersAsync();
                    time.Advance(TimeSpan.FromMilliseconds(100));
                }
            }),
        };
        var options = new EngineOptions { LockWaitTimeout = TimeSpan.Zero, LockTtl = TimeSpan.FromSeconds(3) };

        var result = await new MigrationEngine(store, new FakeExecutor(), migrations, options, _sink, time).UpAsync(null, CancellationToken.None);

        result.ExitCode.ShouldBe(0);
        // The renewal after 1s fails, the retry half a second later succeeds, and the next comes a second after that.
        renewals.ShouldBe(3);
        _sink.Events.ShouldContain(e => e.Level == "warning" && e.Message!.Contains("blip"));
        store.Lock.ShouldBeNull();
        store.ReleaseCount.ShouldBe(1);
    }

    [Fact]
    public async Task Up_cancels_when_the_lock_cannot_be_renewed_before_it_expires()
    {
        var time = new ManualTime();
        var store = new FakeStore(() => time.GetUtcNow().UtcDateTime) { RenewFailure = () => new TimeoutException("down") };
        var executor = new FakeExecutor();
        var migrations = new[]
        {
            // Time passes while it runs, until the lock is lost (every renewal fails), which cancels its token. It
            // doesn't throw: it returns as if it had finished.
            Migrations.Create("20260101000001", "slow", upWithToken: lockLost => AdvanceUntilAsync(time, lockLost)),
            Migrations.Create("20260101000002", "next"),
        };
        var options = new EngineOptions { LockWaitTimeout = TimeSpan.Zero, LockTtl = TimeSpan.FromSeconds(3) };

        var result = await new MigrationEngine(store, executor, migrations, options, _sink, time).UpAsync(null, CancellationToken.None);

        _sink.Events.ShouldContain(e => e.Level == "error" && e.Message!.Contains("Couldn't renew the migration lock"));
        executor.Calls.ShouldNotContain(c => c.Contains("20260101000002"));
        result.ExitCode.ShouldNotBe(0);
        store.ReleaseCount.ShouldBe(1);
    }

    [Fact]
    public void Ids_whose_numbers_differ_in_length_are_rejected_rather_than_run_out_of_order()
    {
        // As text, which is how ids are ordered, 10 comes before 9.
        var error = Should.Throw<InvalidOperationException>(() => Engine([
            Migrations.Create("10", "add-x"),
            Migrations.Create("9", "add-y"),
            Migrations.Create("11", "add-z"),
        ]));

        error.Message.ShouldBe(
            "Migration ids '9' (Test.add-y) and '10' (Test.add-x) start with numbers of different lengths, so they wouldn't run in " +
            "number order: ids are ordered as text, where '10' comes before '9'. Give every migration id the same number of " +
            "digits (09 rather than 9), as the timestamps 'migrate-mongo create' makes do.");
    }

    [Fact]
    public async Task Ids_of_one_length_run_in_number_order()
    {
        var executor = new FakeExecutor();

        await Engine([Migrations.Create("10", "b"), Migrations.Create("09", "a"), Migrations.Create("v2", "c"), Migrations.Create("v10", "d")], executor)
            .UpAsync(null, CancellationToken.None);

        executor.Calls.ShouldBe(["Up:09:tx", "Up:10:tx", "Up:v10:tx", "Up:v2:tx"]);
    }

    [Fact]
    public async Task Up_stops_before_the_lock_expires_when_a_renewal_never_answers()
    {
        var time = new ManualTime();
        var store = new FakeStore(() => time.GetUtcNow().UtcDateTime) { RenewOverride = _ => new TaskCompletionSource<bool>().Task };
        var executor = new FakeExecutor();
        DateTime? expiresWhenLost = null;
        var migrations = new[]
        {
            Migrations.Create("20260101000001", "slow", transaction: TransactionMode.Never, upWithToken: async lockLost =>
            {
                // Time passes while this runs, until the lock counts as lost (the renewal sent after a second never
                // answers), which cancels its token.
                await AdvanceUntilAsync(time, lockLost);
                expiresWhenLost = store.Lock?.ExpiresAt;
            }),
            Migrations.Create("20260101000002", "next", transaction: TransactionMode.Never),
        };
        var options = new EngineOptions { LockWaitTimeout = TimeSpan.Zero, LockTtl = TimeSpan.FromSeconds(3) };

        var result = await new MigrationEngine(store, executor, migrations, options, _sink, time).UpAsync(null, CancellationToken.None);

        _sink.Events.ShouldContain(e => e.Level == "error" && e.Message!.Contains("Couldn't renew the migration lock before it expires"));
        // The run was told while the lock was still its own, and didn't start the next migration.
        expiresWhenLost.ShouldNotBeNull();
        expiresWhenLost.Value.ShouldBeGreaterThan(time.GetUtcNow().UtcDateTime);
        executor.Calls.ShouldBe(["Up:20260101000001:notx"]);
        result.ExitCode.ShouldBe(ExitCodes.Failure);
    }

    [Fact]
    public async Task A_lock_release_that_fails_doesnt_replace_a_migrations_failure()
    {
        _store.WriteFailure = write => write == "ReleaseLock" ? new TimeoutException("store unreachable") : null;

        var result = await Engine([Migrations.Create("20260101000001", "boom", up: () => throw new InvalidOperationException("kaboom"))])
            .UpAsync(null, CancellationToken.None);

        result.ExitCode.ShouldBe(ExitCodes.Failure);
        result.Message!.ShouldContain("kaboom");
        _sink.Events.ShouldContain(e => e.Level == "warning" && e.Message!.Contains("Couldn't release the migration lock") && e.Message.Contains("store unreachable"));
    }

    [Fact]
    public async Task A_lock_release_that_fails_doesnt_fail_a_run_that_succeeded()
    {
        _store.WriteFailure = write => write == "ReleaseLock" ? new TimeoutException("store unreachable") : null;

        var result = await Engine([Migrations.Create("20260101000001", "a")]).UpAsync(null, CancellationToken.None);

        result.ExitCode.ShouldBe(0);
        result.Applied.ShouldBe(["20260101000001"]);
        _sink.Events.ShouldContain(e => e.Level == "warning" && e.Message!.Contains("Couldn't release the migration lock"));
    }

    [Theory]
    [InlineData(TransactionMode.Never, "up")]
    [InlineData(TransactionMode.Auto, "up")]
    [InlineData(TransactionMode.Never, "down")]
    [InlineData(TransactionMode.Auto, "down")]
    public async Task Recording_a_failure_that_fails_doesnt_replace_the_migrations_error(TransactionMode transaction, string direction)
    {
        var migration = Migrations.Create("20260101000001", "boom", transaction: transaction,
            up: direction == "up" ? () => throw new InvalidOperationException("kaboom") : null,
            down: direction == "down" ? () => throw new InvalidOperationException("kaboom") : null);
        if (direction == "down")
        {
            (await Engine([migration]).UpAsync(null, CancellationToken.None)).ExitCode.ShouldBe(0);
        }

        _store.WriteFailure = write => write is "SaveState:failed" or "AppendHistory:failed" ? new TimeoutException("store unreachable") : null;

        var engine = Engine([migration]);
        var result = direction == "up"
            ? await engine.UpAsync(null, CancellationToken.None)
            : await engine.DownAsync(new CommandArguments(), CancellationToken.None);

        result.ExitCode.ShouldBe(ExitCodes.Failure);
        result.Message!.ShouldContain("kaboom");
        _sink.Events.ShouldContain(e => e.Type == "migrationFailed" && e.Error!.Contains("kaboom"));
        _sink.Events.ShouldContain(e => e.Level == "error" && e.Message!.Contains("Couldn't record that migration 20260101000001 boom failed") && e.Message.Contains("store unreachable"));
        _store.Lock.ShouldBeNull();
    }

    [Fact]
    public async Task Down_rolls_back_the_last_migration_by_default()
    {
        var executor = new FakeExecutor();
        var migrations = new[] { Migrations.Create("20260101000001", "a"), Migrations.Create("20260101000002", "b") };
        await Engine(migrations).UpAsync(null, CancellationToken.None);

        var result = await Engine(migrations, executor).DownAsync(new CommandArguments(), CancellationToken.None);

        result.ExitCode.ShouldBe(0);
        result.RolledBack.ShouldBe(["20260101000002"]);
        executor.Calls.ShouldBe(["Down:20260101000002:tx"]);
        _store.States.Keys.ShouldBe(["20260101000001"]);
        _store.History.Last().Event.ShouldBe("rolledBack");
    }

    [Fact]
    public async Task Down_batch_rolls_back_the_whole_last_batch_newest_first()
    {
        var first = new[] { Migrations.Create("20260101000001", "a") };
        var all = first.Concat([Migrations.Create("20260101000002", "b"), Migrations.Create("20260101000003", "c")]).ToArray();
        await Engine(first).UpAsync(null, CancellationToken.None);
        await Engine(all).UpAsync(null, CancellationToken.None);
        var executor = new FakeExecutor();

        var result = await Engine(all, executor).DownAsync(new CommandArguments { Batch = true }, CancellationToken.None);

        result.RolledBack.ShouldBe(["20260101000003", "20260101000002"]);
        executor.Calls.ShouldBe(["Down:20260101000003:tx", "Down:20260101000002:tx"]);
        _store.States.Keys.ShouldBe(["20260101000001"]);
    }

    [Fact]
    public async Task Down_to_rolls_back_everything_after_the_given_id()
    {
        var all = new[] { Migrations.Create("20260101000001", "a"), Migrations.Create("20260101000002", "b"), Migrations.Create("20260101000003", "c") };
        await Engine(all).UpAsync(null, CancellationToken.None);

        var result = await Engine(all).DownAsync(new CommandArguments { To = "20260101000001" }, CancellationToken.None);

        result.RolledBack.ShouldBe(["20260101000003", "20260101000002"]);
        _store.States.Keys.ShouldBe(["20260101000001"]);
    }

    [Fact]
    public async Task Down_count_rolls_back_that_many()
    {
        var all = new[] { Migrations.Create("20260101000001", "a"), Migrations.Create("20260101000002", "b"), Migrations.Create("20260101000003", "c") };
        await Engine(all).UpAsync(null, CancellationToken.None);

        var result = await Engine(all).DownAsync(new CommandArguments { Count = 2 }, CancellationToken.None);

        result.RolledBack.ShouldBe(["20260101000003", "20260101000002"]);
    }

    [Fact]
    public async Task Failing_non_transactional_down_marks_the_migration_failed()
    {
        var ok = Migrations.Create("20260101000001", "a", transaction: TransactionMode.Never);
        await Engine([ok]).UpAsync(null, CancellationToken.None);
        var failingDown = Migrations.Create("20260101000001", "a", transaction: TransactionMode.Never, down: () => throw new InvalidOperationException("nope"));

        var result = await Engine([failingDown]).DownAsync(new CommandArguments(), CancellationToken.None);

        result.ExitCode.ShouldBe(1);
        _store.States["20260101000001"].State.ShouldBe("failed");
        _store.States["20260101000001"].Direction.ShouldBe("down");
    }

    [Fact]
    public async Task Failing_transactional_down_keeps_the_migration_applied()
    {
        await Engine([Migrations.Create("20260101000001", "a")]).UpAsync(null, CancellationToken.None);
        var failingDown = Migrations.Create("20260101000001", "a", down: () => throw new InvalidOperationException("nope"));

        var result = await Engine([failingDown]).DownAsync(new CommandArguments(), CancellationToken.None);

        result.ExitCode.ShouldBe(1);
        _store.States["20260101000001"].State.ShouldBe("applied");
    }

    [Fact]
    public async Task Plan_reports_pending_work_with_exit_code_2_without_changing_anything()
    {
        var executor = new FakeExecutor();
        var result = await Engine([Migrations.Create("20260101000001", "a"), Migrations.Create("20260101000002", "b", transaction: TransactionMode.Never)], executor)
            .PlanAsync(CancellationToken.None);

        result.ExitCode.ShouldBe(2);
        result.Batch.ShouldBe(1);
        result.Plan!.Select(p => (p.Id, p.Transactional)).ShouldBe([("20260101000001", true), ("20260101000002", false)]);
        executor.Calls.ShouldBeEmpty();
        _store.States.ShouldBeEmpty();
        _store.Lock.ShouldBeNull();
    }

    [Fact]
    public async Task Status_lists_code_and_database_migrations()
    {
        await Engine([Migrations.Create("20260101000001", "a"), Migrations.Create("20260101000002", "removed")]).UpAsync(null, CancellationToken.None);

        var result = await Engine([Migrations.Create("20260101000001", "a", checksum: "sha256:changed"), Migrations.Create("20260101000003", "c")])
            .StatusAsync(check: true, CancellationToken.None);

        result.ExitCode.ShouldBe(2);
        result.Migrations!.Select(m => (m.Id, m.State, m.InCode, m.ChecksumMismatch)).ShouldBe([
            ("20260101000001", "applied", true, true),
            ("20260101000002", "applied", false, false),
            ("20260101000003", "pending", true, false),
        ]);
    }

    [Fact]
    public async Task Validate_reports_missing_migrations()
    {
        await Engine([Migrations.Create("20260101000001", "a")]).UpAsync(null, CancellationToken.None);

        var result = await Engine([]).ValidateAsync(CancellationToken.None);

        result.ExitCode.ShouldBe(4);
        result.Issues!.Single().Kind.ShouldBe("missing");
    }

    [Fact]
    public async Task Mark_applied_resolves_a_failed_migration_and_accepts_its_checksum()
    {
        var failing = Migrations.Create("20260101000001", "a", transaction: TransactionMode.Never, up: () => throw new InvalidOperationException("x"));
        await Engine([failing]).UpAsync(null, CancellationToken.None);

        var result = await Engine([Migrations.Create("20260101000001", "a", checksum: "sha256:fixed")]).MarkAsync("20260101000001", true, CancellationToken.None);

        result.ExitCode.ShouldBe(0);
        _store.States["20260101000001"].State.ShouldBe("applied");
        _store.States["20260101000001"].Checksum.ShouldBe("sha256:fixed");
        _store.States["20260101000001"].Error.ShouldBeNull();
        _store.History.Last().Event.ShouldBe("markedApplied");
    }

    [Fact]
    public async Task Mark_unapplied_removes_state_so_it_runs_again()
    {
        var migration = Migrations.Create("20260101000001", "a");
        await Engine([migration]).UpAsync(null, CancellationToken.None);

        await Engine([migration]).MarkAsync("20260101000001", false, CancellationToken.None);

        _store.States.ShouldBeEmpty();
        _store.History.Last().Event.ShouldBe("markedUnapplied");
        (await Engine([migration]).UpAsync(null, CancellationToken.None)).Applied.ShouldBe(["20260101000001"]);
    }

    [Fact]
    public async Task Baseline_records_migrations_as_applied_without_running_them()
    {
        var executor = new FakeExecutor();
        var all = new[] { Migrations.Create("20260101000001", "a"), Migrations.Create("20260101000002", "b"), Migrations.Create("20260101000003", "c") };

        var result = await Engine(all, executor).BaselineAsync("20260101000002", CancellationToken.None);

        result.Applied.ShouldBe(["20260101000001", "20260101000002"]);
        executor.Calls.ShouldBeEmpty();
        _store.States.Values.Select(s => (s.Id, s.State, s.Batch)).OrderBy(s => s.Id).ShouldBe([("20260101000001", "applied", 1), ("20260101000002", "applied", 1)]);
        _store.History.Select(h => h.Event).ShouldBe(["baselined", "baselined"]);
    }

    [Fact]
    public async Task Unlock_refuses_an_unexpired_lock_unless_forced()
    {
        _store.Lock = new LockInfo { RunId = "other", AcquiredAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddMinutes(5) };

        (await Engine([]).UnlockAsync(force: false, CancellationToken.None)).ExitCode.ShouldBe(1);
        _store.Lock.ShouldNotBeNull();

        (await Engine([]).UnlockAsync(force: true, CancellationToken.None)).ExitCode.ShouldBe(0);
        _store.Lock.ShouldBeNull();
    }

    [Fact]
    public async Task Unlock_removes_an_expired_lock()
    {
        _store.Lock = new LockInfo { RunId = "dead", AcquiredAt = DateTime.UtcNow.AddHours(-1), ExpiresAt = DateTime.UtcNow.AddMinutes(-1) };

        (await Engine([]).UnlockAsync(force: false, CancellationToken.None)).ExitCode.ShouldBe(0);
        _store.Lock.ShouldBeNull();
    }

    [Fact]
    public void Duplicate_migration_ids_are_rejected()
    {
        Should.Throw<InvalidOperationException>(() => Engine([Migrations.Create("20260101000001", "a"), Migrations.Create("20260101000001", "b")]));
    }
}
