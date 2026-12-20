using System.Data;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace JobRadar.Core.Market;

/// <summary>The count of matching offers; SampleSize equals Count.</summary>
public sealed record OfferCountResult(int Count, int SampleSize);

/// <summary>One (contract type, currency, period) salary group with its percentiles and distinct-offer sample size.</summary>
public sealed record SalaryPercentileGroup(string ContractType, string Currency, SalaryPeriod Period, decimal P25, decimal P50, decimal P75, int SampleSize);

/// <summary>The salary percentile groups and the number of distinct offers behind them.</summary>
public sealed record SalaryPercentilesResult(IReadOnlyList<SalaryPercentileGroup> Groups, int SampleSize);

/// <summary>One skill's display spelling and the number of offers listing it.</summary>
public sealed record SkillCount(string Name, int Count);

/// <summary>The top skills and the number of offers the filters matched.</summary>
public sealed record TopSkillsResult(IReadOnlyList<SkillCount> Skills, int SampleSize);

/// <summary>One calendar month: offers listing the skill and offers posted that month.</summary>
public sealed record SkillMonthCount(DateOnly Month, int Count, int SampleSize);

/// <summary>The monthly skill trend, the undated offers left out, and the dated offers behind the months.</summary>
public sealed record SkillTrendResult(IReadOnlyList<SkillMonthCount> Months, int UndatedOffersExcluded, int SampleSize);

/// <summary>Typed, parameterised SQL aggregates over the offer archive for the market questions (#128).</summary>
public sealed class MarketAggregates(OfferDbContext context)
{
    private readonly OfferDbContext _context = context ?? throw new ArgumentNullException(nameof(context));

