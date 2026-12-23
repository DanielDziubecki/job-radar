using JobRadar.Core.Llm;
using Microsoft.Extensions.AI;

namespace JobRadar.Core.Ingestion;

/// <summary>
/// The cost cap of one board setup, shared by <see cref="BoardSetupAnalyzer"/> and <see cref="BoardTestRead"/>: at most
/// <see cref="MaxCalls"/> model calls, and no further call once the reported spend reaches <see cref="MaxUsd"/>. A
/// call's cost is known only after it returns, so one setup can go over <see cref="MaxUsd"/> by at most one call's cost.
/// A call that reports no cost counts as 0 USD but still as one call. Create a fresh one per setup.
/// </summary>
public sealed class BoardSetupBudget
{
    /// <summary>The fixed code a setup stops with when its next call would go over the cap.</summary>
    public const string CostLimitCode = "setup_cost_limit";

    private readonly Lock _gate = new();
    private int _calls;
    private decimal _spentUsd;

    private BoardSetupBudget(int maxCalls, decimal maxUsd)
    {
        MaxCalls = maxCalls;
        MaxUsd = maxUsd;
    }

    /// <summary>The most model calls of this setup.</summary>
    public int MaxCalls { get; }

    /// <summary>The reported USD at or above which this setup makes no further call.</summary>
    public decimal MaxUsd { get; }

    /// <summary>The model calls started so far.</summary>
    public int Calls
    {
        get
        {
            lock (_gate)
            {
                return _calls;
            }
        }
    }

    /// <summary>The reported USD spent so far.</summary>
    public decimal SpentUsd
    {
        get
        {
            lock (_gate)
            {
                return _spentUsd;
            }
        }
    }

    /// <summary>
    /// A fresh budget from <c>Llm:Limits:BoardSetup</c>. Throws <see cref="LlmNotConfiguredException"/> naming the
    /// setting when a cap is blank, malformed or out of range.
    /// </summary>
    public static BoardSetupBudget Create(LlmOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var caps = options.BoardSetupCaps();
        return new BoardSetupBudget(caps.MaxCalls, caps.MaxUsd);
    }

    /// <summary>Counts one call and returns true, or returns false (counting nothing) when the cap is reached.</summary>
    public bool TryStartCall()
    {
        lock (_gate)
        {
            if (_calls >= MaxCalls || _spentUsd >= MaxUsd)
            {
                return false;
            }

            _calls++;
            return true;
        }
    }

    /// <summary>Adds a call's reported cost; a negative value adds nothing.</summary>
    public void Record(decimal usd)
    {
        if (usd <= 0m)
        {
            return;
        }

        lock (_gate)
        {
            _spentUsd += usd;
        }
    }

    /// <summary>Adds the cost a chat response reported under <see cref="LlmUsage.CostKey"/>, if any.</summary>
    public void Record(ChatResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.AdditionalProperties?.TryGetValue(LlmUsage.CostKey, out var value) != true)
        {
            return;
        }

        decimal? usd = value switch
        {
            double d when double.IsFinite(d) && d < (double)decimal.MaxValue => (decimal)d,
            decimal m => m,
            float f when float.IsFinite(f) => (decimal)f,
            _ => null,
        };
        if (usd is { } amount)
        {
            Record(amount);
        }
    }

    /// <summary>The spend rounded to 4 decimal places, for telemetry.</summary>
    public decimal RoundedSpentUsd => Math.Round(SpentUsd, 4, MidpointRounding.AwayFromZero);
}
