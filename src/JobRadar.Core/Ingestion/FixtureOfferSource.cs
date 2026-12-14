using System.Runtime.CompilerServices;
using System.Text.Json;

namespace JobRadar.Core.Ingestion;

/// <summary>
/// Reads synthetic offers from <c>*.json</c> files in a directory, one offer per file, in ordinal file-name
/// order. Each file must be a JSON object with non-empty string fields <c>externalId</c>, <c>url</c> and
/// <c>content</c>; the stored payload is the file's text, verbatim. A malformed file, or a file repeating an
/// external id already read in the same run, is yielded as failed (the first file wins).
/// Throws when the directory cannot be read.
/// </summary>
public sealed class FixtureOfferSource(OfferSourceSettings settings) : IOfferSource
{
    /// <summary>The <see cref="OfferSourceOptions.Kind"/> of fixture sources.</summary>
    public const string KindName = "Fixture";

    private static readonly string[] RequiredFields = ["externalId", "url", "content"];

    /// <inheritdoc />
    public OfferSourceSettings Settings { get; } = settings ?? throw new ArgumentNullException(nameof(settings));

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
            var payload = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
            var (externalId, problem) = Parse(payload);
            if (externalId is null)
            {
                yield return SourceItem.Failed(name, problem!);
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

    private static (string? ExternalId, string? Problem) Parse(string payload)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return (null, "invalid JSON");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, "not a JSON object");
            }

            foreach (var field in RequiredFields)
            {
                if (!document.RootElement.TryGetProperty(field, out var value)
                    || value.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(value.GetString()))
                {
                    return (null, $"missing or empty field '{field}'");
                }
            }

            return (document.RootElement.GetProperty("externalId").GetString(), null);
        }
    }
}

/// <summary>Creates <see cref="FixtureOfferSource"/> instances for sources of kind <c>Fixture</c>.</summary>
public sealed class FixtureOfferSourceFactory : IOfferSourceFactory
{
    /// <inheritdoc />
    public string Kind => FixtureOfferSource.KindName;

    /// <inheritdoc />
    public IOfferSource Create(OfferSourceSettings settings) => new FixtureOfferSource(settings);
}
