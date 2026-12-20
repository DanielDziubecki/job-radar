namespace JobRadar.Core.Storage;

/// <summary>What kind of material an <see cref="OwnerMaterial"/> row is.</summary>
public enum OwnerMaterialKind
{
    /// <summary>Something the owner built or led.</summary>
    Project,

    /// <summary>Anything else worth citing: motivation, mentoring, talks, constraints.</summary>
    Note,
}

/// <summary>Why a material item can't be saved: a fixed reason code, never the text.</summary>
public enum OwnerMaterialRejection
{
    /// <summary>The item is valid.</summary>
    None,

    /// <summary>The title is empty or whitespace only.</summary>
    BlankTitle,

    /// <summary>The body is empty or whitespace only.</summary>
    BlankBody,

    /// <summary>The title is longer than <see cref="OwnerMaterial.MaxTitleLength"/> characters (after CRLF→LF).</summary>
    TitleTooLong,

    /// <summary>The body is longer than <see cref="OwnerMaterial.MaxBodyLength"/> characters (after CRLF→LF).</summary>
    BodyTooLong,

    /// <summary>The kind is neither Project nor Note.</summary>
    UnknownKind,
}

/// <summary>
/// One of the owner's projects or notes in the database (<c>owner_material</c>): the kind, a title, the body and the
/// update time. Private data: never logged. Create and Update validate the input and normalize CRLF→LF.
/// </summary>
public sealed class OwnerMaterial
{
    /// <summary>The longest title, in .NET characters after CRLF→LF.</summary>
    public const int MaxTitleLength = 200;

    /// <summary>The longest body, in .NET characters after CRLF→LF.</summary>
    public const int MaxBodyLength = 20000;

    private OwnerMaterial()
    {
        Title = string.Empty;
        Body = string.Empty;
    }

    /// <summary>The identity of the row.</summary>
    public long Id { get; private set; }

    /// <summary>Project or Note.</summary>
    public OwnerMaterialKind Kind { get; private set; }

    /// <summary>The title (LF line endings, 1–200 characters).</summary>
    public string Title { get; private set; }

    /// <summary>The body (LF line endings, 1–20,000 characters).</summary>
    public string Body { get; private set; }

    /// <summary>When the row was last saved, in UTC.</summary>
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>A new row with the validated, normalized title and body.</summary>
    public static OwnerMaterial Create(OwnerMaterialKind kind, string title, string body, DateTimeOffset updatedAt)
    {
        ValidateKind(kind);
        var (normalizedTitle, normalizedBody) = Validated(title, body);
        return new OwnerMaterial
        {
            Kind = kind,
            Title = normalizedTitle,
            Body = normalizedBody,
            UpdatedAt = Truncate(updatedAt),
        };
    }

    /// <summary>Replaces the kind, title, body and update time with validated, normalized values.</summary>
    public void Update(OwnerMaterialKind kind, string title, string body, DateTimeOffset updatedAt)
    {
        ValidateKind(kind);
        var (normalizedTitle, normalizedBody) = Validated(title, body);
        Kind = kind;
        Title = normalizedTitle;
        Body = normalizedBody;
        UpdatedAt = Truncate(updatedAt);
    }

    /// <summary>CRLF→LF: the form the text is stored and counted in.</summary>
    public static string Normalize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    /// <summary>Why the title and body (normalized) can't be saved, or <see cref="OwnerMaterialRejection.None"/>.</summary>
    public static OwnerMaterialRejection Check(string? title, string? body)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return OwnerMaterialRejection.BlankTitle;
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            return OwnerMaterialRejection.BlankBody;
        }

        if (Normalize(title).Length > MaxTitleLength)
        {
            return OwnerMaterialRejection.TitleTooLong;
        }

        return Normalize(body).Length > MaxBodyLength ? OwnerMaterialRejection.BodyTooLong : OwnerMaterialRejection.None;
    }

    private static void ValidateKind(OwnerMaterialKind kind)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "The kind must be Project or Note.");
        }
    }

    private static (string Title, string Body) Validated(string title, string body)
    {
        var rejection = Check(title, body);
        if (rejection != OwnerMaterialRejection.None)
        {
            throw new ArgumentException($"The material can't be saved ({rejection}).", nameof(title));
        }

        return (Normalize(title), Normalize(body));
    }

    /// <summary>To whole microseconds in UTC, as Postgres stores it.</summary>
    private static DateTimeOffset Truncate(DateTimeOffset at)
    {
        var utc = at.ToUniversalTime();
        return utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerMicrosecond));
    }
}
