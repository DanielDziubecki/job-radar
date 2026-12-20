using JobRadar.Core.Deduplication;
using JobRadar.Core.Llm;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Pgvector;

namespace JobRadar.Core.Market;

/// <summary>One candidate offer of a market-question search: its id, URL, title, company and a short description snippet.</summary>
public sealed record RetrievedOffer(long OfferId, string Url, string Title, string? Company, string Snippet);

/// <summary>
/// Hybrid search over the offer archive (#127): a pgvector top-K leg and a Postgres full-text top-K leg, both
/// limited in SQL by <see cref="OfferSearchFilters"/>, fused with reciprocal rank fusion into one fixed order.
/// </summary>
public interface IHybridRetriever
{
    /// <summary>
    /// Embeds <paramref name="query"/> once, retrieves with both legs under <paramref name="filters"/> and returns
    /// the fused candidates, best first, at most <paramref name="limit"/> of them. Throws
    /// <see cref="LlmNotConfiguredException"/> before any embedding call or SQL when the embedding model is blank.
    /// </summary>
    Task<IReadOnlyList<RetrievedOffer>> RetrieveAsync(string query, OfferSearchFilters filters, int limit = 20, CancellationToken cancellationToken = default);
}

/// <summary>
/// The hybrid retriever: the vector leg ranks offers with a current-model embedding by cosine distance over
/// <c>offer_embeddings.embedding</c>; the text leg ranks offers whose <c>offers.search_vector</c> matches the
/// query by <c>ts_rank</c>. Each leg applies the filters in SQL, keeps one row per offer with a stable tie-break
/// (ascending offer id) and takes at most <c>topKPerLeg</c> rows. Reciprocal rank fusion sums
/// 1/(60 + rank) over the legs; the fused order is score descending, then offer id ascending. Scores are
/// compared exactly as fractions (wide integer cross-products), so mathematically equal scores from different
/// rank pairs always fall back to the id tie-break instead of a floating-point rounding difference.
/// </summary>
public sealed class HybridRetriever(
    OfferDbContext context,
    IEmbeddingGenerator<string, Embedding<float>> embeddings,
    LlmOptions llmOptions,
    int topKPerLeg = 50) : IHybridRetriever
{
    /// <summary>The default number of rows each leg keeps before fusion.</summary>
    public const int DefaultTopKPerLeg = 50;

    /// <summary>The rank constant of reciprocal rank fusion: a leg's rank r contributes 1/(60 + r).</summary>
    private const int RrfRankConstant = 60;

    /// <summary>The longest snippet of a candidate, in characters.</summary>
    private const int MaxSnippetLength = 300;

    /// <inheritdoc />
    public async Task<IReadOnlyList<RetrievedOffer>> RetrieveAsync(string query, OfferSearchFilters filters, int limit = 20, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(filters);
        var model = llmOptions.EmbeddingModel
            ?? throw new LlmNotConfiguredException(LlmOptions.EmbeddingModelSetting, "is blank");

        var generated = await embeddings.GenerateAsync([query], null, cancellationToken).ConfigureAwait(false);
        if (generated.Count != 1)
        {
            throw new InvalidOperationException($"The embedding generator returned {generated.Count} vectors for 1 input.");
        }

        var queryVector = new Vector(generated[0].Vector.ToArray());
        var vectorLeg = await VectorLegAsync(model, queryVector, filters, cancellationToken).ConfigureAwait(false);
        var textLeg = await TextLegAsync(query, filters, cancellationToken).ConfigureAwait(false);

        var scores = new Dictionary<long, RrfScore>();
        var rows = new Dictionary<long, LegRow>();
        AddLeg(vectorLeg);
        AddLeg(textLeg);
        var fused = scores
            .OrderByDescending(entry => entry.Value, Comparer<RrfScore>.Create(CompareScores))
            .ThenBy(entry => entry.Key)
            .Take(limit)
            .ToList();
        if (fused.Count == 0)
        {
            return [];
        }

        var ids = fused.Select(entry => entry.Key).ToList();
        var payloads = await (
                from o in context.Offers.AsNoTracking()
                join r in context.RawOffers.AsNoTracking() on o.RawOfferId equals r.Id
                where ids.Contains(o.Id)
                select new { o.Id, r.Payload })
            .ToDictionaryAsync(row => row.Id, row => row.Payload, cancellationToken).ConfigureAwait(false);
        return fused
            .Select(entry =>
            {
                var row = rows[entry.Key];
                return new RetrievedOffer(row.Id, row.Url, row.Title, row.Company, Snippet(payloads[row.Id]));
            })
            .ToList();

        void AddLeg(IReadOnlyList<LegRow> leg)
        {
            for (var i = 0; i < leg.Count; i++)
            {
                var id = leg[i].Id;
                scores[id] = scores.GetValueOrDefault(id, new RrfScore(0, 1)).AddLeg(RrfRankConstant + i + 1);
                rows.TryAdd(id, leg[i]);
            }
        }
    }

    /// <summary>
    /// Compares two fused scores exactly: numerator cross-products over <see cref="Int128"/>, wide enough for any
    /// per-leg K an int can hold. Descending: a higher score compares greater.
    /// </summary>
    private static int CompareScores(RrfScore x, RrfScore y) =>
        (x.Numerator * y.Denominator).CompareTo(y.Numerator * x.Denominator);

    /// <summary>
    /// One offer's fused score as an exact fraction: the sum of 1/(60 + rank) over the legs it appears in.
    /// The default (0/1) is the empty sum; each leg adds one unit fraction without any rounding.
    /// </summary>
    private readonly record struct RrfScore(Int128 Numerator, Int128 Denominator)
    {
        public RrfScore AddLeg(long denominator) => new((Numerator * denominator) + Denominator, Denominator * denominator);
    }

    /// <summary>The vector leg: current-model embeddings nearest to the query, distance then id, at most K rows.</summary>
    private async Task<IReadOnlyList<LegRow>> VectorLegAsync(string model, Vector queryVector, OfferSearchFilters filters, CancellationToken cancellationToken)
    {
        var parameters = new List<object>();
        var modelPlaceholder = Parameter(parameters, model);
        var filterSql = FilterPredicates(filters, parameters);
        var vectorPlaceholder = Parameter(parameters, queryVector);
        var kPlaceholder = Parameter(parameters, topKPerLeg);
        var sql = $"""
            SELECT o.id AS "Id", o.url AS "Url", o.title AS "Title", o.company AS "Company"
            FROM offers o
            JOIN offer_embeddings e ON e.offer_id = o.id
            WHERE e.model = {modelPlaceholder} AND e.embedding IS NOT NULL{filterSql}
            ORDER BY e.embedding <=> {vectorPlaceholder}, o.id
            LIMIT {kPlaceholder}
            """;
        return await context.Database.SqlQueryRaw<LegRow>(sql, parameters.ToArray()).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The text leg: offers whose search vector matches the query, ts_rank then id, at most K rows. Never touches embeddings.</summary>
    private async Task<IReadOnlyList<LegRow>> TextLegAsync(string query, OfferSearchFilters filters, CancellationToken cancellationToken)
    {
        var parameters = new List<object>();
        var queryPlaceholder = Parameter(parameters, query);
        var filterSql = FilterPredicates(filters, parameters);
        var kPlaceholder = Parameter(parameters, topKPerLeg);
        var sql = $"""
            SELECT o.id AS "Id", o.url AS "Url", o.title AS "Title", o.company AS "Company"
            FROM offers o
            WHERE o.search_vector @@ websearch_to_tsquery('simple', {queryPlaceholder}){filterSql}
            ORDER BY ts_rank(o.search_vector, websearch_to_tsquery('simple', {queryPlaceholder})) DESC, o.id
            LIMIT {kPlaceholder}
            """;
        return await context.Database.SqlQueryRaw<LegRow>(sql, parameters.ToArray()).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The filters as SQL predicates over the offers alias <c>o</c>; every value is a parameter, never SQL text.</summary>
    private static string FilterPredicates(OfferSearchFilters filters, List<object> parameters)
    {
        var predicates = new List<string>();
        if (filters.PostedFrom is { } from)
        {
            predicates.Add($"o.posted_date >= {Parameter(parameters, from)}");
        }

        if (filters.PostedTo is { } to)
        {
            predicates.Add($"o.posted_date <= {Parameter(parameters, to)}");
        }

        if (filters.Locations.Count > 0)
        {
            predicates.Add($"EXISTS (SELECT 1 FROM unnest(o.locations) AS loc WHERE lower(loc) = ANY({Parameter(parameters, Lowered(filters.Locations))}))");
        }

        if (filters.ContractTypes.Count > 0)
        {
            predicates.Add($"EXISTS (SELECT 1 FROM unnest(o.contract_types) AS ct WHERE lower(ct) = ANY({Parameter(parameters, Lowered(filters.ContractTypes))}))");
        }

        if (filters.Seniorities.Count > 0)
        {
            predicates.Add($"lower(o.seniority) = ANY({Parameter(parameters, Lowered(filters.Seniorities))})");
        }

        if (filters.SalaryFloor is { } floor)
        {
            var salary = "EXISTS (SELECT 1 FROM offer_salary_ranges s WHERE s.offer_id = o.id"
                + $" AND upper(s.currency) = upper({Parameter(parameters, floor.Currency)})"
                + $" AND s.period = {Parameter(parameters, floor.Period.ToString())}"
                + $" AND coalesce(s.max, s.min) >= {Parameter(parameters, floor.Amount)}";
            if (filters.ContractTypes.Count > 0)
            {
                // The qualifying range must belong to a requested contract type: a UoP rate never clears a B2B floor.
                salary += $" AND lower(s.contract_type) = ANY({Parameter(parameters, Lowered(filters.ContractTypes))})";
            }

            predicates.Add(salary + ")");
        }

        return predicates.Count == 0 ? string.Empty : " AND " + string.Join(" AND ", predicates);
    }

    /// <summary>The snippet of an offer: the start of its collapsed description, at most 300 characters, never splitting a surrogate pair.</summary>
    private static string Snippet(string payload)
    {
        var description = DeduplicationJob.Collapse(DeduplicationJob.Description(payload));
        if (description.Length <= MaxSnippetLength)
        {
            return description;
        }

        var cut = MaxSnippetLength;
        if (char.IsHighSurrogate(description[cut - 1]))
        {
            cut--;
        }

        return description[..cut].TrimEnd();
    }

    private static string[] Lowered(IReadOnlyList<string> values) => values.Select(value => value.ToLowerInvariant()).ToArray();

    /// <summary>Adds a value as the next SQL parameter and returns its <c>{n}</c> placeholder for SqlQueryRaw.</summary>
    private static string Parameter(List<object> parameters, object value)
    {
        parameters.Add(value);
        return $"{{{parameters.Count - 1}}}";
    }

    /// <summary>One row of a leg: the offer's identity, before the snippet is read from its raw payload.</summary>
    private sealed class LegRow
    {
        public long Id { get; set; }

        public string Url { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string? Company { get; set; }
    }
}
