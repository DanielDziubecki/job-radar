using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JobRadar.Core.Deduplication;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace JobRadar.Core.Pipeline;

/// <summary>
/// A staging rehearsal batch: one synthetic raw offer per template (<c>*.json</c> in the fixture folder) whose title,
/// company, URL and external id carry the batch's rehearsal id, so every dedup rule (URL, company and title, content
/// hash and embedding similarity) keeps it apart from earlier batches. Stored with raw source <see cref="SourceName"/>
/// and external id <c>&lt;rehearsal id&gt;-&lt;template stem&gt;</c>. Template content is never copied: each offer's
/// description is <see cref="MinWords"/>–<see cref="MaxWords"/> words from a fixed vocabulary, chosen by a hash of the
/// rehearsal id and the template, so it stays well under <see cref="DeduplicationJob.MaxDescriptionLength"/> and the
/// embedding input limit.
/// </summary>
public static class RehearsalBatch
{
    /// <summary>The raw offer source of rehearsal offers.</summary>
    public const string SourceName = "rehearsal";

    /// <summary>The fewest description words.</summary>
    public const int MinWords = 60;

    /// <summary>The most description words.</summary>
    public const int MaxWords = 80;

    private const int IdLength = 12;
    private const int MaxStemLength = 60;

    private static readonly string[] Vocabulary =
    [
        "aurora", "basalt", "cedar", "dune", "ember", "fjord", "glacier", "harbor", "island", "jungle", "kelp", "lagoon",
        "meadow", "nebula", "orchid", "prairie", "quartz", "reef", "savanna", "tundra", "upland", "valley", "willow", "yarrow",
        "anchor", "bicycle", "canvas", "drum", "easel", "flute", "guitar", "hammock", "igloo", "jigsaw", "kettle", "lantern",
        "mosaic", "needle", "origami", "pottery", "quilt", "ribbon", "saddle", "teapot", "umbrella", "violin", "whistle", "zither",
        "almond", "biscuit", "cinnamon", "dumpling", "espresso", "falafel", "ginger", "hazelnut", "irises", "jasmine", "kimchi",
        "lentil", "mango", "nutmeg", "olive", "paprika", "quince", "radish", "saffron", "tamarind", "vanilla", "walnut",
        "astronomy", "ballet", "chess", "dialect", "etching", "folklore", "geology", "heraldry", "idiom", "juggling",
        "knitting", "lyric", "mythology", "navigation", "opera", "pantomime", "riddle", "sculpture", "tapestry", "yodel",
        "amber", "bronze", "cobalt", "denim", "emerald", "fuchsia", "garnet", "indigo", "jade", "khaki", "lilac", "maroon",
        "ochre", "pewter", "russet", "scarlet", "teal", "umber", "vermilion", "wheat", "badger", "camel", "dolphin", "falcon",
        "gecko", "heron", "ibis", "jackal", "koala", "lemur", "marmot", "narwhal", "otter", "pelican", "quokka", "raven",
        "salmon", "toucan", "urchin", "vulture", "walrus", "yak", "zebra", "monsoon", "drizzle", "thunder", "breeze", "frost",
    ];

