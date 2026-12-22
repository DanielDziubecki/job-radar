using System.Globalization;
using JobRadar.Core.Deduplication;
using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace JobRadar.Core.Grounding;

/// <summary>
/// One retrieved chunk of the owner's material: its id (the <c>material_chunks</c> id as text), a label of its source
/// ("CV", or the material's kind and title), its text, its cosine similarity to the offer's query and its 0-based
/// position in its source (the 'CV §n' label of a CV chunk is <see cref="Ordinal"/> + 1). Private data: never logged.
/// </summary>
public sealed record RetrievedChunk(string ChunkId, string SourceLabel, string Text, double Score, int Ordinal = 0)
{
    /// <summary>The chunk as a source of the grounding validator.</summary>
    public GroundingSource ToGroundingSource() => new(ChunkId, Text);
}

/// <summary>Picks the chunks of the owner's material that fit an offer (#139).</summary>
public interface IMaterialRetriever
{
    /// <summary>
    /// The top <paramref name="k"/> chunks of the owner's material for offer <paramref name="offerId"/>, score
    /// descending, always including the best CV chunk when one exists. Empty when the offer is unknown or no chunk is
    /// stored for the current embedding model. Throws <see cref="PrivateDataLockedException"/> when the guard is
    /// closed and <see cref="LlmNotConfiguredException"/> when the embedding model is blank, before any embedding call.
    /// </summary>
    Task<IReadOnlyList<RetrievedChunk>> RetrieveAsync(long offerId, int k = MaterialRetriever.DefaultK, CancellationToken cancellationToken = default);
}

/// <summary>
/// In-memory cosine retrieval over <c>material_chunks</c> (fine for one owner). The query is the offer's title, its
/// required skills and the start of its collapsed description (at most 300 characters), embedded once as public
/// offer text. Only chunks made by the pinned embedding model are compared. Order is score descending, then chunk id
/// ascending. If the top k holds no CV chunk, the best CV chunk replaces the lowest-scoring entry.
/// </summary>
public sealed class MaterialRetriever(
    OfferDbContext context,
    IEmbeddingGenerator<string, Embedding<float>> embeddings,
    LlmOptions llmOptions,
    PrivateDataGuard guard) : IMaterialRetriever
{
    /// <summary>The default number of chunks returned.</summary>
    public const int DefaultK = 8;

    /// <summary>The label of a CV chunk.</summary>
    public const string CvLabel = "CV";

    /// <summary>The longest description start in the query, in characters.</summary>
    private const int MaxDescriptionLength = 300;

    /// <inheritdoc />
    public async Task<IReadOnlyList<RetrievedChunk>> RetrieveAsync(long offerId, int k = DefaultK, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(k, 1);
        var model = llmOptions.EmbeddingModel
            ?? throw new LlmNotConfiguredException(LlmOptions.EmbeddingModelSetting, "is blank");
        guard.EnsureOpenFor(context);

        var offer = await (
                from o in context.Offers.AsNoTracking()
                join r in context.RawOffers.AsNoTracking() on o.RawOfferId equals r.Id
                where o.Id == offerId
                select new { o.Title, o.RequiredSkills, r.Payload })
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (offer is null)
        {
            return [];
        }

        var chunks = await context.MaterialChunks.AsNoTracking()
            .Where(c => c.Model == model)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (chunks.Count == 0)
        {
            return [];
        }

        var query = QueryText(offer.Title, offer.RequiredSkills, offer.Payload);
        var generated = await embeddings.GenerateAsync([query], null, cancellationToken).ConfigureAwait(false);
        if (generated.Count != 1)
        {
            throw new InvalidOperationException($"The embedding generator returned {generated.Count} vectors for 1 input.");
        }

        var queryVector = generated[0].Vector.ToArray();
        var ranked = chunks
            .Select(c => (Chunk: c, Score: Cosine(queryVector, c.Vector)))
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.Chunk.Id)
            .ToList();
        var top = ranked.Take(k).ToList();
        if (!top.Exists(s => s.Chunk.SourceKind == MaterialSourceKind.Cv)
            && ranked.Find(s => s.Chunk.SourceKind == MaterialSourceKind.Cv) is { Chunk: not null } bestCv)
        {
            top[^1] = bestCv;
            top = top.OrderByDescending(s => s.Score).ThenBy(s => s.Chunk.Id).ToList();
        }

        var labels = await LabelsAsync(top.Select(s => s.Chunk), cancellationToken).ConfigureAwait(false);
        return top
            .Select(s => new RetrievedChunk(
                s.Chunk.Id.ToString(CultureInfo.InvariantCulture),
                s.Chunk.SourceKind == MaterialSourceKind.Cv ? CvLabel : labels.GetValueOrDefault(s.Chunk.SourceId, "Material"),
                s.Chunk.Text,
                s.Score,
                s.Chunk.Ordinal))
            .ToList();
    }

    /// <summary>The labels of the material sources of <paramref name="chunks"/>: the item's kind and title.</summary>
    private async Task<Dictionary<long, string>> LabelsAsync(IEnumerable<MaterialChunk> chunks, CancellationToken cancellationToken)
    {
        var ids = chunks.Where(c => c.SourceKind == MaterialSourceKind.Material).Select(c => c.SourceId).Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var items = await context.OwnerMaterials.AsNoTracking()
            .Where(m => ids.Contains(m.Id))
            .Select(m => new { m.Id, m.Kind, m.Title })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return items.ToDictionary(m => m.Id, m => $"{m.Kind}: {m.Title}");
    }

    /// <summary>The query: title, required skills and the start of the collapsed description, one per line.</summary>
    private static string QueryText(string title, IList<string> requiredSkills, string payload)
    {
        var description = DeduplicationJob.Collapse(DeduplicationJob.Description(payload));
        if (description.Length > MaxDescriptionLength)
        {
            var cut = MaxDescriptionLength;
            if (char.IsHighSurrogate(description[cut - 1]))
            {
                cut--;
            }

            description = description[..cut].TrimEnd();
        }

        return $"{title}\nSkills: {string.Join(", ", requiredSkills)}\n{description}";
    }

    /// <summary>The cosine similarity of two vectors; 0 when either is zero or their lengths differ.</summary>
    private static double Cosine(float[] query, IList<float> vector)
    {
        if (query.Length != vector.Count)
        {
            return 0;
        }

        double dot = 0, queryNorm = 0, vectorNorm = 0;
        for (var i = 0; i < query.Length; i++)
        {
            dot += (double)query[i] * vector[i];
            queryNorm += (double)query[i] * query[i];
            vectorNorm += (double)vector[i] * vector[i];
        }

        return queryNorm == 0 || vectorNorm == 0 ? 0 : dot / (Math.Sqrt(queryNorm) * Math.Sqrt(vectorNorm));
    }
}
