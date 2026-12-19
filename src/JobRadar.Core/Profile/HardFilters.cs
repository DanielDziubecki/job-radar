using System.Globalization;
using System.Text.Json;
using JobRadar.Core.Storage;

namespace JobRadar.Core.Profile;

/// <summary>A field of the hard-filter editor on /profile.</summary>
public enum HardFilterField
{
    /// <summary>Company names.</summary>
    Company,

    /// <summary>Seniority levels.</summary>
    Seniority,

    /// <summary>Contract types.</summary>
    ContractType,

    /// <summary>Work modes: remote, hybrid, office, on-site or onsite.</summary>
    WorkMode,

    /// <summary>Locations.</summary>
    Location,

    /// <summary>Required skills.</summary>
    Skill,

    /// <summary>The salary floor: amount, currency and period together.</summary>
    SalaryFloor,
}

/// <summary>Why a hard-filter field was refused: a fixed reason, never the submitted value.</summary>
public enum HardFilterError
{
    /// <summary>A value between two commas is empty (<see cref="ProfileParser.EmptyValueReason"/>).</summary>
    EmptyValue,

    /// <summary>A work mode other than remote, hybrid, office, on-site or onsite.</summary>
    UnknownWorkMode,

    /// <summary>Some but not all of amount, currency and period are filled.</summary>
    PartialSalaryFloor,

    /// <summary>The amount is not an invariant decimal of at least 0 (<see cref="ProfileParser.SalaryAmountReason"/>).</summary>
    SalaryAmount,

    /// <summary>The currency is not 3 ASCII letters (<see cref="ProfileParser.SalaryCurrencyReason"/>).</summary>
    SalaryCurrency,

    /// <summary>The period is not hour, day, month or year (<see cref="ProfileParser.SalaryPeriodReason"/>).</summary>
    SalaryPeriod,
}

/// <summary>The nine raw inputs of the hard-filter editor, as submitted (null or blank: no rule).</summary>
public sealed record HardFilterInput(
    string? Company = null,
    string? Seniority = null,
    string? ContractType = null,
    string? WorkMode = null,
    string? Location = null,
    string? Skill = null,
    string? SalaryAmount = null,
    string? SalaryCurrency = null,
    string? SalaryPeriod = null);

/// <summary>The outcome of <see cref="HardFilters.Validate"/>: the filters, or one fixed reason per refused field.</summary>
public sealed record HardFilterValidation(HardFilters? Filters, IReadOnlyDictionary<HardFilterField, HardFilterError> Errors)
{
    /// <summary>True when every field is valid.</summary>
    public bool IsValid => Filters is not null;
}

