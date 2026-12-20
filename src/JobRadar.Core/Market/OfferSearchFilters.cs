using JobRadar.Core.Storage;

namespace JobRadar.Core.Market;

/// <summary>The optional salary floor of an offer search: a minimum amount, its currency and the period it is paid for.</summary>
public sealed record SalaryFloor
{
    /// <summary>Creates a floor; the amount is at least 0 and the currency a three-letter code, like PLN.</summary>
    public SalaryFloor(decimal amount, string currency, SalaryPeriod period)
    {
        if (amount < 0)
        {
            throw new ArgumentException("The salary floor amount must be at least 0.", nameof(amount));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        if (currency.Length != 3 || !currency.All(char.IsAsciiLetter))
        {
            throw new ArgumentException("The currency must be a three-letter code, like PLN.", nameof(currency));
        }

        Amount = amount;
        Currency = currency;
        Period = period;
    }

    /// <summary>The minimum amount, at least 0.</summary>
    public decimal Amount { get; }

    /// <summary>The three-letter currency code, like PLN.</summary>
    public string Currency { get; }

    /// <summary>The period the amount is paid for.</summary>
    public SalaryPeriod Period { get; }
}

/// <summary>
/// The shared filters of a market-question offer search (#125, reused by the retriever and the SQL tools): a posted
/// date range, an optional salary floor, and locations, contract types and seniorities. An empty list means no filter.
/// Construction refuses a from date after the to date, a negative amount and a currency that is not three letters.
/// </summary>
public sealed record OfferSearchFilters
{
    /// <summary>Creates the filters; every part is optional and an omitted list means no filter.</summary>
    public OfferSearchFilters(
        DateOnly? postedFrom = null,
        DateOnly? postedTo = null,
        SalaryFloor? salaryFloor = null,
        IReadOnlyList<string>? locations = null,
        IReadOnlyList<string>? contractTypes = null,
        IReadOnlyList<string>? seniorities = null)
    {
        if (postedFrom > postedTo)
        {
            throw new ArgumentException("The posted-from date must not be after the posted-to date.", nameof(postedFrom));
        }

        PostedFrom = postedFrom;
        PostedTo = postedTo;
        SalaryFloor = salaryFloor;
        Locations = locations ?? [];
        ContractTypes = contractTypes ?? [];
        Seniorities = seniorities ?? [];
    }

    /// <summary>The earliest posted date to include, or null for no bound.</summary>
    public DateOnly? PostedFrom { get; }

    /// <summary>The latest posted date to include, or null for no bound.</summary>
    public DateOnly? PostedTo { get; }

    /// <summary>The minimum salary, or null for no floor.</summary>
    public SalaryFloor? SalaryFloor { get; }

    /// <summary>The locations to include; empty means no filter.</summary>
    public IReadOnlyList<string> Locations { get; }

    /// <summary>The contract types to include; empty means no filter.</summary>
    public IReadOnlyList<string> ContractTypes { get; }

    /// <summary>The seniorities to include; empty means no filter.</summary>
    public IReadOnlyList<string> Seniorities { get; }
}
