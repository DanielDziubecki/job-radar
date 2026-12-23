using System.Text.Json;
using System.Text.Json.Serialization;
using JobRadar.Core.Storage;

namespace JobRadar.Core.Ingestion;

/// <summary>What one criterion of a source filter is about.</summary>
public enum SourceCriterionKind
{
    /// <summary>The contract type, e.g. B2B.</summary>
    Contract,

    /// <summary>Remote, hybrid or office work.</summary>
    WorkMode,

    /// <summary>The lowest acceptable salary; carries a <see cref="SalaryFloor"/>.</summary>
    SalaryFloor,

    /// <summary>A technology or skill.</summary>
    Skill,

    /// <summary>A city, region or country.</summary>
    Location,

    /// <summary>The seniority level.</summary>
    Seniority,

    /// <summary>Any other wish the owner states.</summary>
    Other,
}

/// <summary>A salary floor: an amount greater than 0, an upper-case ISO 4217 currency code and the period it is paid for.</summary>
public sealed record SalaryFloor
{
    /// <summary>Creates a floor; throws <see cref="ArgumentException"/> when a rule is broken.</summary>
    public SalaryFloor(decimal amount, string currency, SalaryPeriod period)
    {
        if (amount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "The salary floor must be greater than 0.");
        }

        if (currency is null || currency.Length != 3 || !currency.All(c => c is >= 'A' and <= 'Z'))
        {
            throw new ArgumentException("The currency must be a three-letter upper-case ISO 4217 code.", nameof(currency));
        }

        if (!Enum.IsDefined(period))
        {
            throw new ArgumentOutOfRangeException(nameof(period), "Unknown salary period.");
        }

        Amount = amount;
        Currency = currency;
        Period = period;
    }

    /// <summary>The lowest acceptable amount.</summary>
    public decimal Amount { get; }

    /// <summary>The ISO 4217 currency code.</summary>
    public string Currency { get; }

    /// <summary>The period the amount is paid for.</summary>
    public SalaryPeriod Period { get; }
}

/// <summary>A value of the board's own search field for a criterion, and whether that field covers the criterion fully.</summary>
public sealed record BoardField
{
    /// <summary>Creates a board field; throws <see cref="ArgumentException"/> when the name or value is blank.</summary>
    public BoardField(string name, string value, bool coversFully)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Name = name;
        Value = value;
        CoversFully = coversFully;
    }

    /// <summary>The board's search field, e.g. <c>categories</c>.</summary>
    public string Name { get; }

    /// <summary>The value for that field.</summary>
    public string Value { get; }

    /// <summary>Whether a search on this field alone fulfils the criterion.</summary>
    public bool CoversFully { get; }
}

/// <summary>One criterion of a source filter.</summary>
public sealed record SourceCriterion
{
    /// <summary>
    /// Creates a criterion; throws <see cref="ArgumentException"/> when the id or description is blank, the kind is
    /// unknown, or the salary is missing on a <see cref="SourceCriterionKind.SalaryFloor"/> or present on another kind.
    /// </summary>
    public SourceCriterion(string id, SourceCriterionKind kind, string description, SalaryFloor? salary = null, BoardField? boardField = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), "Unknown criterion kind.");
        }

        if (kind == SourceCriterionKind.SalaryFloor && salary is null)
        {
            throw new ArgumentException("A salary floor criterion needs a salary.", nameof(salary));
        }

        if (kind != SourceCriterionKind.SalaryFloor && salary is not null)
        {
            throw new ArgumentException("Only a salary floor criterion carries a salary.", nameof(salary));
        }

        Id = id;
        Kind = kind;
        Description = description;
        Salary = salary;
        BoardField = boardField;
    }

    /// <summary>The stable id, unique within its <see cref="SourceCriteria"/>.</summary>
    public string Id { get; }

    /// <summary>What the criterion is about.</summary>
    public SourceCriterionKind Kind { get; }

    /// <summary>A short normalized description of the owner's meaning.</summary>
    public string Description { get; }

    /// <summary>The salary floor; set only on a <see cref="SourceCriterionKind.SalaryFloor"/>.</summary>
    public SalaryFloor? Salary { get; }

    /// <summary>The board's own search field value, when the board has one for this criterion.</summary>
    public BoardField? BoardField { get; }
}

