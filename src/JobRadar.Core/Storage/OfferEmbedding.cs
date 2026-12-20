namespace JobRadar.Core.Storage;

/// <summary>
/// The embedding of one offer's canonical deduplication text, with the model that made it and the hash of the
/// text it was made from. One row per offer; it is current only while both still match.
/// </summary>
public sealed class OfferEmbedding
{
    /// <summary>
    /// The embedding dimension the search column <c>offer_embeddings.embedding</c> and its HNSW index use:
    /// openai/text-embedding-3-small. Rows of any other length keep their <see cref="Vector"/> for deduplication
    /// but get a NULL search embedding.
    /// </summary>
    public const int SearchDimensions = 1536;

    /// <summary>Creates the embedding row of <paramref name="offerId"/>.</summary>
    public OfferEmbedding(long offerId, string model, string textHash, IList<float> vector, DateTimeOffset embeddedAt)
    {
        OfferId = offerId;
        Replace(model, textHash, vector, embeddedAt);
    }

    /// <summary>The offer; also the key.</summary>
    public long OfferId { get; private set; }

    /// <summary>The embedding model id that made <see cref="Vector"/>.</summary>
    public string Model { get; private set; } = string.Empty;

    /// <summary>The lowercase SHA-256 hex of the canonical text that was embedded.</summary>
    public string TextHash { get; private set; } = string.Empty;

    /// <summary>The embedding vector.</summary>
    public IList<float> Vector { get; private set; } = [];

    /// <summary>When the vector was made, in UTC.</summary>
    public DateTimeOffset EmbeddedAt { get; private set; }

    /// <summary>Replaces the vector with a new embedding.</summary>
    public void Replace(string model, string textHash, IList<float> vector, DateTimeOffset embeddedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(textHash);
        ArgumentNullException.ThrowIfNull(vector);
        if (embeddedAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The embedding time must be in UTC.", nameof(embeddedAt));
        }

        Model = model;
        TextHash = textHash;
        Vector = vector.ToList();
        EmbeddedAt = embeddedAt;
    }
}
