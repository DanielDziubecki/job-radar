namespace JobRadar.Core.Extraction;

/// <summary>
/// The spending limit of one extraction run, shared by its criteria-judge and extraction calls in flight together.
/// Before a call the run reserves the call's upper bound; the reported spend, the open reservations and that bound
/// together never go over <see cref="LimitUsd"/>. A reservation that only waits for calls in flight is held until one
/// settles; one that can't fit even then is refused, and the budget is <see cref="Stopped"/>. When the call returns, its reservation is
/// swapped for the cost the model reported (<see cref="Settle"/>), or released when it reported nothing
/// (<see cref="Release"/>). A bound of 0 (no price declared) is refused only once the reported spend has reached the
/// limit. Create a fresh one per run.
/// </summary>
public sealed class RunCostBudget(decimal limitUsd)
{
    private readonly Lock _gate = new();
    private decimal _reportedUsd;
    private decimal _reservedUsd;
    private bool _stopped;
    private TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The run's limit in USD.</summary>
    public decimal LimitUsd { get; } = limitUsd;

    /// <summary>True once a reservation was refused: the run starts no further call.</summary>
    public bool Stopped
    {
        get
        {
            lock (_gate)
            {
                return _stopped;
            }
        }
    }

    /// <summary>The reported USD settled so far.</summary>
    public decimal ReportedUsd
    {
        get
        {
            lock (_gate)
            {
                return _reportedUsd;
            }
        }
    }

    /// <summary>
    /// Reserves <paramref name="boundUsd"/> (at least 0) for one call. When it doesn't fit only because of calls still in
    /// flight, waits until one of them settles and tries again. Null, and the budget stopped, once it can't fit even with
    /// nothing in flight (the reported spend plus the bound is over the limit): the call must not start, and every later
    /// reservation is refused too.
    /// </summary>
    public async Task<Reservation?> TryReserveAsync(decimal boundUsd, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(boundUsd);
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (_stopped || _reportedUsd >= LimitUsd || _reportedUsd + boundUsd > LimitUsd)
                {
                    _stopped = true;
                    return null;
                }

                if (_reportedUsd + _reservedUsd + boundUsd <= LimitUsd)
                {
                    _reservedUsd += boundUsd;
                    return new Reservation(boundUsd);
                }

                changed = _settled.Task;
            }

            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Swaps <paramref name="reservation"/> for <paramref name="reportedUsd"/>, the cost the call reported.</summary>
    public void Settle(Reservation reservation, decimal reportedUsd)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        TaskCompletionSource settled;
        lock (_gate)
        {
            if (reservation.Closed)
            {
                return;
            }

            reservation.Closed = true;
            _reservedUsd -= reservation.BoundUsd;
            _reportedUsd += reportedUsd;
            settled = _settled;
            _settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        // Wakes every reservation waiting for room; each tries again under the lock.
        settled.TrySetResult();
    }

    /// <summary>Releases <paramref name="reservation"/> of a call that reported no cost (it failed, or the response had none).</summary>
    public void Release(Reservation reservation) => Settle(reservation, 0m);

    /// <summary>One call's open reservation.</summary>
    public sealed class Reservation
    {
        internal Reservation(decimal boundUsd) => BoundUsd = boundUsd;

        /// <summary>The reserved upper bound in USD.</summary>
        public decimal BoundUsd { get; }

        internal bool Closed { get; set; }
    }
}