    /// <summary>Counts the canonical, successfully extracted offers matching the filters.</summary>
    public async Task<OfferCountResult> CountOffersAsync(OfferSearchFilters filters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filters);
        ValidateFloor(filters.SalaryFloor);
        var count = await MatchedOffers(filters).CountAsync(cancellationToken).ConfigureAwait(false);
        return new OfferCountResult(count, count);
    }

    /// <summary>Salary p25, p50 and p75 per contract type, currency and period, without conversion.</summary>
    public async Task<SalaryPercentilesResult> SalaryPercentilesAsync(OfferSearchFilters filters, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filters);
        ValidateFloor(filters.SalaryFloor);
        var contractPatterns = LikeLiteralPatterns(filters.ContractTypes);
        var floor = NormalizedFloor(filters.SalaryFloor);
        var rows = await ApplySearchFilters(filters)
            .SelectMany(o => o.SalaryRanges
                .Where(r => (contractPatterns.Length == 0 || contractPatterns.Any(p => EF.Functions.ILike(r.ContractType, p)))
                    && (floor == null || (r.Currency == floor.Currency && r.Period == floor.Period
                        && (r.Max == null ? r.Min : (r.Min + r.Max) / 2) >= floor.Amount)))
                .Select(r => new RangeRow(o.Id, r.ContractType, r.Currency, r.Period, r.Min, r.Max)))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        // One value per offer and group: the midpoint (Min when Max is null), several ranges averaged together.
        // Contract labels fold to lower case so B2B and b2b share a group; currencies and periods never mix.
        var perOffer = rows
            .GroupBy(r => (r.OfferId, Contract: r.ContractType.ToLowerInvariant(), r.Currency, r.Period))
            .Select(g => (g.Key.OfferId, g.Key.Contract, g.Key.Currency, g.Key.Period,
                Value: g.Average(r => r.Max is { } max ? (r.Min + max) / 2 : r.Min)))
            .ToList();
        if (perOffer.Count == 0)
        {
            return new SalaryPercentilesResult([], 0);
        }

        var groups = await PercentileGroupsAsync(perOffer, cancellationToken).ConfigureAwait(false);
        return new SalaryPercentilesResult(groups, perOffer.Select(v => v.OfferId).Distinct().Count());
    }

    /// <summary>The most common skills of the matching offers, counted once per offer; limit clamps to 1..50.</summary>
    public async Task<TopSkillsResult> TopSkillsAsync(OfferSearchFilters filters, int limit = 10, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filters);
        ValidateFloor(filters.SalaryFloor);
        var matched = MatchedOffers(filters);
        var sampleSize = await matched.CountAsync(cancellationToken).ConfigureAwait(false);
        var offerIds = await matched.Select(o => o.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

        // The tallies, the display spellings and the ordering are computed in Postgres over the matched offers.
        var skills = await QueryAsync(async connection =>
        {
            await using var command = new NpgsqlCommand(TopSkillsSql, connection);
            command.Parameters.Add(new NpgsqlParameter("offerIds", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = offerIds.ToArray() });
            command.Parameters.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = Math.Clamp(limit, 1, 50) });
            var rows = new List<SkillCount>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new SkillCount(reader.GetString(0), reader.GetInt32(1)));
            }

            return rows;
        }, cancellationToken).ConfigureAwait(false);
        return new TopSkillsResult(skills, sampleSize);
    }

    /// <summary>Offers listing the skill per calendar month, with per-month sample sizes and undated offers excluded.</summary>
    public async Task<SkillTrendResult> SkillTrendAsync(string skill, OfferSearchFilters filters, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(skill);
        ArgumentNullException.ThrowIfNull(filters);
        ValidateFloor(filters.SalaryFloor);
        var matched = MatchedOffers(filters);
        var undated = await matched.CountAsync(o => o.PostedDate == null, cancellationToken).ConfigureAwait(false);
        var sampleSize = await matched.CountAsync(o => o.PostedDate != null, cancellationToken).ConfigureAwait(false);
        var offerIds = await matched.Select(o => o.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

        // The per-month counts and sample sizes, and the empty months in range, are computed in Postgres.
        var months = await QueryAsync(async connection =>
        {
            await using var command = new NpgsqlCommand(SkillTrendSql, connection);
            command.Parameters.Add(new NpgsqlParameter("offerIds", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = offerIds.ToArray() });
            command.Parameters.Add(new NpgsqlParameter("skill", NpgsqlDbType.Text) { Value = skill.Trim().ToLowerInvariant() });
            command.Parameters.Add(new NpgsqlParameter("fromMonth", NpgsqlDbType.Date) { Value = MonthStart(filters.PostedFrom) is { } from ? from : DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("toMonth", NpgsqlDbType.Date) { Value = MonthStart(filters.PostedTo) is { } to ? to : DBNull.Value });
            var rows = new List<SkillMonthCount>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(new SkillMonthCount(DateOnly.FromDateTime(reader.GetDateTime(0)), reader.GetInt32(1), reader.GetInt32(2)));
            }

            return rows;
        }, cancellationToken).ConfigureAwait(false);
        return new SkillTrendResult(months, undated, sampleSize);
    }

    private static DateOnly? MonthStart(DateOnly? date) => date is { } d ? new DateOnly(d.Year, d.Month, 1) : null;

    /// <summary>Filter labels as case-insensitive ILIKE patterns with every metacharacter escaped, so they match literally.</summary>
    private static string[] LikeLiteralPatterns(IReadOnlyList<string> values) =>
        values.Select(v => v.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")).ToArray();

    /// <summary>
    /// The floor with its currency upper-cased: extraction stores upper-case codes, so a floor in "pln" must
    /// match the same ranges as "PLN". The comparison itself stays exact; currencies are never converted.
    /// </summary>
    private static SalaryFloor? NormalizedFloor(SalaryFloor? floor) =>
        floor is null ? null : new SalaryFloor(floor.Amount, floor.Currency.ToUpperInvariant(), floor.Period);

    /// <summary>Refuses an incomplete salary floor, naming the missing part; it is never ignored or compared across currencies.</summary>
    private static void ValidateFloor(SalaryFloor? floor)
    {
        if (floor is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(floor.Currency))
        {
            throw new ArgumentException("The salary floor is missing its currency.", nameof(floor));
        }

        if (!Enum.IsDefined(floor.Period))
        {
            throw new ArgumentException("The salary floor has an invalid period.", nameof(floor));
        }
    }

    /// <summary>
    /// The archive: canonical offers (the lowest id per non-null dedup group, plus every ungrouped offer) whose raw
    /// offer has a Succeeded extraction for its current content hash. Like PreScoreCandidates.Of without NeverShown.
    /// </summary>
    private IQueryable<Offer> Archive() =>
        _context.Offers.Where(o => o.DedupGroupId == null
                || !_context.Offers.Any(other => other.DedupGroupId == o.DedupGroupId && other.Id < o.Id))
            .Where(o => _context.RawOffers.Any(raw => raw.Id == o.RawOfferId
                && _context.OfferExtractions.Any(e => e.RawOfferId == raw.Id
                    && e.Status == ExtractionStatus.Succeeded
                    && e.ContentHash == raw.ContentHash)));

    /// <summary>The archive narrowed by every filter; a salary floor keeps only offers with a qualifying range.</summary>
    private IQueryable<Offer> MatchedOffers(OfferSearchFilters filters)
    {
        var offers = ApplySearchFilters(filters);
        if (NormalizedFloor(filters.SalaryFloor) is { } floor)
        {
            var contractPatterns = LikeLiteralPatterns(filters.ContractTypes);
            offers = contractPatterns.Length == 0
                ? offers.Where(o => o.SalaryRanges.Any(r => r.Currency == floor.Currency && r.Period == floor.Period
                    && (r.Max == null ? r.Min : (r.Min + r.Max) / 2) >= floor.Amount))
                : offers.Where(o => o.SalaryRanges.Any(r => contractPatterns.Any(p => EF.Functions.ILike(r.ContractType, p))
                    && r.Currency == floor.Currency && r.Period == floor.Period
                    && (r.Max == null ? r.Min : (r.Min + r.Max) / 2) >= floor.Amount));
        }

        return offers;
    }

    /// <summary>
    /// The archive narrowed by the date, contract, seniority and location filters (not the salary floor). Labels
    /// match case-insensitively as literals: LIKE metacharacters in a filter value are escaped, never wildcards.
    /// </summary>
    private IQueryable<Offer> ApplySearchFilters(OfferSearchFilters filters)
    {
        var offers = Archive();
        if (filters.PostedFrom is { } from)
        {
            offers = offers.Where(o => o.PostedDate >= from);
        }

        if (filters.PostedTo is { } to)
        {
            offers = offers.Where(o => o.PostedDate <= to);
        }

        if (filters.ContractTypes.Count > 0)
        {
            var contractPatterns = LikeLiteralPatterns(filters.ContractTypes);
            offers = offers.Where(o => o.ContractTypes.Any(c => contractPatterns.Any(p => EF.Functions.ILike(c, p)))
                || o.SalaryRanges.Any(r => contractPatterns.Any(p => EF.Functions.ILike(r.ContractType, p))));
        }

        if (filters.Seniorities.Count > 0)
        {
            var seniorityPatterns = LikeLiteralPatterns(filters.Seniorities);
            offers = offers.Where(o => o.Seniority != null && seniorityPatterns.Any(p => EF.Functions.ILike(o.Seniority, p)));
        }

        if (filters.Locations.Count > 0)
        {
            var locationPatterns = LikeLiteralPatterns(filters.Locations);
            offers = offers.Where(o => o.Locations.Any(l => locationPatterns.Any(p => EF.Functions.ILike(l, p))));
        }

        return offers;
    }

    /// <summary>Runs one parameterised command on the context's connection, opening it only when it is closed.</summary>
    private async Task<T> QueryAsync<T>(Func<NpgsqlConnection, Task<T>> query, CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)_context.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await query(connection).ConfigureAwait(false);
        }
        finally
        {
            if (openedHere)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>percentile_cont over the per-offer values, one row per (contract, currency, period) group.</summary>
    private async Task<List<SalaryPercentileGroup>> PercentileGroupsAsync(
        List<(long OfferId, string Contract, string Currency, SalaryPeriod Period, decimal Value)> perOffer,
        CancellationToken cancellationToken) =>
        await QueryAsync(async connection =>
        {
            await using var command = new NpgsqlCommand(PercentileSql, connection);
            command.Parameters.Add(new NpgsqlParameter("contractTypes", NpgsqlDbType.Array | NpgsqlDbType.Text)
            { Value = perOffer.Select(v => v.Contract).ToArray() });
            command.Parameters.Add(new NpgsqlParameter("currencies", NpgsqlDbType.Array | NpgsqlDbType.Text)
            { Value = perOffer.Select(v => v.Currency).ToArray() });
            command.Parameters.Add(new NpgsqlParameter("periods", NpgsqlDbType.Array | NpgsqlDbType.Integer)
            { Value = perOffer.Select(v => (int)v.Period).ToArray() });
            command.Parameters.Add(new NpgsqlParameter("values", NpgsqlDbType.Array | NpgsqlDbType.Numeric)
            { Value = perOffer.Select(v => v.Value).ToArray() });
            command.Parameters.Add(new NpgsqlParameter("offerIds", NpgsqlDbType.Array | NpgsqlDbType.Bigint)
            { Value = perOffer.Select(v => v.OfferId).ToArray() });

            var groups = new List<SalaryPercentileGroup>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                groups.Add(new SalaryPercentileGroup(
                    reader.GetString(0), reader.GetString(1), (SalaryPeriod)reader.GetInt32(2),
                    reader.GetDecimal(3), reader.GetDecimal(4), reader.GetDecimal(5), (int)reader.GetInt64(6)));
            }

            return groups;
        }, cancellationToken).ConfigureAwait(false);

    private const string PercentileSql = """
        SELECT u.contract_type, u.currency, u.period,
               percentile_cont(0.25) WITHIN GROUP (ORDER BY u.value)::numeric,
               percentile_cont(0.50) WITHIN GROUP (ORDER BY u.value)::numeric,
               percentile_cont(0.75) WITHIN GROUP (ORDER BY u.value)::numeric,
               count(DISTINCT u.offer_id)
        FROM unnest(@contractTypes, @currencies, @periods, @values, @offerIds)
             AS u(contract_type, currency, period, value, offer_id)
        GROUP BY u.contract_type, u.currency, u.period
        ORDER BY u.contract_type, u.currency, u.period
        """;

    // Skills unfold from both text[] columns, fold to lower case and count once per offer; the display spelling is
    // the most common original one, ties by ordinal (COLLATE "C"), and the order is count descending then name.
    private const string TopSkillsSql = """
        WITH per_offer AS (
            SELECT DISTINCT o.id AS offer_id, lower(btrim(s.skill)) AS skill_key, btrim(s.skill) AS spelling
            FROM offers o
            CROSS JOIN LATERAL unnest(o.required_skills || o.nice_to_have_skills) AS s(skill)
            WHERE o.id = ANY(@offerIds) AND btrim(s.skill) <> ''
        ),
        tallies AS (
            SELECT skill_key, count(DISTINCT offer_id)::int AS offers
            FROM per_offer
            GROUP BY skill_key
        ),
        spellings AS (
            SELECT skill_key, spelling,
                   row_number() OVER (PARTITION BY skill_key ORDER BY count(*) DESC, spelling COLLATE "C") AS rn
            FROM per_offer
            GROUP BY skill_key, spelling
        )
        SELECT sp.spelling, t.offers
        FROM tallies t
        JOIN spellings sp ON sp.skill_key = t.skill_key AND sp.rn = 1
        ORDER BY t.offers DESC, t.skill_key COLLATE "C"
        LIMIT @limit
        """;

    // Per-month skill counts and sample sizes over the matched offers; generate_series fills the empty months
    // inside the filtered range, or between the first and last month with data when no range is given.
    private const string SkillTrendSql = """
        WITH flagged AS (
            SELECT date_trunc('month', o.posted_date)::date AS month,
                   EXISTS (
                       SELECT 1
                       FROM unnest(o.required_skills || o.nice_to_have_skills) AS s(skill)
                       WHERE lower(btrim(s.skill)) = @skill
                   ) AS lists_skill
            FROM offers o
            WHERE o.id = ANY(@offerIds) AND o.posted_date IS NOT NULL
        ),
        per_month AS (
            SELECT month,
                   count(*) FILTER (WHERE lists_skill)::int AS skill_count,
                   count(*)::int AS sample_size
            FROM flagged
            GROUP BY month
        ),
        bounds AS (
            SELECT coalesce(@fromMonth, (SELECT min(month) FROM per_month), @toMonth) AS first_month,
                   coalesce(@toMonth, (SELECT max(month) FROM per_month), @fromMonth) AS last_month
        )
        SELECT g.month::date AS month, coalesce(p.skill_count, 0), coalesce(p.sample_size, 0)
        FROM bounds b
        CROSS JOIN LATERAL generate_series(b.first_month, b.last_month, interval '1 month') AS g(month)
        LEFT JOIN per_month p ON p.month = g.month::date
        ORDER BY g.month
        """;

    private sealed record RangeRow(long OfferId, string ContractType, string Currency, SalaryPeriod Period, decimal Min, decimal? Max);
}
