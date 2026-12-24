namespace JobRadar.Api.Tests.Support;

/// <summary>
/// The real clock, except that a one-shot timer due within <see cref="MaxSkip"/> fires at once and moves this clock
/// forward by its due time, so a short wait (a fetcher's pacing between requests) passes on the clock without real
/// waiting. Longer timers (a fetch timeout) run on real time. Time read from it never goes backwards.
/// </summary>
public sealed class SkipAheadTimeProvider : TimeProvider
{
    private long _offsetTicks;

    /// <summary>The longest one-shot wait skipped instead of waited for.</summary>
    public TimeSpan MaxSkip { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How far this clock is ahead of the real one.</summary>
    public TimeSpan Skipped => TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Skipped;

    public override long GetTimestamp() =>
        System.GetTimestamp() + (long)(Skipped.Ticks * ((double)TimestampFrequency / TimeSpan.TicksPerSecond));

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        return new SkippingTimer(this, callback, state, dueTime, period);
    }

    private bool TrySkip(TimeSpan dueTime, TimeSpan period)
    {
        if (period != Timeout.InfiniteTimeSpan || dueTime < TimeSpan.Zero || dueTime > MaxSkip)
        {
            return false;
        }

        Interlocked.Add(ref _offsetTicks, dueTime.Ticks);
        return true;
    }

    /// <summary>Fires a skipped due time on the thread pool (never inside the caller), or defers to a real timer.</summary>
    private sealed class SkippingTimer : ITimer
    {
        private readonly SkipAheadTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private readonly object _gate = new();
        private ITimer? _real;
        private int _generation;
        private bool _disposed;

        public SkippingTimer(SkipAheadTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
            Change(dueTime, period);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }

                var generation = ++_generation;
                _real?.Dispose();
                _real = null;
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    return true;
                }

                if (_owner.TrySkip(dueTime, period))
                {
                    ThreadPool.QueueUserWorkItem(_ => Fire(generation));
                }
                else
                {
                    _real = System.CreateTimer(_callback, _state, dueTime, period);
                }

                return true;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _real?.Dispose();
                _real = null;
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        private void Fire(int generation)
        {
            lock (_gate)
            {
                if (_disposed || generation != _generation)
                {
                    return;
                }
            }

            _callback(_state);
        }
    }
}
