using JobRadar.Core.Grounding;

namespace JobRadar.Core.Storage;

/// <summary>
/// One embedded chunk of the owner's CV or of one project or note (<c>material_chunks</c>): the source reference,
/// its ordinal, text, the hash of that text, the embedding model that made <see cref="Vector"/> and when. Current
/// only while the hash and the model still match. Private data: never logged.
/// </summary>
public sealed class MaterialChunk
{
    /// <summary>Creates the row of one chunk of a source.</summary>
    public MaterialChunk(MaterialSourceKind sourceKind, long sourceId, int ordinal, string text, string textHash, string model, IList<float> vector, DateTimeOffset embeddedAt)
    {
        if (!Enum.IsDefined(sourceKind))
        {
            throw new ArgumentOutOfRangeException(nameof(sourceKind), sourceKind, "The source kind must be Cv or Material.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentException.ThrowIfNullOrWhiteSpace(textHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(vector);
        if (embeddedAt.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The embedding time must be in UTC.", nameof(embeddedAt));
        }

        SourceKind = sourceKind;
        SourceId = sourceId;
        Ordinal = ordinal;
        Text = text;
        TextHash = textHash;
        Model = model;
        Vector = vector.ToList();
        EmbeddedAt = embeddedAt;
    }

    private MaterialChunk()
    {
    }

    /// <summary>The identity of the row.</summary>
    public long Id { get; private set; }

    /// <summary>Cv or Material.</summary>
    public MaterialSourceKind SourceKind { get; private set; }

    /// <summary>The source's id: <see cref="OwnerCv.SingletonId"/> for the CV, the <c>owner_material</c> id otherwise.</summary>
    public long SourceId { get; private set; }

    /// <summary>The chunk's 0-based position in its source.</summary>
    public int Ordinal { get; private set; }

    /// <summary>The chunk's text.</summary>
    public string Text { get; private set; } = string.Empty;

    /// <summary>The lowercase SHA-256 hex of <see cref="Text"/>.</summary>
    public string TextHash { get; private set; } = string.Empty;

    /// <summary>The embedding model id that made <see cref="Vector"/>.</summary>
    public string Model { get; private set; } = string.Empty;

    /// <summary>The embedding vector.</summary>
    public IList<float> Vector { get; private set; } = [];

    /// <summary>When the vector was made, in UTC.</summary>
    public DateTimeOffset EmbeddedAt { get; private set; }
}
