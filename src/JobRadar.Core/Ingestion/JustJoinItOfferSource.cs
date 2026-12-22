using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace JobRadar.Core.Ingestion;

/// <summary>Reads public offers from the justjoin.it search API.</summary>
public sealed class JustJoinItOfferSource : IOfferSource
{
    /// <summary>The board's search endpoint; a managed source of this kind stores it as its URL.</summary>
    public const string SearchEndpoint = "https://justjoin.it/api/offers/search";
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private readonly Func<OfferSourceSettings, IPublicSourceFetcher> _createFetcher;

    internal JustJoinItOfferSource(OfferSourceSettings settings, Func<OfferSourceSettings, IPublicSourceFetcher> createFetcher)
    {
        Settings = settings;
        _createFetcher = createFetcher;
    }

    /// <summary>The kind of justjoin.it sources.</summary>
    public const string KindName = "JustJoinIt";

    /// <summary>
    /// The board's own search fields a managed source's criteria may send, each only when its criterion is marked
    /// 'covers fully'. Each is a full cover because the board matches the offer's own single-valued field exactly:
    /// <list type="bullet">
    /// <item><c>categories</c>: the offer's one category slug (e.g. <c>net</c>), the same field the adapter filters on.</item>
    /// <item><c>cities</c>: the offer's city name (e.g. <c>Warszawa</c>), set by the employer on every offer.</item>
    /// <item><c>workplaceType</c>: the offer's work mode (<c>remote</c>, <c>hybrid</c> or <c>office</c>), one value per offer.</item>
    /// </list>
    /// Contract types, salaries and descriptive wishes have no full-cover field and are judged after fetching.
    /// </summary>
    public static readonly IReadOnlyList<string> SearchFields = ["categories", "cities", "workplaceType"];

    internal const string NotAnObjectReason = "not_an_object";
    internal const string InvalidSlugReason = "invalid_slug";
    internal const string InvalidEntryReason = "invalid_entry";
    internal const string DuplicateSlugReason = "duplicate_slug";

    /// <inheritdoc />
    public OfferSourceSettings Settings { get; }

    /// <inheritdoc />
    public async IAsyncEnumerable<SourceItem> FetchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var technologies = SplitFilter(Settings.Technologies);
        var cities = SplitFilter(Settings.Cities);
        var covers = BoardSearchFields.FullCovers(Settings.Criteria, SearchFields);
        var filters = QueryFilter("categories", technologies) + QueryFilter("cities", cities)
            + string.Concat(SearchFields.Select(field => QueryFilter(field, covers.Where(c => c.Name == field).Select(c => c.Value).ToArray())));
        using var fetcher = _createFetcher(Settings);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordinal = 0;
        var lastPage = MaxPages;
        for (var page = 1; page <= lastPage; page++)
        {
            var url = new Uri(FormattableString.Invariant($"{SearchEndpoint}?page={page}&pageSize={PageSize}{filters}"));
            using var document = ParseResponse(await fetcher.FetchAsync(url, cancellationToken).ConfigureAwait(false));
            var (data, totalPages) = ReadPage(document.RootElement, page);
            lastPage = Math.Min(MaxPages, totalPages);
            if (data.GetArrayLength() == 0)
            {
                yield break;
            }

            foreach (var entry in data.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ReadEntry(entry, ++ordinal, seen, technologies, cities) is { } item)
                {
                    yield return item;
                }
            }
        }
    }

    private static JsonDocument ParseResponse(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The justjoin.it response is not valid JSON.");
        }
    }

    private static (JsonElement Data, int TotalPages) ReadPage(JsonElement root, int requestedPage)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array
            || !root.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object
            || !TryReadInt(meta, "page", out var page) || page != requestedPage
            || !TryReadInt(meta, "pageSize", out var pageSize) || pageSize <= 0
            || !TryReadInt(meta, "totalPages", out var totalPages) || totalPages < 0)
        {
            throw new InvalidDataException("The justjoin.it response does not match the page contract.");
        }

        return (data, totalPages);
    }

    private static bool TryReadInt(JsonElement obj, string field, out int value)
    {
        value = 0;
        return obj.TryGetProperty(field, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out value);
    }

    private static SourceItem? ReadEntry(JsonElement entry, int ordinal, HashSet<string> seen, string[] technologies, string[] cities)
    {
        SourceItem Fail(string reason) => SourceItem.Failed(FormattableString.Invariant($"entry-{ordinal}"), reason);

        if (entry.ValueKind != JsonValueKind.Object)
        {
            return Fail(NotAnObjectReason);
        }

        var slug = ReadSlug(entry);
        if (string.IsNullOrWhiteSpace(slug) || slug is "." or ".." || slug.Length > FixtureOfferSource.MaxExternalIdLength
            || slug.Contains('\0', StringComparison.Ordinal))
        {
            return Fail(InvalidSlugReason);
        }

        try
        {
            if (!Matches(entry, "category", technologies) || !Matches(entry, "city", cities))
            {
                return null;
            }

            if (seen.Contains(slug))
            {
                return Fail(DuplicateSlugReason);
            }

            var payload = BuildPayload(entry, slug);
            seen.Add(slug);
            return SourceItem.Fetched(new SourceOffer(slug, payload));
        }
        catch (InvalidOperationException)
        {
            // A parsed JSON string may still be undecodable (e.g. a lone surrogate).
            return Fail(InvalidEntryReason);
        }
    }

    private static string? ReadSlug(JsonElement entry)
    {
        try
        {
            return entry.TryGetProperty("slug", out var slug) && slug.ValueKind == JsonValueKind.String ? slug.GetString() : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string BuildPayload(JsonElement entry, string slug)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var field in entry.EnumerateObject())
            {
                if (!field.NameEquals("url"))
                {
                    field.WriteTo(writer);
                }
            }

            writer.WriteString("url", $"https://justjoin.it/offers/{Uri.EscapeDataString(slug)}");
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static string[] SplitFilter(string? filter) =>
        filter?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];

    private static string QueryFilter(string name, string[] values) =>
        values.Length == 0 ? string.Empty : $"&{name}={string.Join(',', values.Select(Uri.EscapeDataString))}";

    private static bool Matches(JsonElement entry, string field, string[] values) =>
        values.Length == 0 || (entry.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            && values.Contains(value.GetString(), StringComparer.OrdinalIgnoreCase));
}

/// <summary>Creates justjoin.it sources.</summary>
public sealed class JustJoinItOfferSourceFactory : IOfferSourceFactory
{
    private readonly Func<OfferSourceSettings, IPublicSourceFetcher> _createFetcher;

    /// <summary>Uses the shared fetcher factory for each run of the source.</summary>
    public JustJoinItOfferSourceFactory(PublicSourceFetcherFactory fetchers) : this(fetchers.Create)
    {
    }

    internal JustJoinItOfferSourceFactory(Func<OfferSourceSettings, IPublicSourceFetcher> createFetcher)
    {
        _createFetcher = createFetcher;
    }

    /// <inheritdoc />
    public string Kind => JustJoinItOfferSource.KindName;

    /// <inheritdoc />
    public IOfferSource Create(OfferSourceSettings settings) => new JustJoinItOfferSource(settings, _createFetcher);
}
