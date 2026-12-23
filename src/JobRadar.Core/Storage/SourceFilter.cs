using System.Text.Json;
using System.Text.Json.Nodes;
using JobRadar.Core.Ingestion;

namespace JobRadar.Core.Storage;

/// <summary>
/// A saved filter (<c>source_filters</c>) that any number of managed sources can point to: a name (not unique), the
/// owner's sentence and its confirmed criteria without board fields. The criteria are stored in one form, the
/// <see cref="SourceCriteria"/> JSON with no <c>boardField</c> key, so equal criteria compare equal as JSON.
/// </summary>
public sealed class SourceFilter
{
    /// <summary>The longest name, in .NET characters; the same as a source's display name.</summary>
    public const int MaxNameLength = OfferSource.MaxDisplayNameLength;

    private SourceFilter()
    {
        Name = string.Empty;
        Sentence = string.Empty;
        Criteria = string.Empty;
    }

    /// <summary>
    /// Creates a saved filter. Throws an <see cref="ArgumentException"/> when the name is blank or longer than
    /// <see cref="MaxNameLength"/>, the sentence is blank, or the criteria are not valid <see cref="SourceCriteria"/>
    /// JSON or carry a board field. <paramref name="createdAt"/> must be in UTC.
    /// </summary>
    public SourceFilter(string name, string sentence, string criteria, DateTimeOffset createdAt)
    {
        ValidateName(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(sentence);
        if (createdAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The creation time must be in UTC.", nameof(createdAt));
        }

        Name = name;
        Sentence = sentence;
        Criteria = CanonicalCriteria(criteria);
        CreatedAt = Truncate(createdAt);
        UpdatedAt = CreatedAt;
    }

    /// <summary>The database key.</summary>
    public long Id { get; internal set; }

    /// <summary>The name shown in the app; not unique.</summary>
    public string Name { get; private set; }

    /// <summary>The owner's sentence the criteria were confirmed from.</summary>
    public string Sentence { get; private set; }

    /// <summary>The confirmed criteria as <see cref="SourceCriteria"/> JSON, with no board fields.</summary>
    public string Criteria { get; private set; }

    /// <summary>When the row was created, in UTC.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When the row was last changed, in UTC.</summary>
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Changes the name only. <paramref name="updatedAt"/> must be in UTC.</summary>
    public void Rename(string name, DateTimeOffset updatedAt)
    {
        ValidateName(name);
        if (updatedAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The update time must be in UTC.", nameof(updatedAt));
        }

        Name = name;
        UpdatedAt = Truncate(updatedAt);
    }

    /// <summary>
    /// Replaces the sentence and its confirmed criteria; the name stays. Throws an <see cref="ArgumentException"/> on a
    /// blank sentence or criteria that are not valid <see cref="SourceCriteria"/> JSON or carry a board field, changing
    /// nothing. <paramref name="updatedAt"/> must be in UTC.
    /// </summary>
    public void ReplaceSentence(string sentence, string criteria, DateTimeOffset updatedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sentence);
        var canonical = CanonicalCriteria(criteria);
        if (updatedAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The update time must be in UTC.", nameof(updatedAt));
        }

        Sentence = sentence;
        Criteria = canonical;
        UpdatedAt = Truncate(updatedAt);
    }

    /// <summary>Throws an <see cref="ArgumentException"/> when <paramref name="name"/> is blank or too long.</summary>
    public static void ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > MaxNameLength)
        {
            throw new ArgumentException($"The name is at most {MaxNameLength} characters.", nameof(name));
        }
    }

    /// <summary>
    /// The stored form of <paramref name="criteria"/>: its <see cref="SourceCriteria"/> JSON without the
    /// <c>boardField</c> key. Throws an <see cref="ArgumentException"/> when it is not valid criteria JSON or a
    /// criterion carries a board field.
    /// </summary>
    public static string CanonicalCriteria(string criteria)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        SourceCriteria parsed;
        try
        {
            parsed = SourceCriteria.FromJson(criteria);
        }
        catch (FormatException)
        {
            throw new ArgumentException("The criteria must be valid source criteria JSON.", nameof(criteria));
        }

        if (parsed.Criteria.Any(c => c.BoardField is not null))
        {
            throw new ArgumentException("A saved filter's criteria carry no board fields.", nameof(criteria));
        }

        var root = JsonNode.Parse(parsed.ToJson())!.AsObject();
        foreach (var criterion in root["criteria"]!.AsArray())
        {
            criterion!.AsObject().Remove("boardField");
        }

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    /// <summary>To whole microseconds in UTC, as Postgres stores it.</summary>
    private static DateTimeOffset Truncate(DateTimeOffset at)
    {
        var utc = at.ToUniversalTime();
        return utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerMicrosecond));
    }
}
