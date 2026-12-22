using JobRadar.Core.Llm;
using JobRadar.Core.PrivateData;
using JobRadar.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobRadar.Core.Grounding;

/// <summary>What one <see cref="MaterialIndexer.IndexAsync"/> run did: counts only, never text.</summary>
public sealed record MaterialIndexResult(int SourcesEmbedded, int ChunksEmbedded, int SourcesRemoved);

/// <summary>
/// Keeps <c>material_chunks</c> current with the owner's CV (<c>owner_cv.extracted_text</c>) and material
/// (<c>owner_material.body</c>), on demand. A source whose fresh <see cref="SourceChunker"/> chunks match its stored rows
/// on (ordinal, text hash) with every row made by the pinned embedding model is left alone; any other source gets all
/// its rows replaced. Rows of a source that is gone (or whose text is blank) are removed. Every embedding call is
/// marked as profile data (ZDR, no data collection). All embeddings are made before anything is written, and the
/// writes are one SaveChanges, so a failed call leaves the previous rows. Logs nothing.
/// </summary>
public sealed class MaterialIndexer(
    OfferDbContext context,
    PrivateDataGuard guard,
    IEmbeddingGenerator<string, Embedding<float>> embeddings,
    LlmOptions llmOptions)
{
    /// <summary>
    /// Brings <c>material_chunks</c> up to date. Throws <see cref="PrivateDataLockedException"/> when the guard is
    /// closed, or <see cref="LlmNotConfiguredException"/> when the embedding model is blank, before any database
    /// command or embedding call.
    /// </summary>
    public async Task<MaterialIndexResult> IndexAsync(CancellationToken cancellationToken)
    {
        guard.EnsureOpenFor(context);
        var model = llmOptions.EmbeddingModel
            ?? throw new LlmNotConfiguredException(LlmOptions.EmbeddingModelSetting, "is blank");

        var fresh = await FreshChunksAsync(cancellationToken).ConfigureAwait(false);
        var stored = (await context.MaterialChunks.ToListAsync(cancellationToken).ConfigureAwait(false))
            .GroupBy(c => (c.SourceKind, c.SourceId))
            .ToDictionary(g => g.Key, g => g.ToList());

        var changed = fresh
            .Where(source => !stored.TryGetValue(source.Key, out var rows) || !IsCurrent(rows, source.Value, model))
            .ToList();
        var orphans = stored.Keys.Where(key => !fresh.ContainsKey(key)).ToList();
        if (changed.Count == 0 && orphans.Count == 0)
        {
            return new MaterialIndexResult(0, 0, 0);
        }

        var toEmbed = changed.SelectMany(source => source.Value).ToList();
        var vectors = await EmbedAsync(toEmbed, cancellationToken).ConfigureAwait(false);

        var embeddedAt = Now();
        foreach (var key in orphans.Concat(changed.Select(source => source.Key)))
        {
            if (stored.TryGetValue(key, out var rows))
            {
                context.MaterialChunks.RemoveRange(rows);
            }
        }

        for (var i = 0; i < toEmbed.Count; i++)
        {
            var chunk = toEmbed[i];
            context.MaterialChunks.Add(new MaterialChunk(
                chunk.SourceKind, chunk.SourceId, chunk.Ordinal, chunk.Text, chunk.TextHash, model, vectors[i], embeddedAt));
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new MaterialIndexResult(changed.Count, toEmbed.Count, orphans.Count);
    }

    /// <summary>The chunks of every source with text, by source; a blank CV or body has no entry.</summary>
    private async Task<Dictionary<(MaterialSourceKind, long), IReadOnlyList<SourceChunk>>> FreshChunksAsync(CancellationToken cancellationToken)
    {
        var sources = new Dictionary<(MaterialSourceKind, long), IReadOnlyList<SourceChunk>>();
        var cvText = await context.OwnerCvs.AsNoTracking()
            .Where(c => c.Id == OwnerCv.SingletonId)
            .Select(c => c.ExtractedText)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        Add(MaterialSourceKind.Cv, OwnerCv.SingletonId, cvText);

        var items = await context.OwnerMaterials.AsNoTracking()
            .OrderBy(m => m.Id)
            .Select(m => new { m.Id, m.Body })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var item in items)
        {
            Add(MaterialSourceKind.Material, item.Id, item.Body);
        }

        return sources;

        void Add(MaterialSourceKind kind, long id, string? text)
        {
            var chunks = text is null ? [] : SourceChunker.Chunk(kind, id, text);
            if (chunks.Count > 0)
            {
                sources[(kind, id)] = chunks;
            }
        }
    }

    private static bool IsCurrent(List<MaterialChunk> rows, IReadOnlyList<SourceChunk> chunks, string model) =>
        rows.Count == chunks.Count
        && rows.All(r => string.Equals(r.Model, model, StringComparison.Ordinal))
        && rows.OrderBy(r => r.Ordinal).Select(r => (r.Ordinal, r.TextHash))
            .SequenceEqual(chunks.Select(c => (c.Ordinal, c.TextHash)));

    private async Task<IReadOnlyList<float[]>> EmbedAsync(List<SourceChunk> chunks, CancellationToken cancellationToken)
    {
        if (chunks.Count == 0)
        {
            return [];
        }

        var generated = await embeddings.GenerateAsync(
            chunks.Select(c => c.Text).ToList(),
            new EmbeddingGenerationOptions().WithProfileData(),
            cancellationToken).ConfigureAwait(false);
        if (generated.Count != chunks.Count)
        {
            throw new InvalidOperationException($"The embedding generator returned {generated.Count} vectors for {chunks.Count} inputs.");
        }

        return generated.Select(e => e.Vector.ToArray()).ToList();
    }

    /// <summary>Now in UTC, to whole microseconds as Postgres stores it.</summary>
    private static DateTimeOffset Now()
    {
        var now = DateTimeOffset.UtcNow;
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
    }
}

/// <summary>Registers the material indexer (#137).</summary>
public static class MaterialIndexerServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="MaterialIndexer"/> (scoped). It needs the <see cref="OfferDbContext"/> from AddJobRadarDatabase,
    /// the <see cref="PrivateDataGuard"/>, and the <see cref="LlmOptions"/> and embedding generator from AddJobRadarLlm.
    /// Nothing calls it yet (that is #140). Safe to call more than once.
    /// </summary>
    public static IServiceCollection AddJobRadarMaterialIndexer(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<MaterialIndexer>();
        return services;
    }
}