/// <summary>The criteria of one source's filter, with a JSON round trip. Ids are unique.</summary>
public sealed class SourceCriteria : IEquatable<SourceCriteria>
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    /// <summary>Creates the criteria; throws <see cref="ArgumentException"/> on a null entry or a repeated id.</summary>
    public SourceCriteria(IEnumerable<SourceCriterion> criteria)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        var list = criteria.ToList();
        if (list.Any(c => c is null))
        {
            throw new ArgumentException("A criterion is missing.", nameof(criteria));
        }

        if (list.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != list.Count)
        {
            throw new ArgumentException("Criterion ids must be unique.", nameof(criteria));
        }

        Criteria = list.AsReadOnly();
    }

    /// <summary>The criteria, in order.</summary>
    public IReadOnlyList<SourceCriterion> Criteria { get; }

    /// <summary>
    /// The same criteria with every <see cref="SourceCriterion.BoardField"/> removed: what the criteria judge receives, so
    /// sources on different boards with one filter compare equal.
    /// </summary>
    public SourceCriteria WithoutBoardFields() =>
        new(Criteria.Select(c => new SourceCriterion(c.Id, c.Kind, c.Description, c.Salary)));

    /// <summary>The JSON form.</summary>
    public string ToJson() => JsonSerializer.Serialize(
        new CriteriaDto(Criteria.Select(c => (CriterionDto?)new CriterionDto(
            c.Id,
            c.Kind,
            c.Description,
            c.Salary is { } s ? new SalaryDto(s.Amount, s.Currency, s.Period) : null,
            c.BoardField is { } b ? new BoardFieldDto(b.Name, b.Value, b.CoversFully) : null)).ToList()),
        JsonOptions);

    /// <summary>Reads the JSON form; throws <see cref="FormatException"/> on malformed JSON or a broken domain rule.</summary>
    public static SourceCriteria FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            var dto = JsonSerializer.Deserialize<CriteriaDto>(json, JsonOptions)
                ?? throw new FormatException("The source criteria JSON is null.");
            if (dto.Criteria is null)
            {
                throw new FormatException("The source criteria JSON has no criteria list.");
            }

            return new SourceCriteria(dto.Criteria.Select(c => c is null
                ? throw new FormatException("A criterion is null.")
                : new SourceCriterion(
                    c.Id ?? string.Empty,
                    c.Kind ?? throw new FormatException("A criterion has no kind."),
                    c.Description ?? string.Empty,
                    c.Salary is { } s
                        ? new SalaryFloor(
                            s.Amount ?? throw new FormatException("A salary has no amount."),
                            s.Currency ?? string.Empty,
                            s.Period ?? throw new FormatException("A salary has no period."))
                        : null,
                    c.BoardField is { } b
                        ? new BoardField(b.Name ?? string.Empty, b.Value ?? string.Empty, b.CoversFully ?? throw new FormatException("A board field has no coversFully."))
                        : null)));
        }
        catch (JsonException)
        {
            throw new FormatException("The source criteria JSON is malformed.");
        }
        catch (ArgumentException)
        {
            throw new FormatException("The source criteria JSON breaks a domain rule.");
        }
    }

    /// <inheritdoc />
    public bool Equals(SourceCriteria? other) => other is not null && Criteria.SequenceEqual(other.Criteria);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as SourceCriteria);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var criterion in Criteria)
        {
            hash.Add(criterion);
        }

        return hash.ToHashCode();
    }

    private sealed record CriteriaDto(List<CriterionDto?>? Criteria);

    private sealed record CriterionDto(string? Id, SourceCriterionKind? Kind, string? Description, SalaryDto? Salary, BoardFieldDto? BoardField);

    private sealed record SalaryDto(decimal? Amount, string? Currency, SalaryPeriod? Period);

    private sealed record BoardFieldDto(string? Name, string? Value, bool? CoversFully);
}
