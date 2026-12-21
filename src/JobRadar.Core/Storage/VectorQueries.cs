using Microsoft.EntityFrameworkCore;
using Pgvector;

namespace JobRadar.Core.Storage;

/// <summary>
/// Cosine-distance queries over <c>offer_embeddings.embedding</c>, the pgvector search column
/// <c>AddOfferSearchIndexes</c> keeps current by trigger. The column is not mapped in EF, so the query is
/// raw SQL through the context's connection; the pgvector plugin (<c>UseVector</c>) types the query vector.
/// </summary>
public static class VectorQueries
{
    /// <summary>
    /// The ids of the offers whose stored embedding for <paramref name="model"/> is nearest to
    /// <paramref name="query"/> in cosine distance, nearest first, at most <paramref name="limit"/> of them.
    /// Rows with a NULL <c>embedding</c> (a <c>vector</c> of another dimension) and rows of other models are
    /// never returned; equidistant offers come back by ascending offer id.
    /// </summary>
    public static async Task<IReadOnlyList<long>> NearestOfferIdsAsync(
        this OfferDbContext context, string model, Vector query, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        if (query.Memory.Length != OfferEmbedding.SearchDimensions)
        {
            throw new ArgumentException($"The query vector must have {OfferEmbedding.SearchDimensions} dimensions.", nameof(query));
        }

        return await context.Database.SqlQuery<long>($"""
            SELECT offer_id AS "Value"
            FROM offer_embeddings
            WHERE model = {model} AND embedding IS NOT NULL
            ORDER BY embedding <=> {query}, offer_id
            LIMIT {limit}
            """).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Like <see cref="NearestOfferIdsAsync(OfferDbContext, string, Vector, int, CancellationToken)"/>, restricted to
    /// <paramref name="offerIds"/>: the prefilter's kept candidates among one run's due offers.
    /// </summary>
    public static async Task<IReadOnlyList<long>> NearestOfferIdsAsync(
        this OfferDbContext context, string model, Vector query, int limit, IReadOnlyList<long> offerIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentNullException.ThrowIfNull(offerIds);
        if (query.Memory.Length != OfferEmbedding.SearchDimensions)
        {
            throw new ArgumentException($"The query vector must have {OfferEmbedding.SearchDimensions} dimensions.", nameof(query));
        }

        var ids = offerIds.ToArray();
        return await context.Database.SqlQuery<long>($"""
            SELECT offer_id AS "Value"
            FROM offer_embeddings
            WHERE model = {model} AND embedding IS NOT NULL AND offer_id = ANY({ids})
            ORDER BY embedding <=> {query}, offer_id
            LIMIT {limit}
            """).ToListAsync(cancellationToken);
    }
}
