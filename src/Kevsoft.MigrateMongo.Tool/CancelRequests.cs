namespace Kevsoft.MigrateMongo.Tool;

/// <summary>
/// The first interrupt asks for a graceful stop and a later one lets the process die. Interrupts arriving together
/// count as one: the npm launcher forwards SIGINT while a terminal Ctrl+C also reaches this process directly.
/// </summary>
internal sealed class CancelRequests(TimeSpan duplicateWindow, Func<TimeSpan> clock)
{
    private readonly Lock _gate = new();
    private int _count;
    private TimeSpan _lastCounted;

    public CancelRequests()
        : this(TimeSpan.FromMilliseconds(500), static () => TimeSpan.FromTicks(System.Diagnostics.Stopwatch.GetTimestamp() * TimeSpan.TicksPerSecond / System.Diagnostics.Stopwatch.Frequency))
    {
    }

    /// <summary>True when the request should be absorbed (graceful stop); false when the process should die.</summary>
    public bool Request(out bool first)
    {
        lock (_gate)
        {
            var now = clock();
            first = _count == 0;
            if (first)
            {
                _count = 1;
                _lastCounted = now;
                return true;
            }

            if (_count == 1 && now - _lastCounted < duplicateWindow)
            {
                return true;
            }

            _count++;
            return false;
        }
    }
}
