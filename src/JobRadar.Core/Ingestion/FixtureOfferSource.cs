using System.Runtime.CompilerServices;
using System.Text.Json;
using JobRadar.Core.PrivateData;

namespace JobRadar.Core.Ingestion;

/// <summary>
/// Reads synthetic offers from <c>*.json</c> files in a directory, one offer per file, in ordinal file-name
/// order. Each file must be a JSON object with non-empty string fields <c>externalId</c>, <c>url</c> and
/// <c>content</c>; the stored payload is the file's text, verbatim. A malformed file, or a file repeating an
/// external id already read in the same run, is yielded as failed (the first file wins); so is a file that
/// can't be read or decoded, or whose external id can't be stored. The source reads only while the private-data guard is
/// open (Railway staging opted in, or local Development) and its directory exists: otherwise it is skipped with
/// <see cref="GuardClosedReason"/> or <see cref="FolderMissingReason"/> and reads nothing. Throws when an existing
/// directory cannot be listed.
/// </summary>
public sealed class FixtureOfferSource(OfferSourceSettings settings, PrivateDataGuard guard) : IOfferSource
{
    /// <summary>The <see cref="OfferSourceOptions.Kind"/> of fixture sources.</summary>
    public const string KindName = "Fixture";

    /// <summary>The skip reason while the private-data guard is closed (production, or staging not opted in).</summary>
    public const string GuardClosedReason = "guard_closed";

    /// <summary>The skip reason when the configured directory is blank or does not exist.</summary>
    public const string FolderMissingReason = "folder_missing";

    /// <summary>The longest external id the raw offer store accepts (<c>raw_offers.external_id</c>).</summary>
    public const int MaxExternalIdLength = 200;

    private static readonly string[] RequiredFields = ["externalId", "url", "content"];

    /// <inheritdoc />
    public OfferSourceSettings Settings { get; } = settings ?? throw new ArgumentNullException(nameof(settings));

    /// <inheritdoc />
    public string? SkipReason()
    {
        if (!guard.Evaluate().IsOpen)
        {
            return GuardClosedReason;
        }

        return string.IsNullOrWhiteSpace(Settings.Directory) || !Directory.Exists(Settings.Directory) ? FolderMissingReason : null;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<SourceItem> FetchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var directory = Settings.Directory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException($"The fixture source '{Settings.Name}' has no directory.");
        }

        var files = Directory.GetFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
            .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            .ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            if (await ReadAsync(file, cancellationToken).ConfigureAwait(false) is not { } payload)
            {
                yield return SourceItem.Failed(name, "the file could not be read");
                continue;
            }

            var parsed = Parse(payload);
            if (parsed.Problem is { } problem)
            {
                yield return SourceItem.Failed(name, problem);
            }
            else if (parsed.ExternalId is not { } externalId)
            {
                yield return SourceItem.Failed(name, "missing or empty field 'externalId'");
            }
            else if (!seen.Add(externalId))
            {
                yield return SourceItem.Failed(name, "duplicate externalId in this run; the first file was kept");
            }
            else
            {
                yield return SourceItem.Fetched(new SourceOffer(externalId, payload));
            }
        }
    }

    /// <summary>Either an external id (Problem is null) or a problem described in fixed text.</summary>
    private readonly record struct ParseResult(string? ExternalId, string? Problem)
    {
        public static ParseResult Ok(string externalId) => new(externalId, null);

        public static ParseResult Fail(string problem) => new(null, problem);
    }

    /// <summary>
    /// The file's text, or null when this one file can't be read (it vanished or became unreadable after the
    /// directory was listed). Cancellation still propagates.
    /// </summary>
    private static async Task<string?> ReadAsync(string file, CancellationToken cancellationToken)
    {
        try
        {
            return await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static ParseResult Parse(string payload)
    {
        try
        {
            return ParseDocument(payload);
        }
        catch (InvalidOperationException)
        {
            // GetString throws on a string that can't be decoded, e.g. a lone surrogate escape.
            return ParseResult.Fail("a field holds a string that cannot be decoded");
        }
    }

    private static ParseResult ParseDocument(string payload)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return ParseResult.Fail("invalid JSON");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return ParseResult.Fail("not a JSON object");
            }

            foreach (var field in RequiredFields)
            {
                if (!document.RootElement.TryGetProperty(field, out var value)
                    || value.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(value.GetString()))
                {
                    return ParseResult.Fail($"missing or empty field '{field}'");
                }
            }

            var externalId = document.RootElement.GetProperty("externalId").GetString();
            if (externalId is null)
            {
                return ParseResult.Fail("missing or empty field 'externalId'");
            }

            if (externalId.Contains('\0', StringComparison.Ordinal))
            {
                // PostgreSQL text can't hold NUL, so such an id could never be stored.
                return ParseResult.Fail("externalId contains a NUL character");
            }

            return externalId.Length > MaxExternalIdLength
                ? ParseResult.Fail($"externalId longer than {MaxExternalIdLength} characters")
                : ParseResult.Ok(externalId);
        }
    }
}

/// <summary>Creates <see cref="FixtureOfferSource"/> instances for sources of kind <c>Fixture</c>, gated by the private-data guard.</summary>
public sealed class FixtureOfferSourceFactory(PrivateDataGuard guard) : IOfferSourceFactory
{
    /// <inheritdoc />
    public string Kind => FixtureOfferSource.KindName;

    /// <inheritdoc />
    public IOfferSource Create(OfferSourceSettings settings) => new FixtureOfferSource(settings, guard);
}
