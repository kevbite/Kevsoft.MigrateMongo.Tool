using System.Globalization;
using Kevsoft.MigrateMongo.Protocol;

namespace Kevsoft.MigrateMongo.Engine;

/// <summary>
/// The migration lock, held while one command runs: <see cref="AcquireAsync"/> takes it (waiting while another run holds
/// it), a heartbeat renews it every third of its TTL, and <see cref="DisposeAsync"/> stops the heartbeat and releases it.
/// </summary>
/// <remarks>
/// <para>
/// The store sets the lock's expiry to the TTL after it receives each renewal, so timing from when the last successful
/// renewal was sent is safe whatever the store's clock says. The lock counts as lost (<see cref="Lost"/>) once a third of
/// the TTL is all that's left of it: that's checked on the heartbeat's timer, and each renewal is given no longer than that,
/// so a renewal that fails, throws or never answers still leaves that third as a margin for the command to stop in before
/// another run could take the lock. Cancellation is cooperative, so that's only a margin: a migration outside a transaction
/// that ignores its token, or is slow to stop, can still be writing after another run takes over.
/// </para>
/// <para>
/// Renewals are sent a third of the TTL apart, timed from when each successful one was sent, so a store that's slow to
/// answer still gets a third of the TTL for every renewal. A renewal that fails is retried after half the usual wait; the
/// store saying the lock is someone else's loses it at once.
/// </para>
/// </remarks>
internal sealed class LockLease : IAsyncDisposable
{
    private readonly IMigrationStore _store;
    private readonly string _runId;
    private readonly TimeSpan _ttl;
    private readonly IMigrationEventSink _events;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _lost = new();
    private readonly CancellationTokenSource _finished = new();
    private readonly Task _heartbeat;

    // When the request behind the last successful renewal (or the acquisition) was sent, as a TimeProvider timestamp.
    private long _renewed;

    private LockLease(IMigrationStore store, string runId, TimeSpan ttl, IMigrationEventSink events, TimeProvider time, LockInfo held, long requested)
    {
        _store = store;
        _runId = runId;
        _ttl = ttl;
        _events = events;
        _time = time;
        Lock = held;
        _renewed = requested;
        _heartbeat = HeartbeatAsync();
    }

    /// <summary>The lock as it was taken.</summary>
    public LockInfo Lock { get; }

    /// <summary>Cancelled when the lock is lost, or is too close to expiring to be sure it's still held.</summary>
    public CancellationToken Lost => _lost.Token;

