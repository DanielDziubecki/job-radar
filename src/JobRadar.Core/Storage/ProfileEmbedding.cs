using Pgvector;

namespace JobRadar.Core.Storage;

/// <summary>
/// The embedding of one profile version under one model, for the vector prefilter (#116). One row per
/// (profile version, model), written by the ranking prefilter and reused while the version, model and text
/// hash all match. The version may be the profile file's hash, so there is no foreign key to <c>owner_profile</c>.
/// </summary>
public sealed class ProfileEmbedding
{
    /// <summary>Creates the embedding row of one profile version and model.</summary>
    public ProfileEmbedding(string profileVersion, string model, string textHash, Vector embedding, DateTimeOffset embeddedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(textHash);
        ArgumentNullException.ThrowIfNull(embedding);
        if (embeddedAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The embedding time must be in UTC.", nameof(embeddedAt));
        }

        ProfileVersion = profileVersion;
        Model = model;
        TextHash = textHash;
        Embedding = embedding;
        EmbeddedAt = embeddedAt;
    }

    /// <summary>The profile version embedded: <c>owner_profile.version</c> or the profile file's hash.</summary>
    public string ProfileVersion { get; private set; }

    /// <summary>The embedding model id that made <see cref="Embedding"/>.</summary>
    public string Model { get; private set; }

    /// <summary>The lowercase SHA-256 hex of the profile text that was embedded.</summary>
    public string TextHash { get; private set; }

    /// <summary>The embedding vector. Dimensionless storage: any dimension the configured model produces.</summary>
    public Vector Embedding { get; private set; }

    /// <summary>When the vector was made, in UTC.</summary>
    public DateTimeOffset EmbeddedAt { get; private set; }

    /// <summary>Replaces the vector with a new embedding of the same profile version.</summary>
    public void Replace(string model, string textHash, Vector embedding, DateTimeOffset embeddedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(textHash);
        ArgumentNullException.ThrowIfNull(embedding);
        if (embeddedAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The embedding time must be in UTC.", nameof(embeddedAt));
        }

        Model = model;
        TextHash = textHash;
        Embedding = embedding;
        EmbeddedAt = embeddedAt;
    }
}
