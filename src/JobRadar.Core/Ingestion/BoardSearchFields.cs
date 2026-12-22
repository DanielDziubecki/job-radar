namespace JobRadar.Core.Ingestion;

/// <summary>Picks the criteria a board adapter may put into its own search request.</summary>
internal static class BoardSearchFields
{
    /// <summary>
    /// The board field values of the criteria in <paramref name="criteriaJson"/> that are marked 'covers fully' and
    /// name one of <paramref name="fields"/>, in criteria order. Every other criterion is left out (it is judged
    /// after fetching). Null criteria give none; JSON that can't be read throws <see cref="FormatException"/>.
    /// </summary>
    public static IReadOnlyList<BoardField> FullCovers(string? criteriaJson, IReadOnlyList<string> fields)
    {
        if (criteriaJson is null)
        {
            return [];
        }

        return SourceCriteria.FromJson(criteriaJson).Criteria
            .Select(c => c.BoardField)
            .OfType<BoardField>()
            .Where(f => f.CoversFully && fields.Contains(f.Name, StringComparer.Ordinal))
            .ToList();
    }
}
