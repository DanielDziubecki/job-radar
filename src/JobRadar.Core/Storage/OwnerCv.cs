using System.Security.Cryptography;
using JobRadar.Core.Cv;

namespace JobRadar.Core.Storage;

/// <summary>
/// The owner's current CV in the database (<c>owner_cv</c>): the one row (<see cref="SingletonId"/>) with the uploaded
/// file's bytes, name, extracted text, type, size, lowercase SHA-256, upload time and upload identity. Private data:
/// never logged.
/// </summary>
public sealed class OwnerCv
{
    /// <summary>The id of the only row.</summary>
    public const int SingletonId = 1;

    private OwnerCv()
    {
        Content = [];
        FileName = string.Empty;
        ExtractedText = string.Empty;
        Sha256 = string.Empty;
    }

    /// <summary>Always <see cref="SingletonId"/>.</summary>
    public int Id { get; private set; }

    /// <summary>The file's bytes.</summary>
    public byte[] Content { get; private set; }

    /// <summary>The file name the owner uploaded it under.</summary>
    public string FileName { get; private set; }

    /// <summary>The text read from the file, whole.</summary>
    public string ExtractedText { get; private set; }

    /// <summary>PDF or DOCX.</summary>
    public CvContentType ContentType { get; private set; }

    /// <summary>The file's size in bytes.</summary>
    public long SizeBytes { get; private set; }

    /// <summary>The lowercase hex SHA-256 of <see cref="Content"/>.</summary>
    public string Sha256 { get; private set; }

    /// <summary>When it was uploaded, in UTC.</summary>
    public DateTimeOffset UploadedAt { get; private set; }

    /// <summary>
    /// The identity of this accepted upload: fresh on every <see cref="Create"/> and <see cref="Replace"/>, even for
    /// identical bytes, so a CV version (<see cref="CvVersion"/>) names the exact upload it was queued from.
    /// </summary>
    public Guid UploadId { get; private set; }

    /// <summary>A new row for an extracted upload.</summary>
    public static OwnerCv Create(byte[] content, string fileName, CvContentType type, string text, DateTimeOffset uploadedAt)
    {
        var cv = new OwnerCv { Id = SingletonId };
        cv.Replace(content, fileName, type, text, uploadedAt);
        return cv;
    }

    /// <summary>Replaces every column with a new extracted upload.</summary>
    public void Replace(byte[] content, string fileName, CvContentType type, string text, DateTimeOffset uploadedAt)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(text);
        Content = content;
        FileName = fileName;
        ContentType = type;
        ExtractedText = text;
        SizeBytes = content.LongLength;
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        var utc = uploadedAt.ToUniversalTime();
        UploadedAt = utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerMicrosecond));
        UploadId = Guid.NewGuid();
    }
}
