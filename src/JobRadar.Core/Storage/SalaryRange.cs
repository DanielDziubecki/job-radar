namespace JobRadar.Core.Storage;

/// <summary>The period a salary amount is paid for.</summary>
public enum SalaryPeriod
{
    /// <summary>Per hour.</summary>
    Hour,

    /// <summary>Per day.</summary>
    Day,

    /// <summary>Per month.</summary>
    Month,

    /// <summary>Per year.</summary>
    Year,
}

/// <summary>One salary range of an offer, for one contract type.</summary>
public sealed class SalaryRange
{
    /// <summary>Creates a range; <paramref name="currency"/> is an ISO 4217 code and <paramref name="max"/> may be unknown.</summary>
    public SalaryRange(string contractType, decimal min, decimal? max, string currency, SalaryPeriod period)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contractType);
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        if (currency.Length != 3)
        {
            throw new ArgumentException("The currency must be a three-letter ISO 4217 code.", nameof(currency));
        }

        ContractType = contractType;
        Min = min;
        Max = max;
        Currency = currency;
        Period = period;
    }

    /// <summary>The database key.</summary>
    public long Id { get; private set; }

    /// <summary>The offer this range belongs to.</summary>
    public long OfferId { get; private set; }

    /// <summary>The range's place in its offer's list, from 0; set when the offer is saved.</summary>
    public int Position { get; internal set; }

    /// <summary>The contract type the range applies to, e.g. B2B or UoP.</summary>
    public string ContractType { get; private set; }

    /// <summary>The lower bound.</summary>
    public decimal Min { get; private set; }

    /// <summary>The upper bound, or null when the offer gives none.</summary>
    public decimal? Max { get; private set; }

    /// <summary>The ISO 4217 currency code.</summary>
    public string Currency { get; private set; }

    /// <summary>The period the amounts are paid for.</summary>
    public SalaryPeriod Period { get; private set; }
}
