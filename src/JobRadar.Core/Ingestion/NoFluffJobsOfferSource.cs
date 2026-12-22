using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace JobRadar.Core.Ingestion;

/// <summary>Reads public No Fluff Jobs search results.</summary>
public sealed class NoFluffJobsOfferSource : IOfferSource
{
    /// <summary>The configuration kind for No Fluff Jobs.</summary>
    public const string KindName = "NoFluffJobs";

    /// <summary>The board's listing endpoint; a managed source of this kind stores it as its URL.</summary>
    public const string ListingEndpoint = "https://nofluffjobs.com/api/posting";

    /// <summary>
    /// The terms of the board's <c>criteria</c> search value a managed source's criteria may send, each only when its
    /// criterion is marked 'covers fully'. Each is a full cover because the board matches the posting's own field:
    /// <list type="bullet">
    /// <item><c>technology</c>: the posting's main technology slug (e.g. <c>net</c>), the same term the adapter sends.</item>
    /// <item><c>city</c>: a posting location slug (e.g. <c>warszawa</c>); <c>city=remote</c> keeps fully remote postings.</item>
    /// </list>
    /// Contract types, salaries and descriptive wishes have no full-cover term and are judged after fetching.
    /// </summary>
    public static readonly IReadOnlyList<string> SearchFields = ["technology", "city"];

    private const int MaxPages = 20;
    private const string InvalidResponse = "Invalid No Fluff Jobs search response.";

    private readonly PublicSourceFetcherFactory? _fetchers;
    private readonly Func<Uri, CancellationToken, Task<string>>? _fetch;

    internal NoFluffJobsOfferSource(OfferSourceSettings settings, PublicSourceFetcherFactory fetchers)
    {
        Settings = settings;
        _fetchers = fetchers;
    }

    internal NoFluffJobsOfferSource(OfferSourceSettings settings, Func<Uri, CancellationToken, Task<string>> fetch)
    {
        Settings = settings;
        _fetch = fetch;
    }

    /// <inheritdoc />
    public OfferSourceSettings Settings { get; }

    /// <inheritdoc />
    public async IAsyncEnumerable<SourceItem> FetchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var fetcher = _fetchers?.Create(Settings);
        var fetch = fetcher is null ? _fetch ?? throw new InvalidOperationException() : fetcher.FetchAsync;
        var collected = 0;
        var ordinal = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; page <= MaxPages; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = await fetch(RequestUrl(page), cancellationToken).ConfigureAwait(false);
            using var document = ParseResponse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("postings", out var postings) || postings.ValueKind != JsonValueKind.Array
                || !root.TryGetProperty("totalCount", out var total) || total.ValueKind != JsonValueKind.Number
                || !total.TryGetInt32(out var totalCount))
            {
                throw new InvalidDataException(InvalidResponse);
            }

            if (postings.GetArrayLength() == 0)
            {
                yield break;
            }

            foreach (var posting in postings.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = ReadPosting(posting, ++ordinal, seen);
                if (item.Offer is not null)
                {
                    collected++;
                }

                yield return item;
            }

            if (collected >= totalCount)
            {
                yield break;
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
            throw new InvalidDataException(InvalidResponse);
        }
    }

    private Uri RequestUrl(int page)
    {
        var criteria = new List<string>(2);
        if (Settings.Technology is { Length: > 0 } technology)
        {
            criteria.Add($"technology={technology}");
        }

        if (Settings.City is { Length: > 0 } city)
        {
            criteria.Add($"city={city}");
        }

        criteria.AddRange(BoardSearchFields.FullCovers(Settings.Criteria, SearchFields).Select(c => $"{c.Name}={c.Value}"));

        var url = FormattableString.Invariant($"{ListingEndpoint}?page={page}");
        return new Uri(criteria.Count == 0 ? url : url + "&criteria=" + Uri.EscapeDataString(string.Join(' ', criteria)));
    }

    private static SourceItem ReadPosting(JsonElement posting, int ordinal, HashSet<string> seen)
    {
        if (posting.ValueKind != JsonValueKind.Object)
        {
            return Failed(ordinal, "not_an_object");
        }

        var rawId = posting.TryGetProperty("id", out var id)
            ? id.ValueKind == JsonValueKind.Number ? id.GetRawText() : ReadText(id)
            : null;
        if (string.IsNullOrWhiteSpace(rawId) || rawId.Contains('\0'))
        {
            return Failed(ordinal, "missing_id");
        }

        var url = posting.TryGetProperty("url", out var link) ? ReadText(link) : null;
        if (string.IsNullOrWhiteSpace(url) || url.Contains('\0') || !Uri.TryCreate(url, UriKind.RelativeOrAbsolute, out var uri)
            || (uri.IsAbsoluteUri && uri.Scheme is not ("http" or "https")))
        {
            return Failed(ordinal, "missing_url");
        }

        var externalId = rawId.Length <= FixtureOfferSource.MaxExternalIdLength
            ? rawId
            : "nfj-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawId)));
        if (!seen.Add(externalId))
        {
            return Failed(ordinal, "duplicate_id");
        }

        if (uri.IsAbsoluteUri)
        {
            return SourceItem.Fetched(new SourceOffer(externalId, posting.GetRawText()));
        }

        var offerUrl = "https://nofluffjobs.com/pl/job/" + Uri.EscapeDataString(url);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in posting.EnumerateObject())
            {
                if (property.NameEquals("url"))
                {
                    writer.WriteString("url", offerUrl);
                }
                else
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return SourceItem.Fetched(new SourceOffer(externalId, Encoding.UTF8.GetString(stream.ToArray())));
    }

    private static SourceItem Failed(int ordinal, string reason) =>
        SourceItem.Failed($"entry {ordinal.ToString(CultureInfo.InvariantCulture)}", reason);

    private static string? ReadText(JsonElement value)
    {
        try
        {
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (InvalidOperationException)
        {
            // A string with an invalid Unicode escape cannot be read.
            return null;
        }
    }
}

/// <summary>Creates No Fluff Jobs sources using the shared public-only fetcher.</summary>
public sealed class NoFluffJobsOfferSourceFactory : IOfferSourceFactory
{
    private readonly Func<OfferSourceSettings, NoFluffJobsOfferSource> _create;

    /// <summary>Uses the shared fetcher, with the pacing and user agent of each source.</summary>
    public NoFluffJobsOfferSourceFactory(PublicSourceFetcherFactory fetchers)
    {
        ArgumentNullException.ThrowIfNull(fetchers);
        _create = settings => new NoFluffJobsOfferSource(settings, fetchers);
    }

    internal NoFluffJobsOfferSourceFactory(Func<Uri, CancellationToken, Task<string>> fetch) =>
        _create = settings => new NoFluffJobsOfferSource(settings, fetch);

    /// <inheritdoc />
    public string Kind => NoFluffJobsOfferSource.KindName;

    /// <inheritdoc />
    public IOfferSource Create(OfferSourceSettings settings) => _create(settings);
}
