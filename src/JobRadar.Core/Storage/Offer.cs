namespace JobRadar.Core.Storage;

/// <summary>The normalized extraction record of one raw offer.</summary>
public sealed class Offer
{
    /// <summary>Creates an offer with its required fields; everything else is optional.</summary>
    public Offer(string title, string url, long rawOfferId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        Title = title;
        Url = url;
        RawOfferId = rawOfferId;
    }

    /// <summary>The database key.</summary>
    public long Id { get; private set; }

    /// <summary>The raw offer this record was extracted from; at most one offer per raw offer.</summary>
    public long RawOfferId { get; private set; }

    /// <summary>The offer's title.</summary>
    public string Title { get; private set; }

    /// <summary>The offer's URL.</summary>
    public string Url { get; private set; }

    /// <summary>The hiring company.</summary>
    public string? Company { get; set; }

    /// <summary>The seniority level.</summary>
    public string? Seniority { get; set; }

    /// <summary>The contract types offered, in source order.</summary>
    public IList<string> ContractTypes { get; init; } = [];

    /// <summary>The salary ranges, in source order.</summary>
    public IList<SalaryRange> SalaryRanges { get; init; } = [];

    /// <summary>The work mode, e.g. remote, hybrid or office.</summary>
    public string? WorkMode { get; set; }

    /// <summary>The locations, in source order.</summary>
    public IList<string> Locations { get; init; } = [];

    /// <summary>The required skills, in source order.</summary>
    public IList<string> RequiredSkills { get; init; } = [];

    /// <summary>The nice-to-have skills, in source order.</summary>
    public IList<string> NiceToHaveSkills { get; init; } = [];

    /// <summary>The date the offer was posted.</summary>
    public DateOnly? PostedDate { get; set; }

    /// <summary>The group of duplicate offers this one belongs to, once deduplicated.</summary>
    public Guid? DedupGroupId { get; set; }
}
