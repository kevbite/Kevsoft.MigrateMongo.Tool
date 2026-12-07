namespace Kevsoft.MigrateMongo.Tests.Engine;

/// <summary>
/// A clock that only moves when <see cref="Advance"/> is called, firing the timers (<c>Task.Delay</c>, timeouts) that
/// fall due, in order. Code waiting on it runs on other threads, so tests wait for it to get to its next timer with
/// <see cref="WaitForTimersAsync"/> before moving the clock again.
/// </summary>
/// <remarks>
/// Not Microsoft.Extensions.TimeProvider.Testing's FakeTimeProvider, for two things it doesn't do: it moves the clock to
/// the end of an advance before firing the timers on the way, where this one shows each timer the time it fell due (the
/// lock heartbeat works out what's left of its lease from that); and it can't say when code on another thread has got
/// to its next timer, which these tests wait for before each advance.
/// </remarks>
internal sealed class ManualTime : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<Timer> _timers = [];
    private TimeSpan _elapsed;

    // Completed (and replaced) each time a timer starts waiting.
    private TaskCompletionSource _timerAdded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static DateTimeOffset Start { get; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return Start + _elapsed;
        }
    }

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _elapsed.Ticks;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>The timers waiting to fire.</summary>
    public int PendingTimers
    {
        get
        {
            lock (_gate)
            {
                return _timers.Count;
            }
        }
    }

    /// <summary>Moves the clock on, firing each timer that falls due at the time it was due.</summary>
    public void Advance(TimeSpan by)
    {
        TimeSpan end;
        lock (_gate)
        {
            end = _elapsed + by;
        }

        while (true)
        {
            Timer? next;
            lock (_gate)
            {
                next = _timers.Where(t => t.Due <= end).MinBy(t => t.Due);
                if (next is null)
                {
                    _elapsed = end;
                    return;
                }

                _elapsed = next.Due;
                _timers.Remove(next);
                if (next.Period > TimeSpan.Zero)
                {
                    next.Due += next.Period;
                    Add(next);
                }
            }

            next.Fire();
        }
    }

    /// <summary>
    /// Waits until at least <paramref name="count"/> timers are waiting to fire, or until <paramref name="unless"/>
    /// finishes, for code that stops using the clock once that happens.
    /// </summary>
    /// <returns>True when the timers are waiting, false when <paramref name="unless"/> finished first.</returns>
    public async Task<bool> WaitForTimersAsync(int count = 1, Task? unless = null)
    {
        // Not a delay: code that never gets to its next timer fails the test after this long rather than hanging it.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            Task added;
            lock (_gate)
            {
                if (_timers.Count >= count)
                {
                    return true;
                }

                added = _timerAdded.Task;
            }

            if (unless is { IsCompleted: true })
            {
                return false;
            }

            try
            {
                await (unless is null ? added : Task.WhenAny(added, unless)).WaitAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                throw new TimeoutException($"Expected {count} timer(s), but {PendingTimers} are waiting.");
            }
        }
    }

    // Called holding _gate.
    private void Add(Timer timer)
    {
        _timers.Add(timer);
        var added = _timerAdded;
        _timerAdded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        added.SetResult();
    }

    private sealed class Timer(ManualTime time, TimerCallback callback, object? state) : ITimer
    {
        public TimeSpan Due { get; set; }

        public TimeSpan Period { get; private set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (time._gate)
            {
                time._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    return true;
                }

                Due = time._elapsed + dueTime;
                Period = period == Timeout.InfiniteTimeSpan ? TimeSpan.Zero : period;
                time.Add(this);
                return true;
            }
        }

        public void Dispose()
        {
            lock (time._gate)
            {
                time._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