/// <summary>
/// The owner's structured hard filters (<c>owner_profile.hard_filters</c>): six value lists and an optional salary
/// floor, validated with <see cref="ProfileParser"/>'s deal-breaker rules. They become the run snapshot's deal-breakers
/// (<see cref="ToDealBreakers"/>), one per non-empty kind in the order company, seniority, contract-type, work-mode,
/// location, skill, salary-below, which <see cref="Ranking.HardFilter"/> applies unchanged. Stored as that list in
/// JSON: <c>[{"kind":"work-mode","values":["on-site"]},{"kind":"salary-below","amount":180.50,"period":"hour","currency":"PLN"}]</c>,
/// <c>[]</c> when there is none.
/// </summary>
public sealed record HardFilters(
    IReadOnlyList<string> Company,
    IReadOnlyList<string> Seniority,
    IReadOnlyList<string> ContractType,
    IReadOnlyList<string> WorkMode,
    IReadOnlyList<string> Location,
    IReadOnlyList<string> Skill,
    SalaryFloor? SalaryFloor)
{
    /// <summary>The work modes <see cref="Ranking.HardFilter"/> can match (case-insensitive, after trimming).</summary>
    public static readonly IReadOnlyList<string> WorkModes = ["remote", "hybrid", "office", "on-site", "onsite"];

    private static readonly DealBreakerKind[] ListKinds =
    [
        DealBreakerKind.Company, DealBreakerKind.Seniority, DealBreakerKind.ContractType,
        DealBreakerKind.WorkMode, DealBreakerKind.Location, DealBreakerKind.Skill,
    ];

    /// <summary>No rule of any kind.</summary>
    public static HardFilters None { get; } = new([], [], [], [], [], [], null);

    /// <summary>How many of the seven rules are set.</summary>
    public int RuleCount => ToDealBreakers().Count;

    /// <summary>The values of the list kind <paramref name="kind"/>.</summary>
    public IReadOnlyList<string> ValuesOf(DealBreakerKind kind) => kind switch
    {
        DealBreakerKind.Company => Company,
        DealBreakerKind.Seniority => Seniority,
        DealBreakerKind.ContractType => ContractType,
        DealBreakerKind.WorkMode => WorkMode,
        DealBreakerKind.Location => Location,
        DealBreakerKind.Skill => Skill,
        _ => [],
    };

    /// <summary>Validates the editor's inputs field by field; a refused field gets a fixed reason, never its value.</summary>
    public static HardFilterValidation Validate(HardFilterInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var errors = new Dictionary<HardFilterField, HardFilterError>();

        IReadOnlyList<string> List(HardFilterField field, string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return [];
            }

            if (!ProfileParser.TryParseValues(raw, out var values))
            {
                errors[field] = HardFilterError.EmptyValue;
                return [];
            }

            return values;
        }

        var company = List(HardFilterField.Company, input.Company);
        var seniority = List(HardFilterField.Seniority, input.Seniority);
        var contractType = List(HardFilterField.ContractType, input.ContractType);
        var workMode = List(HardFilterField.WorkMode, input.WorkMode);
        if (!errors.ContainsKey(HardFilterField.WorkMode)
            && workMode.Any(mode => !WorkModes.Contains(mode, StringComparer.OrdinalIgnoreCase)))
        {
            errors[HardFilterField.WorkMode] = HardFilterError.UnknownWorkMode;
        }

        var location = List(HardFilterField.Location, input.Location);
        var skill = List(HardFilterField.Skill, input.Skill);
        var floor = ValidateFloor(input, errors);
        return errors.Count > 0
            ? new HardFilterValidation(null, errors)
            : new HardFilterValidation(new HardFilters(company, seniority, contractType, workMode, location, skill, floor), errors);
    }

    /// <summary>One deal-breaker per non-empty kind, in the documented order.</summary>
    public IReadOnlyList<DealBreaker> ToDealBreakers()
    {
        var rules = ListKinds
            .Where(kind => ValuesOf(kind).Count > 0)
            .Select(kind => new DealBreaker(kind, ValuesOf(kind), null))
            .ToList();
        if (SalaryFloor is { } floor)
        {
            rules.Add(new DealBreaker(DealBreakerKind.SalaryBelow, [], floor));
        }

        return rules.AsReadOnly();
    }

    /// <summary>
    /// The stored JSON: the deal-breakers as an array, object keys in the order Postgres <c>jsonb</c> keeps them, so the
    /// version computed from what is written equals the one computed from what is read back.
    /// </summary>
    public string ToJson()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var rule in ToDealBreakers())
            {
                writer.WriteStartObject();
                writer.WriteString("kind", ProfileParser.KeyOf(rule.Kind));
                if (rule.SalaryFloor is { } floor)
                {
                    writer.WriteNumber("amount", floor.Amount);
                    writer.WriteString("period", ProfileParser.PeriodName(floor.Period));
                    writer.WriteString("currency", floor.Currency);
                }
                else
                {
                    writer.WriteStartArray("values");
                    foreach (var value in rule.Values)
                    {
                        writer.WriteStringValue(value);
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Reads the stored JSON written by <see cref="ToJson"/>; throws <see cref="JsonException"/> when it is not.</summary>
    public static HardFilters FromJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        using var document = JsonDocument.Parse(json);
        var lists = ListKinds.ToDictionary(kind => kind, _ => (IReadOnlyList<string>)[]);
        SalaryFloor? floor = null;
        foreach (var rule in document.RootElement.EnumerateArray())
        {
            if (!ProfileParser.TryParseKey(rule.GetProperty("kind").GetString() ?? string.Empty, out var kind))
            {
                throw new JsonException("Unknown hard-filter kind.");
            }

            if (kind == DealBreakerKind.SalaryBelow)
            {
                if (!ProfileParser.TryParsePeriod(rule.GetProperty("period").GetString() ?? string.Empty, out var period))
                {
                    throw new JsonException("Unknown salary period.");
                }

                floor = new SalaryFloor(rule.GetProperty("amount").GetDecimal(), rule.GetProperty("currency").GetString() ?? string.Empty, period);
            }
            else
            {
                lists[kind] = rule.GetProperty("values").EnumerateArray().Select(v => v.GetString() ?? string.Empty).ToList().AsReadOnly();
            }
        }

        return new HardFilters(
            lists[DealBreakerKind.Company], lists[DealBreakerKind.Seniority], lists[DealBreakerKind.ContractType],
            lists[DealBreakerKind.WorkMode], lists[DealBreakerKind.Location], lists[DealBreakerKind.Skill], floor);
    }

    /// <summary>The editor's inputs showing these filters: lists joined with ", ", the floor's amount invariant.</summary>
    public HardFilterInput ToInput() => new(
        Join(Company), Join(Seniority), Join(ContractType), Join(WorkMode), Join(Location), Join(Skill),
        SalaryFloor?.Amount.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
        SalaryFloor?.Currency ?? string.Empty,
        SalaryFloor is { } floor ? ProfileParser.PeriodName(floor.Period) : string.Empty);

    /// <summary>Equal when every list holds equal values in the same order and the floors are equal.</summary>
    public bool Equals(HardFilters? other) =>
        other is not null && ToDealBreakers().SequenceEqual(other.ToDealBreakers());

    /// <inheritdoc />
    public override int GetHashCode() => RuleCount;

    private static string Join(IReadOnlyList<string> values) => string.Join(", ", values);

    private static SalaryFloor? ValidateFloor(HardFilterInput input, Dictionary<HardFilterField, HardFilterError> errors)
    {
        var amount = input.SalaryAmount?.Trim() ?? string.Empty;
        var currency = input.SalaryCurrency?.Trim() ?? string.Empty;
        var period = input.SalaryPeriod?.Trim() ?? string.Empty;
        var filled = new[] { amount, currency, period }.Count(part => part.Length > 0);
        if (filled == 0)
        {
            return null;
        }

        if (filled < 3)
        {
            errors[HardFilterField.SalaryFloor] = HardFilterError.PartialSalaryFloor;
            return null;
        }

        if (!ProfileParser.TryParseAmount(amount, out var value))
        {
            errors[HardFilterField.SalaryFloor] = HardFilterError.SalaryAmount;
            return null;
        }

        if (!ProfileParser.TryParseCurrency(currency, out var code))
        {
            errors[HardFilterField.SalaryFloor] = HardFilterError.SalaryCurrency;
            return null;
        }

        if (!ProfileParser.TryParsePeriod(period, out var per))
        {
            errors[HardFilterField.SalaryFloor] = HardFilterError.SalaryPeriod;
            return null;
        }

        return new SalaryFloor(value, code, per);
    }
}
