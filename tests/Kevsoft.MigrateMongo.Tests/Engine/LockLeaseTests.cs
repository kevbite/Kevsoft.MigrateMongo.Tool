using Kevsoft.MigrateMongo.Engine;
using Kevsoft.MigrateMongo.Protocol;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Engine;

public sealed class LockLeaseTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(3);

    private readonly ManualTime _time = new();
    private readonly RecordingSink _sink = new();
    private readonly FakeStore _store;

    public LockLeaseTests() => _store = new FakeStore(() => _time.GetUtcNow().UtcDateTime);

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private async Task<LockLease> AcquireAsync() =>
        (await LockLease.AcquireAsync(_store, "run-1", new EngineOptions { LockTtl = Ttl, LockWaitTimeout = TimeSpan.Zero }, _sink, _time, CancellationToken.None))!;

    /// <summary>Lets the heartbeat get to its next timer, then moves the clock on.</summary>
    private async Task AdvanceAsync(TimeSpan by)
    {
        await _time.WaitForTimersAsync();
        _time.Advance(by);
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        condition().ShouldBeTrue();
    }

    [Fact]
    public async Task Renews_the_lock_every_third_of_its_ttl()
    {
        var lease = await AcquireAsync();
        await using var disposeLease = lease;

        for (var i = 1; i <= 3; i++)
        {
            await AdvanceAsync(TimeSpan.FromSeconds(1));
            await EventuallyAsync(() => _store.Renewals == i);
        }

        _store.Lock!.ExpiresAt.ShouldBe(Now + Ttl);
        lease.Lost.IsCancellationRequested.ShouldBeFalse();
    }

    [Fact]
    public async Task A_renewal_that_never_answers_counts_as_lost_while_a_third_of_the_ttl_is_left()
    {
        _store.RenewOverride = _ => new TaskCompletionSource<bool>().Task;
        var lease = await AcquireAsync();
        await using var disposeLease = lease;

        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await EventuallyAsync(() => _store.Renewals == 1);
        await AdvanceAsync(TimeSpan.FromMilliseconds(900));
        lease.Lost.IsCancellationRequested.ShouldBeFalse();

        await AdvanceAsync(TimeSpan.FromMilliseconds(100));

        await EventuallyAsync(() => lease.Lost.IsCancellationRequested);
        _store.Lock!.ExpiresAt.ShouldBe(Now + TimeSpan.FromSeconds(1));
        _sink.Events.ShouldContain(e => e.Level == "error" && e.Message == "Couldn't renew the migration lock before it expires (no answer within 1s); cancelling.");
    }

    [Fact]
    public async Task A_failed_renewal_is_retried_sooner_and_the_lock_kept_when_that_works()
    {
        _store.RenewFailure = () => _store.Renewals == 1 ? new TimeoutException("blip") : null;
        var lease = await AcquireAsync();
        await using var disposeLease = lease;

        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await EventuallyAsync(() => _sink.Events.Any(e => e.Level == "warning"));
        await AdvanceAsync(TimeSpan.FromMilliseconds(500));
        await EventuallyAsync(() => _store.Renewals == 2);

        _store.Lock!.ExpiresAt.ShouldBe(Now + Ttl);
        lease.Lost.IsCancellationRequested.ShouldBeFalse();
        _sink.Events.ShouldContain(e => e.Level == "warning" && e.Message == "Couldn't renew the migration lock (blip); retrying.");
    }

    [Fact]
    public async Task Renewals_that_keep_failing_count_as_lost_while_a_third_of_the_ttl_is_left()
    {
        _store.RenewFailure = () => new TimeoutException("down");
        var lease = await AcquireAsync();
        await using var disposeLease = lease;

        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await EventuallyAsync(() => _store.Renewals == 1);
        await AdvanceAsync(TimeSpan.FromMilliseconds(500));
        await EventuallyAsync(() => _store.Renewals == 2);
        lease.Lost.IsCancellationRequested.ShouldBeFalse();

        await AdvanceAsync(TimeSpan.FromMilliseconds(500));

        await EventuallyAsync(() => lease.Lost.IsCancellationRequested);
        _store.Renewals.ShouldBe(2);
        _store.Lock!.ExpiresAt.ShouldBe(Now + TimeSpan.FromSeconds(1));
        _sink.Events.ShouldContain(e => e.Level == "error" && e.Message == "Couldn't renew the migration lock before it expires (down); cancelling.");
    }

    [Fact]
    public async Task A_renewal_another_run_has_taken_over_counts_as_lost_at_once()
    {
        var lease = await AcquireAsync();
        await using var disposeLease = lease;
        _store.Lock = new LockInfo { RunId = "other", ExpiresAt = Now.AddMinutes(5) };

        await AdvanceAsync(TimeSpan.FromSeconds(1));

        await EventuallyAsync(() => lease.Lost.IsCancellationRequested);
        _sink.Events.ShouldContain(e => e.Level == "error" && e.Message == "Lost the migration lock; cancelling.");
    }

    [Fact]
    public async Task Disposing_stops_the_heartbeat_and_releases_the_lock()
    {
        var lease = await AcquireAsync();

        await lease.DisposeAsync();
        _time.Advance(TimeSpan.FromSeconds(10));

        _store.Lock.ShouldBeNull();
        _store.ReleaseCount.ShouldBe(1);
        _store.Renewals.ShouldBe(0);
        _time.PendingTimers.ShouldBe(0);
    }

    [Fact]
    public async Task A_release_that_fails_is_reported_rather_than_thrown()
    {
        var lease = await AcquireAsync();
        _store.WriteFailure = write => write == "ReleaseLock" ? new TimeoutException("store unreachable") : null;

        await lease.DisposeAsync();

        _sink.Events.ShouldContain(e => e.Level == "warning" && e.Message == "Couldn't release the migration lock (store unreachable); it expires on its own within 3s.");
    }

    /// <summary>
    /// Losing the lock cancels the command's token, which runs the migration's cancellation callbacks: one that throws
    /// mustn't fault the heartbeat, which would make disposing throw before the lock was released.
    /// </summary>
    [Fact]
    public async Task A_cancellation_callback_that_throws_when_the_lock_is_lost_doesnt_stop_it_being_released()
    {
        _store.RenewOverride = _ => new TaskCompletionSource<bool>().Task;
        var lease = await AcquireAsync();
        lease.Lost.Register(() => throw new InvalidOperationException("callback failed"));

        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await EventuallyAsync(() => _store.Renewals == 1);
        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await EventuallyAsync(() => lease.Lost.IsCancellationRequested);

        await Should.NotThrowAsync(async () => await lease.DisposeAsync());
        _store.Lock.ShouldBeNull();
        _store.ReleaseCount.ShouldBe(1);
        _sink.Events.ShouldContain(e => e.Level == "error" && e.Message == "Couldn't renew the migration lock before it expires (no answer within 1s); cancelling.");
        _sink.Events.ShouldContain(e => e.Level == "warning" && e.Message == "A cancellation callback failed when the migration lock was lost (callback failed).");
    }

    [Fact]
    public async Task Gives_up_waiting_for_another_runs_lock_after_the_wait_timeout()
    {
        _store.Lock = new LockInfo { RunId = "other", Host = "elsewhere", ExpiresAt = Now.AddMinutes(5) };
        var options = new EngineOptions { LockTtl = Ttl, LockWaitTimeout = TimeSpan.FromSeconds(2), LockPollInterval = TimeSpan.FromSeconds(1) };

        var acquiring = LockLease.AcquireAsync(_store, "run-1", options, _sink, _time, CancellationToken.None);
        await AdvanceAsync(TimeSpan.FromSeconds(1));
        await AdvanceAsync(TimeSpan.FromSeconds(1));

        (await acquiring).ShouldBeNull();
        _sink.Events.Where(e => e.Type == "lockWaiting").ShouldHaveSingleItem();
    }

    /// <summary>
    /// Renewals are a third of the TTL apart from when each was sent, not from when it was answered: waiting a full third
    /// after a 600ms answer left the next renewal 400ms before the deadline, and the lease was lost to a working store.
    /// </summary>
    /// <remarks>
    /// The test answers each renewal itself, and only moves the clock once the heartbeat is waiting on the timer it's
    /// expected to be: the renewal's timeout while it's unanswered, then (once the answer is handled) the wait for the next.
    /// </remarks>
    [Fact]
    public async Task Renewals_that_answer_slowly_are_still_sent_a_third_of_the_ttl_apart()
    {
        var sent = new List<TimeSpan>();
        var answers = new List<TaskCompletionSource<bool>>();
        _store.RenewOverride = _ =>
        {
            var answer = new TaskCompletionSource<bool>();
            lock (answers)
            {
                sent.Add(_time.GetUtcNow() - ManualTime.Start);
                answers.Add(answer);
            }

            return answer.Task;
        };
        var lease = await AcquireAsync();
        await using var disposeLease = lease;

        for (var i = 1; i <= 9; i++)
        {
            // Waiting for the next renewal: 1s after the last was sent, which is 400ms after it was answered.
            await EventuallyAsync(() => _time.PendingTimers == 1);
            _time.Advance(i == 1 ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(400));
            await EventuallyAsync(() => _store.Renewals == i);

            // Waiting for the answer, with a timeout; it comes 600ms later.
            await EventuallyAsync(() => _time.PendingTimers == 1);
            _time.Advance(TimeSpan.FromMilliseconds(600));
            var created = _time.TimersCreated;
            TaskCompletionSource<bool> answer;
            lock (answers)
            {
                answer = answers[i - 1];
            }

            answer.SetResult(true);
            await EventuallyAsync(() => _time.TimersCreated > created && _time.PendingTimers == 1);
            lease.Lost.IsCancellationRequested.ShouldBeFalse(string.Join(" ", _sink.Events.Select(e => e.Message)));
        }

        sent.Select(t => t.TotalMilliseconds).ShouldBe([1000, 2000, 3000, 4000, 5000, 6000, 7000, 8000, 9000]);
        _sink.Events.ShouldNotContain(e => e.Level == "warning" || e.Level == "error");
    }
}