    /// <summary>
    /// Takes the lock, waiting (polling every <see cref="EngineOptions.LockPollInterval"/>) for up to
    /// <see cref="EngineOptions.LockWaitTimeout"/> while another run holds it.
    /// </summary>
    /// <returns>The lease, or null when the wait timed out.</returns>
    public static async Task<LockLease?> AcquireAsync(
        IMigrationStore store, string runId, EngineOptions options, IMigrationEventSink events, TimeProvider time, CancellationToken cancellationToken)
    {
        var waiting = time.GetTimestamp();
        string? reportedHolder = null;
        while (true)
        {
            var requested = time.GetTimestamp();
            if (await store.TryAcquireLockAsync(runId, options.Provenance.Host, options.LockTtl, cancellationToken).ConfigureAwait(false) is { } acquired)
            {
                events.OnEvent(new RunnerEvent { Type = EventTypes.LockAcquired, Message = $"Acquired lock (run {runId})." });
                return new LockLease(store, runId, options.LockTtl, events, time, acquired, requested);
            }

            if (time.GetElapsedTime(waiting) >= options.LockWaitTimeout)
            {
                return null;
            }

            var holder = await store.GetLockAsync(cancellationToken).ConfigureAwait(false);
            if (holder is not null && holder.RunId != reportedHolder)
            {
                reportedHolder = holder.RunId;
                events.OnEvent(new RunnerEvent
                {
                    Type = EventTypes.LockWaiting,
                    Message = $"Waiting for lock held by run {holder.RunId} ({holder.Host}), which expires at {holder.ExpiresAt:u}.",
                });
            }

            var remaining = options.LockWaitTimeout - time.GetElapsedTime(waiting);
            var delay = remaining < options.LockPollInterval ? remaining : options.LockPollInterval;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Stops the heartbeat and releases the lock. A release that fails (or doesn't answer within the TTL) is reported as a
    /// warning rather than thrown, so it can't replace what the command itself did or how it failed: the lock then expires
    /// on its own.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _finished.CancelAsync().ConfigureAwait(false);
        try
        {
            await _heartbeat.ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log("warning", $"The migration lock's heartbeat failed ({e.Message}).");
        }

        using var abandon = new CancellationTokenSource();
        Task? release = null;
        try
        {
            release = _store.ReleaseLockAsync(_runId, abandon.Token);
            await release.WaitAsync(_ttl, _time, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            var unanswered = release is { IsCompleted: false };
            if (unanswered)
            {
                await abandon.CancelAsync().ConfigureAwait(false);
            }

            var reason = unanswered ? $"no answer within {Seconds(_ttl)}" : e.Message;
            Log("warning", $"Couldn't release the migration lock ({reason}); it expires on its own within {Seconds(_ttl)}.");
        }

        _lost.Dispose();
        _finished.Dispose();
    }

    private async Task HeartbeatAsync()
    {
        var interval = _ttl / 3;
        var deadline = _ttl - interval;
        string? failure = null;
        while (true)
        {
            // The next renewal is due a third of the TTL after the last successful one was sent, however long that took to
            // answer: waiting a full third from the answer would leave a slow store less time each round. After a failure,
            // try again sooner, so there's time for another attempt before the deadline.
            var sinceRenewed = _time.GetElapsedTime(_renewed);
            var wait = Min(failure is null ? interval - sinceRenewed : interval / 2, deadline - sinceRenewed);
            try
            {
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, _time, _finished.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var left = deadline - _time.GetElapsedTime(_renewed);
            if (left <= TimeSpan.Zero)
            {
                await LoseAsync($"Couldn't renew the migration lock before it expires ({failure ?? "no renewal in time"}); cancelling.").ConfigureAwait(false);
                return;
            }

            var requested = _time.GetTimestamp();
            var timeout = Min(interval, left);
            using var abandon = CancellationTokenSource.CreateLinkedTokenSource(_finished.Token);
            Task<bool>? renewal = null;
            try
            {
                renewal = _store.RenewLockAsync(_runId, _ttl, abandon.Token);
                if (await renewal.WaitAsync(timeout, _time, _finished.Token).ConfigureAwait(false))
                {
                    _renewed = requested;
                    failure = null;
                    continue;
                }

                await LoseAsync("Lost the migration lock; cancelling.").ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (_finished.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // A renewal that doesn't answer in time is abandoned (cancelling what the store is doing) and counted as
                // failed: transient errors (elections, network blips) are retried until the deadline.
                var unanswered = renewal is { IsCompleted: false };
                if (unanswered)
                {
                    await abandon.CancelAsync().ConfigureAwait(false);
                    _ = renewal!.ContinueWith(
                        static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }

                failure = unanswered ? $"no answer within {Seconds(timeout)}" : e.Message;
                if (deadline - _time.GetElapsedTime(_renewed) > TimeSpan.Zero)
                {
                    Log("warning", $"Couldn't renew the migration lock ({failure}); retrying.");
                }
            }
        }
    }

    private async Task LoseAsync(string message)
    {
        Log("error", message);
        try
        {
            await _lost.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // Cancelling runs the command's (and the migration's) cancellation callbacks: one that throws is reported,
            // rather than faulting the heartbeat, which would stop the lock being released.
            var reason = e is AggregateException all ? string.Join("; ", all.Flatten().InnerExceptions.Select(i => i.Message)) : e.Message;
            Log("warning", $"A cancellation callback failed when the migration lock was lost ({reason}).");
        }
    }

    private void Log(string level, string message) =>
        _events.OnEvent(new RunnerEvent { Type = EventTypes.Log, Level = level, Message = message });

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static string Seconds(TimeSpan time) => $"{time.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)}s";
}