    /// <summary>A fresh rehearsal id: <see cref="IdLength"/> lowercase hex characters.</summary>
    public static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(IdLength / 2));

    /// <summary>True when <paramref name="id"/> has the form of a rehearsal id.</summary>
    public static bool IsValidId(string? id) =>
        id is { Length: IdLength } && id.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    /// <summary>The external id prefix every offer of batch <paramref name="id"/> starts with.</summary>
    public static string ExternalIdPrefix(string id) => id + "-";

    /// <summary>The template files of <paramref name="directory"/>, in ordinal file-name order.</summary>
    public static IReadOnlyList<string> Templates(string directory) =>
        Directory.GetFiles(directory, "*.json", SearchOption.TopDirectoryOnly).OrderBy(Path.GetFileName, StringComparer.Ordinal).ToList();

    /// <summary>The payload of the batch <paramref name="id"/>'s offer for template <paramref name="templateFile"/>.</summary>
    public static (string ExternalId, string Payload) Offer(string id, string templateFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(templateFile);
        var stem = Stem(templateFile);
        var externalId = ExternalIdPrefix(id) + stem;
        var url = $"https://example.test/rehearsal/{id}/{stem}";
        var content = new StringBuilder()
            .Append("Made-up rehearsal offer for staging.\n")
            .Append("Title: Rehearsal Engineer ").Append(stem).Append(' ').Append(id).Append('\n')
            .Append("Company: Rehearsal Company ").Append(stem).Append(' ').Append(id).Append('\n')
            .Append("URL: ").Append(url).Append('\n')
            .AppendJoin(' ', Words(id, stem))
            .ToString();
        var payload = JsonSerializer.Serialize(new { externalId, url, content });
        return (externalId, payload);
    }

    /// <summary>
    /// Stores one raw offer per template in <paramref name="directory"/> for batch <paramref name="id"/>; returns how many
    /// were stored. Each has a new content hash, so extraction picks it up.
    /// </summary>
    public static async Task<int> IngestAsync(IRawOfferStore store, string directory, string id, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(timeProvider);
        var count = 0;
        foreach (var template in Templates(directory))
        {
            var (externalId, payload) = Offer(id, template);
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
            await store.SaveAsync(new RawOffer(SourceName, externalId, timeProvider.GetUtcNow().ToUniversalTime(), payload, hash), cancellationToken).ConfigureAwait(false);
            count++;
        }

        return count;
    }

    /// <summary>
    /// The content-free counts of batch <paramref name="id"/>: its raw offers; its offers with a current
    /// <c>offer_embeddings</c> row for <paramref name="embeddingModel"/> (same model, hash of the current canonical text);
    /// and its new dedup groups: distinct groups of batch offers that have no member outside the batch and that no digest
    /// other than <paramref name="ownDigestId"/> lists. The rehearsal passes when all three are equal.
    /// </summary>
    public static async Task<BatchCounts> CountAsync(OfferDbContext context, string id, string? embeddingModel, long? ownDigestId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var prefix = ExternalIdPrefix(id);
        var raws = context.RawOffers.AsNoTracking().Where(r => r.Source == SourceName && r.ExternalId.StartsWith(prefix));
        var rawCount = await raws.CountAsync(cancellationToken).ConfigureAwait(false);
        var offers = await (
                from offer in context.Offers.AsNoTracking()
                join raw in raws on offer.RawOfferId equals raw.Id
                select new { offer.Id, offer.Title, offer.Company, offer.RequiredSkills, offer.DedupGroupId, raw.Payload })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = offers.Select(o => o.Id).ToList();
        var embeddings = await context.OfferEmbeddings.AsNoTracking()
            .Where(e => ids.Contains(e.OfferId))
            .ToDictionaryAsync(e => e.OfferId, e => (e.Model, e.TextHash), cancellationToken).ConfigureAwait(false);
        var embedded = embeddingModel is null
            ? 0
            : offers.Count(o => embeddings.TryGetValue(o.Id, out var row)
                && row.Model == embeddingModel
                && row.TextHash == Hash(DeduplicationJob.CanonicalText(o.Title, o.Company, o.RequiredSkills, o.Payload)));

        var groups = offers.Where(o => o.DedupGroupId is not null).Select(o => o.DedupGroupId!.Value).Distinct().ToList();
        var members = await context.Offers.AsNoTracking()
            .Where(o => o.DedupGroupId != null && groups.Contains(o.DedupGroupId.Value))
            .Select(o => new { o.Id, Group = o.DedupGroupId!.Value })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var memberIds = members.Select(m => m.Id).ToList();
        var shown = await context.DigestItems.AsNoTracking()
            .Where(i => memberIds.Contains(i.OfferId) && (ownDigestId == null || i.DigestId != ownDigestId))
            .Select(i => i.OfferId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var batchIds = ids.ToHashSet();
        var shownIds = shown.ToHashSet();
        var newGroups = members
            .GroupBy(m => m.Group)
            .Count(g => g.All(m => batchIds.Contains(m.Id)) && !g.Any(m => shownIds.Contains(m.Id)));
        return new BatchCounts(rawCount, embedded, newGroups);
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>The template's file stem as lowercase letters, digits and dashes, at most <see cref="MaxStemLength"/> long.</summary>
    private static string Stem(string templateFile)
    {
        var raw = Path.GetFileNameWithoutExtension(templateFile).ToLowerInvariant();
        var stem = new string(raw.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        if (stem.Length == 0)
        {
            stem = "template";
        }

        return stem.Length > MaxStemLength ? stem[..MaxStemLength] : stem;
    }

    /// <summary>
    /// <see cref="MinWords"/> to <see cref="MaxWords"/> words of the vocabulary, picked by SHA-256 in counter mode over the
    /// rehearsal id and the stem: the same pair always gives the same words.
    /// </summary>
    private static List<string> Words(string id, string stem)
    {
        var bytes = new List<byte>();
        for (var block = 0; bytes.Count < MaxWords + 2; block++)
        {
            bytes.AddRange(SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{id}/{stem}/{block}"))));
        }

        var count = MinWords + (bytes[0] % (MaxWords - MinWords + 1));
        return Enumerable.Range(1, count).Select(i => Vocabulary[bytes[i] % Vocabulary.Length]).ToList();
    }
}

/// <summary>The content-free counts of a rehearsal batch (see <see cref="RehearsalBatch.CountAsync"/>).</summary>
public sealed record BatchCounts(int Offers, int Embedded, int NewGroups);
